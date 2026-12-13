using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderssVoice.Core;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// 자막 만들기 한 번: 작업 프로세스(worker\FolderssVoice.Worker.exe)를 띄워 화자 분리 + 인식을 돌린다.
    /// 별도 프로세스라 추론 라이브러리가 죽어도 Folderss는 계속 돌고, 취소는 프로세스를 끝내면 된다.
    /// </summary>
    internal static class TranscribeJob
    {
        public static string WorkerPath(string pluginDirectory)
        {
            return Path.Combine(pluginDirectory, "worker", "FolderssVoice.Worker.exe");
        }

        /// <summary>
        /// 끝나면 결과 JSON 경로에 <see cref="Transcript"/>가 있다. 실패하면 예외(사용자에게 보일 문구).
        /// <paramref name="progress"/>(단계, 0~1)는 다른 스레드에서 온다.
        /// </summary>
        /// <param name="speakers">화자 수(0=자동)</param>
        /// <param name="threshold">화자 분리 군집 문턱값(<see cref="DiarizationSettings"/>, 화자 수가 자동일 때만 쓰임)</param>
        /// <param name="language">콘텐츠 언어 코드(<see cref="ContentLanguage"/>: ko·en·ja·zh·auto). 작업 프로세스가 모델마다 맞는 표기로 바꾼다.</param>
        public static async Task RunAsync(string workerExe, string wavPath, string outputPath, string modelFolder, AsrModel asr, int speakers, float threshold, string language,
            Action<string, double> progress, CancellationToken cancel)
        {
            if (!File.Exists(workerExe))
                throw new FileNotFoundException("작업 프로세스가 플러그인에 없습니다: " + workerExe);
            var info = new ProcessStartInfo(workerExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            var args = new System.Collections.Generic.List<string>
            {
                "transcribe", "--wav", wavPath, "--out", outputPath,
                "--seg", Path.Combine(modelFolder, ModelCatalog.Segmentation.Name),
                "--emb", Path.Combine(modelFolder, ModelCatalog.Embedding.Name),
                "--asr", asr.Kind,
                "--lang", ContentLanguage.Normalize(language)
            };
            args.AddRange(DiarizationSettings.WorkerArguments(speakers, threshold));
            if (asr.IsApi)
            {
                args.AddRange(new[] { "--api-url", asr.ApiUrl, "--api-model", asr.ApiModel });
                // 키는 명령줄(작업 관리자에 보임)이 아니라 환경 변수로 넘긴다
                if (!string.IsNullOrEmpty(asr.ApiKey))
                    info.Environment["FOLDERSS_VOICE_API_KEY"] = asr.ApiKey;
            }
            else
                args.AddRange(new[]
                {
                    "--asr-model", string.Join(";", asr.Models.Select(m => Path.Combine(modelFolder, m.Name))),
                    "--tokens", Path.Combine(modelFolder, asr.Tokens.Name)
                });
            foreach (var a in args)
                info.ArgumentList.Add(a);

            using (var process = new Process { StartInfo = info })
            {
                var error = new StringBuilder();
                process.OutputDataReceived += (s, e) =>
                {
                    try
                    {
                        // "progress 단계 0.123"
                        var parts = (e.Data ?? "").Split(' ');
                        if (parts.Length == 3 && parts[0] == "progress" && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                            progress?.Invoke(parts[1], v);
                    }
                    catch (Exception) { /* 진행률 표시 오류로 Folderss를 종료시키지 않는다(이 콜백은 스레드 풀에서 온다) */ }
                };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                        lock (error) error.AppendLine(e.Data);
                };
                process.Start();
                JobObject.KillWithParent(process);
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    await process.WaitForExitAsync(cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch (Exception) { }
                    throw;
                }
                process.WaitForExit();      // 남은 출력 줄까지 받는다
                if (process.ExitCode == 0)
                    return;
                if (process.ExitCode == unchecked((int)0xC0000135))
                    throw new InvalidOperationException("작업 프로세스를 시작하지 못했습니다. Microsoft Visual C++ 재배포 패키지(x64)를 설치한 뒤 다시 시도하세요.");
                string message;
                lock (error) message = error.ToString().Trim();
                // 추론 라이브러리 경고가 섞일 수 있어 마지막 줄(작업 프로세스가 쓴 오류)을 보인다
                string last = message.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim();
                throw new InvalidOperationException("자막을 만들지 못했습니다" + (string.IsNullOrEmpty(last) ? " (종료 코드 " + process.ExitCode + ")." : ": " + last));
            }
        }
    }

    /// <summary>Folderss가 (강제 종료 포함) 끝나면 작업 프로세스도 끝나게 하는 Windows 작업 개체.</summary>
    internal static class JobObject
    {
        private static readonly object Gate = new object();
        private static IntPtr _job;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS { public ulong A, B, C, D, E, F; }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        /// <summary>실패해도 예외를 내지 않는다(그때는 취소·정상 종료 때만 프로세스가 정리된다).</summary>
        public static void KillWithParent(Process process)
        {
            try
            {
                lock (Gate)
                {
                    if (_job == IntPtr.Zero)
                    {
                        var job = CreateJobObject(IntPtr.Zero, null);
                        if (job == IntPtr.Zero)
                            return;
                        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                        info.BasicLimitInformation.LimitFlags = 0x2000;     // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        if (!SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                            return;
                        _job = job;     // 핸들은 Folderss가 끝날 때 닫힌다 → 그때 작업 프로세스도 끝난다
                    }
                    AssignProcessToJobObject(_job, process.Handle);
                }
            }
            catch (Exception) { }
        }
    }
}
