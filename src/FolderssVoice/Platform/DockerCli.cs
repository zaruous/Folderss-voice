using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderssVoice.Core;

namespace FolderssVoice.Platform
{
    /// <summary>docker 명령 한 번의 결과. <see cref="NotFound"/>: docker 명령이 없음(Docker Desktop 미설치).</summary>
    internal sealed class DockerResult
    {
        public int ExitCode;
        public string Output = "", Error = "";
        public bool NotFound, TimedOut;
        public bool Ok { get { return !NotFound && !TimedOut && ExitCode == 0; } }
        /// <summary>오류 문구(표준 오류 마지막 줄, 없으면 표준 출력 마지막 줄).</summary>
        public string Message
        {
            get
            {
                if (NotFound) return "docker 명령이 없습니다.";
                if (TimedOut) return "시간 안에 끝나지 않았습니다.";
                string e = SpeachesServer.LastLine(Error);
                return e.Length > 0 ? e : SpeachesServer.LastLine(Output);
            }
        }
    }

    /// <summary>
    /// docker 명령 실행(창 없이, UTF-8 출력, 제한 시간, 취소 시 프로세스 종료). 화면이 멈추지 않게 모두 비동기.
    /// </summary>
    internal static class DockerCli
    {
        /// <param name="line">출력 줄마다(표준 출력·오류 모두, 다른 스레드에서 온다) — 진행 표시용. null이면 안 부른다.</param>
        public static async Task<DockerResult> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel, Action<string> line = null)
        {
            var info = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var a in args)
                info.ArgumentList.Add(a);
            var result = new DockerResult();
            var output = new StringBuilder();
            var error = new StringBuilder();
            using (var p = new Process { StartInfo = info })
            {
                p.OutputDataReceived += (o, e) => { if (e.Data != null) { lock (output) output.AppendLine(e.Data); Notify(line, e.Data); } };
                p.ErrorDataReceived += (o, e) => { if (e.Data != null) { lock (error) error.AppendLine(e.Data); Notify(line, e.Data); } };
                try
                {
                    p.Start();
                }
                catch (Win32Exception)
                {
                    result.NotFound = true;
                    return result;
                }
                JobObject.KillWithParent(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    limit.CancelAfter(timeout);
                    try
                    {
                        await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                        p.WaitForExit();
                    }
                    catch (OperationCanceledException)
                    {
                        try { p.Kill(true); } catch (Exception) { }
                        if (cancel.IsCancellationRequested)
                            throw;
                        result.TimedOut = true;
                    }
                }
                if (!result.TimedOut)
                    result.ExitCode = p.ExitCode;
            }
            lock (output) result.Output = output.ToString();
            lock (error) result.Error = error.ToString();
            return result;
        }

        private static void Notify(Action<string> line, string text)
        {
            if (line == null || string.IsNullOrWhiteSpace(text))
                return;
            try { line(text); }
            catch (Exception) { /* 진행 표시 오류로 Folderss를 끝내지 않는다(스레드 풀 콜백) */ }
        }
    }

    /// <summary>"이 PC 서버 (Docker · GPU)" 상태 한 번 확인한 결과.</summary>
    internal sealed class SpeachesStatus
    {
        public bool DockerInstalled, EngineRunning, ServerResponds, ModelReady;
        public ContainerState Container = ContainerState.Missing;
        public string Problem;

        /// <summary>docker 명령·엔진·컨테이너·서버(/v1/models)를 차례로 본다. 앞 단계가 안 되면 뒤는 보지 않는다.</summary>
        public static async Task<SpeachesStatus> CheckAsync(HttpClient http, CancellationToken cancel)
        {
            var s = new SpeachesStatus();
            var info = await DockerCli.RunAsync(SpeachesServer.InfoArguments(), TimeSpan.FromSeconds(15), cancel).ConfigureAwait(false);
            s.DockerInstalled = !info.NotFound;
            if (!s.DockerInstalled)
                return s;
            s.EngineRunning = info.Ok;
            if (!s.EngineRunning)
            {
                s.Problem = info.Message;
                return s;
            }
            var ps = await DockerCli.RunAsync(SpeachesServer.PsArguments(), TimeSpan.FromSeconds(15), cancel).ConfigureAwait(false);
            s.Container = ps.Ok ? SpeachesServer.ParsePs(ps.Output) : ContainerState.Missing;
            if (s.Container != ContainerState.Running)
                return s;
            string models = await GetModelsAsync(http, cancel).ConfigureAwait(false);
            s.ServerResponds = models != null;
            s.ModelReady = SpeachesServer.ModelsContain(models, SpeachesServer.ModelId);
            return s;
        }

        /// <summary>GET /v1/models 본문(응답이 없으면 null).</summary>
        public static async Task<string> GetModelsAsync(HttpClient http, CancellationToken cancel)
        {
            try
            {
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    limit.CancelAfter(TimeSpan.FromSeconds(5));
                    using (var response = await http.GetAsync(SpeachesServer.ModelsUrl, limit.Token).ConfigureAwait(false))
                        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false) : null;
                }
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                return null;
            }
            catch (HttpRequestException)
            {
                return null;
            }
        }
    }
}
