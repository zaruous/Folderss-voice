using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderssVoice.Core;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// [성능 측정] 한 모델: 작업 프로세스 <c>bench</c>를 띄워 결과 JSON 한 줄을 받는다. 취소하거나 Folderss가 끝나면 작업 프로세스도 끝난다(작업 개체).
    /// </summary>
    internal static class BenchmarkJob
    {
        /// <summary>그 모델의 <c>bench</c> 인수(모델 폴더 기준 경로).</summary>
        public static List<string> Arguments(ModelNeed need, string folder)
        {
            string P(ModelFile f) => Path.Combine(folder, f.Name);
            var args = new List<string> { "bench" };
            if (need == SpecCheck.Zipformer)
            {
                var s = ModelCatalog.KoreanStreaming;
                args.AddRange(new[] { "--model", "zipformer-ko", "--asr-model", P(s[0]) + ";" + P(s[1]) + ";" + P(s[2]), "--tokens", P(s[3]) });
            }
            else if (need == SpecCheck.WhisperSmall || need == SpecCheck.WhisperLarge)
            {
                var m = need == SpecCheck.WhisperSmall ? ModelCatalog.WhisperSmall : ModelCatalog.WhisperLargeV3;
                args.AddRange(new[] { "--model", "whisper", "--use", need == SpecCheck.WhisperSmall ? "refine" : "transcribe",
                    "--asr-model", string.Join(";", m.Models.Select(P)), "--tokens", P(m.Tokens) });
            }
            else if (need == SpecCheck.Speakers)
                args.AddRange(new[] { "--model", "speakers", "--seg", P(ModelCatalog.Segmentation), "--emb", P(ModelCatalog.Embedding) });
            else
                throw new ArgumentException("측정할 수 없는 모델: " + need.Key);
            return args;
        }

        /// <param name="progress">0~1(다른 스레드에서 온다).</param>
        public static async Task<BenchResult> RunAsync(string workerExe, ModelNeed need, string folder, Action<double> progress, CancellationToken cancel)
        {
            if (!File.Exists(workerExe))
                throw new FileNotFoundException("작업 프로세스가 플러그인에 없습니다: " + workerExe);
            var info = new ProcessStartInfo(workerExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var a in Arguments(need, folder))
                info.ArgumentList.Add(a);
            string json = null;
            var error = new StringBuilder();
            using (var p = new Process { StartInfo = info })
            {
                p.OutputDataReceived += (o, e) =>
                {
                    try
                    {
                        string line = e.Data ?? "";
                        if (line.StartsWith("{", StringComparison.Ordinal))
                            json = line;
                        var parts = line.Split(' ');
                        if (parts.Length == 3 && parts[0] == "progress" && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                            progress?.Invoke(parts[1] == "load" ? v * 0.3 : parts[1] == "bench" ? 0.3 + v * 0.7 : 0.3);
                    }
                    catch (Exception) { }
                };
                p.ErrorDataReceived += (o, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) lock (error) error.AppendLine(e.Data); };
                p.Start();
                JobObject.KillWithParent(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                try
                {
                    await p.WaitForExitAsync(cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch (Exception) { }
                    throw;
                }
                p.WaitForExit();
                if (p.ExitCode != 0 || json == null)
                {
                    string last;
                    lock (error) last = SpeachesServer.LastLine(error.ToString());
                    throw new InvalidOperationException("측정 실패(종료 코드 " + p.ExitCode + ")" + (last.Length > 0 ? ": " + last : ""));
                }
            }
            return BenchResult.FromWorkerJson(json, DateTime.Now);
        }
    }
}
