using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderssVoice.Core;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// 받아쓰기 엔진. 시작하면 [중지]까지 계속 듣고(조용해도 멈추지 않음), 확정된 글을 <see cref="Final"/>로 낸다.
    /// 이벤트는 백그라운드 스레드에서 온다(화면은 Dispatcher로 넘길 것). 처리기 예외는 엔진이 삼킨다.
    /// </summary>
    internal interface IDictationEngine : IDisposable
    {
        /// <summary>말하는 중의 추측 글(바뀔 수 있음). 지원하지 않는 엔진은 내지 않는다.</summary>
        event Action<string> Partial;
        event Action<string> Final;
        /// <summary>(코드, 문구, 멈췄는가). 코드는 <see cref="DictationMessage"/>의 Code* 값.</summary>
        event Action<string, string, bool> Problem;
        /// <summary>안내(다시 시작 중 등).</summary>
        event Action<string> State;
        void Start();
        /// <summary>멈추고 정리한다. 여러 번 불러도 된다.</summary>
        void Stop();
    }

    /// <summary>
    /// Windows 음성 인식(작업 프로세스 dictation\FolderssVoice.Dictation.exe). 플러그인 본체는 WinRT를 쓰지 않고,
    /// 작업 프로세스가 죽어도 Folderss는 계속 돈다. 받아쓰기는 Windows가 Microsoft 온라인 음성 인식으로 처리한다.
    /// </summary>
    internal sealed class WindowsDictationEngine : IDictationEngine
    {
        private readonly string _exe, _language;
        private Process _process;
        private volatile bool _stopping;

        public WindowsDictationEngine(string pluginDirectory, string language)
        {
            _exe = ExePath(pluginDirectory);
            _language = language;
        }

        public event Action<string> Partial;
        public event Action<string> Final;
        public event Action<string, string, bool> Problem;
        public event Action<string> State;

        public static string ExePath(string pluginDirectory)
        {
            return Path.Combine(pluginDirectory, "dictation", "FolderssVoice.Dictation.exe");
        }

        /// <summary>이 PC에 설치된 받아쓰기 언어. 작업 프로세스가 없거나 실패하면 예외(사용자에게 보일 문구).</summary>
        public static async Task<DictationMessage> LanguagesAsync(string pluginDirectory, CancellationToken cancel)
        {
            string exe = ExePath(pluginDirectory);
            if (!File.Exists(exe))
                throw new FileNotFoundException("받아쓰기 작업 프로세스가 플러그인에 없습니다: " + exe);
            var info = NewInfo(exe);
            info.ArgumentList.Add("languages");
            using (var p = Process.Start(info))
            {
                JobObject.KillWithParent(p);
                var read = p.StandardOutput.ReadToEndAsync();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { p.Kill(true); } catch (Exception) { }
                        throw new TimeoutException("음성 인식 언어를 확인하지 못했습니다(시간 초과).");
                    }
                }
                foreach (var line in (await read.ConfigureAwait(false)).Split('\n'))
                {
                    var m = DictationMessage.Parse(line.Trim());
                    if (m == null)
                        continue;
                    if (m.Type == DictationMessage.Languages)
                        return m;
                    if (m.Type == DictationMessage.Error)
                        throw new InvalidOperationException(m.Text);
                }
                if (p.ExitCode == unchecked((int)0xC0000135))
                    throw new InvalidOperationException("받아쓰기 작업 프로세스를 시작하지 못했습니다(.NET 8 데스크톱 런타임 확인).");
                throw new InvalidOperationException("음성 인식 언어를 확인하지 못했습니다(종료 코드 " + p.ExitCode + ").");
            }
        }

        public void Start()
        {
            if (!File.Exists(_exe))
                throw new FileNotFoundException("받아쓰기 작업 프로세스가 플러그인에 없습니다: " + _exe);
            var info = NewInfo(_exe);
            info.RedirectStandardInput = true;
            info.StandardInputEncoding = new UTF8Encoding(false);
            foreach (var a in new[] { "listen", "--lang", _language })
                info.ArgumentList.Add(a);
            var p = new Process { StartInfo = info, EnableRaisingEvents = true };
            p.OutputDataReceived += (s, e) => OnLine(e.Data);
            p.Exited += (s, e) =>
            {
                if (!_stopping)
                    Raise(() => Problem?.Invoke(DictationMessage.CodeOther, "받아쓰기 작업 프로세스가 끝났습니다(종료 코드 " + SafeExitCode(p) + ").", true));
            };
            p.Start();
            JobObject.KillWithParent(p);
            p.BeginOutputReadLine();
            _process = p;
        }

        private void OnLine(string line)
        {
            var m = DictationMessage.Parse(line);
            if (m == null)
                return;
            switch (m.Type)
            {
                case DictationMessage.Partial: Raise(() => Partial?.Invoke(m.Text ?? "")); break;
                case DictationMessage.Final: Raise(() => Final?.Invoke(m.Text ?? "")); break;
                case DictationMessage.Ready: Raise(() => State?.Invoke("듣는 중")); break;
                case DictationMessage.State: Raise(() => State?.Invoke(m.Text ?? "")); break;
                case DictationMessage.Error:
                    if (m.Fatal)
                        _stopping = true;      // 작업 프로세스가 곧 끝난다 — "끝났습니다"를 따로 알리지 않게
                    Raise(() => Problem?.Invoke(m.Code ?? DictationMessage.CodeOther, m.Text ?? "", m.Fatal));
                    break;
            }
        }

        public void Stop()
        {
            _stopping = true;
            var p = Interlocked.Exchange(ref _process, null);
            if (p == null)
                return;
            try
            {
                if (!p.HasExited)
                {
                    p.StandardInput.WriteLine("stop");
                    p.StandardInput.Close();
                    if (!p.WaitForExit(2000))
                        p.Kill(true);
                }
            }
            catch (Exception)
            {
                try { p.Kill(true); } catch (Exception) { }
            }
            p.Dispose();
        }

        public void Dispose() { Stop(); }

        private static ProcessStartInfo NewInfo(string exe)
        {
            return new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            };
        }

        private static string SafeExitCode(Process p)
        {
            try { return "0x" + p.ExitCode.ToString("X"); } catch (Exception) { return "?"; }
        }

        private static void Raise(Action a)
        {
            try { a(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 사내 인식 서버(OpenAI 호환)로 받아쓰기. 마이크를 직접 열고 실시간 자막과 같은 경로(<see cref="LiveCaptioner"/>)로
    /// 말 구간마다 보낸다. 말하는 중 추측 글은 없고, 말이 끝나면(0.8초 쉼) 서버 응답만큼 늦게 나온다.
    /// </summary>
    internal sealed class ServerDictationEngine : IDictationEngine
    {
        private readonly string _deviceId, _url, _model, _apiKey;
        private readonly int _contextCaptions;
        private readonly HttpClient _http;
        private MicCapture _capture;
        private LiveCaptioner _live;

        public ServerDictationEngine(HttpClient http, string deviceId, string url, string model, string apiKey, int contextCaptions)
        {
            _http = http;
            _deviceId = deviceId;
            _url = url;
            _model = model;
            _apiKey = apiKey;
            _contextCaptions = contextCaptions;
        }

        public event Action<string> Partial { add { } remove { } }
        public event Action<string> Final;
        public event Action<string, string, bool> Problem;
        public event Action<string> State;

        public void Start()
        {
            var capture = new MicCapture(_deviceId);
            try
            {
                var live = new LiveCaptioner(capture.SampleRate, new OpenAiTranscriber(_http, _url, _model, "ko", _apiKey), contextCaptions: _contextCaptions);
                live.Caption += c => Raise(() => Final?.Invoke(c.Text));
                live.Problem += (message, fatal) => Raise(() => Problem?.Invoke(DictationMessage.CodeOther, message, fatal));
                capture.Samples += (samples, count) => live.Push(samples, count);
                capture.Faulted += ex => Raise(() => Problem?.Invoke(DictationMessage.CodeMicrophone, "마이크가 멈췄습니다: " + ex.Message, true));
                capture.Start();
                _live = live;
                _capture = capture;
                Raise(() => State?.Invoke("듣는 중 → " + live.Target));
            }
            catch
            {
                capture.Dispose();
                throw;
            }
        }

        public void Stop()
        {
            var capture = Interlocked.Exchange(ref _capture, null);
            capture?.Dispose();
            var live = Interlocked.Exchange(ref _live, null);
            live?.Dispose();
        }

        public void Dispose() { Stop(); }

        private static void Raise(Action a)
        {
            try { a(); } catch (Exception) { }
        }
    }
}
