using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderssVoice.Core;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// 음성 관리자 실시간 자막 엔진. 모니터링 마이크 소리를 <see cref="Push"/>로 받는다(캡처 스레드).
    /// 이벤트는 백그라운드 스레드에서 온다(화면은 Dispatcher로 넘길 것). 처리기 예외는 엔진이 삼킨다.
    /// </summary>
    internal interface ILiveCaptionEngine : IDisposable
    {
        /// <summary>확정된 말 한 줄.</summary>
        event Action<LiveCaption> Caption;
        /// <summary>말하는 중의 추측 글(빈 글이면 지움). 지원하지 않는 엔진은 내지 않는다.</summary>
        event Action<string> Partial;
        /// <summary>(문구, 멈췄는가).</summary>
        event Action<string, bool> Problem;
        /// <summary>앞서 낸 줄의 글을 더 정확한 글로 바꿈(이 PC 엔진 2단계). (그 줄, 새 글). 지원하지 않는 엔진은 내지 않는다.</summary>
        event Action<LiveCaption, string> Revised;
        /// <summary>상태 줄에 보일 대상(예: "이 PC", "서버 → host").</summary>
        string Target { get; }
        /// <summary>인식을 기다리는 조각 수(없으면 0).</summary>
        int Pending { get; }
        bool Stopped { get; }
        /// <summary>마이크 소리(모노 float, 시작할 때 준 샘플레이트). 녹음 중이면 녹음 파일과 녹음 기준 시각(초).</summary>
        void Push(float[] samples, int count, string recordingPath, double? recordingSeconds);
    }

    /// <summary>사내 인식 서버: 말 구간마다 보내는 기존 <see cref="LiveCaptioner"/>.</summary>
    internal sealed class ServerLiveEngine : ILiveCaptionEngine
    {
        private readonly LiveCaptioner _live;

        /// <param name="language">콘텐츠 언어 코드(<see cref="ContentLanguage"/>). auto면 언어를 빼고 보내 서버가 감지한다.</param>
        public ServerLiveEngine(int sampleRate, HttpClient http, string url, string model, string apiKey, int contextCaptions, string language)
        {
            _live = new LiveCaptioner(sampleRate, new OpenAiTranscriber(http, url, model, ContentLanguage.ForServer(language), apiKey), contextCaptions: contextCaptions);
            _live.Caption += c => Caption?.Invoke(c);
            _live.Problem += (m, f) => Problem?.Invoke(m, f);
        }

        public event Action<LiveCaption> Caption;
        public event Action<string> Partial { add { } remove { } }
        public event Action<string, bool> Problem;
        public event Action<LiveCaption, string> Revised { add { } remove { } }
        public string Target { get { return "→ " + _live.Target + "로 보내는 중"; } }
        public int Pending { get { return _live.Pending; } }
        public bool Stopped { get { return _live.Stopped; } }
        public void Push(float[] samples, int count, string recordingPath, double? recordingSeconds) { _live.Push(samples, count, recordingPath, recordingSeconds); }
        public void Dispose() { _live.Dispose(); }
    }

    /// <summary>
    /// 말 시작 시각 기록: 추측 글이 처음 나온 때(또는 확정 글이 바로 온 때)를 말 시작으로 보고, 그때의 녹음 위치를 붙인다.
    /// 스트리밍 엔진은 소리 조각마다 시각을 돌려주지 않아 화면 표시용으로 이 정도로 맞춘다(최대 1초 남짓 늦음).
    /// </summary>
    internal sealed class UtteranceClock
    {
        private readonly object _gate = new object();
        private string _recordingPath;
        private double? _recordingSeconds;
        private DateTime? _start;
        private string _startPath;
        private double? _startSeconds;

        public void Pushed(string recordingPath, double? recordingSeconds)
        {
            lock (_gate)
            {
                _recordingPath = recordingPath;
                _recordingSeconds = recordingSeconds;
            }
        }

        public void Partial(string text)
        {
            lock (_gate)
            {
                if (_start == null && !string.IsNullOrWhiteSpace(text))
                    Mark();
            }
        }

        public LiveCaption Final(string text)
        {
            lock (_gate)
            {
                if (_start == null)
                    Mark();
                var now = DateTime.Now;
                var c = new LiveCaption
                {
                    Time = _start.Value,
                    RecordingPath = _startPath,
                    RecordingSeconds = _startSeconds,
                    DurationSeconds = Math.Max(0, (now - _start.Value).TotalSeconds),
                    Text = text
                };
                _start = null;
                return c;
            }
        }

        private void Mark()
        {
            _start = DateTime.Now;
            _startPath = _recordingPath;
            _startSeconds = _recordingSeconds;
        }
    }

    /// <summary>
    /// 이 PC(sherpa-onnx 한국어 스트리밍 Zipformer): 작업 프로세스 worker\FolderssVoice.Worker.exe listen에 모노 float32를 표준 입력으로 넘기고
    /// <see cref="DictationMessage"/>(partial·final)를 받는다. 소리는 PC 밖으로 나가지 않는다.
    /// 끝내면 입력을 닫아 남은 말을 확정하게 하고(늦게 온 확정 글도 <see cref="Caption"/>으로 낸다), 3초 안에 안 끝나면 프로세스를 끝낸다 — 화면은 기다리지 않는다.
    /// </summary>
    internal sealed class LocalLiveEngine : ILiveCaptionEngine
    {
        /// <summary>작업 프로세스가 한참 못 따라올 때 쌓아 둘 최대 조각 수(대략 1분). 넘으면 오래된 것부터 버린다.</summary>
        private const int MaxQueued = 600;

        private readonly object _gate = new object();
        private readonly Queue<byte[]> _pending = new Queue<byte[]>();
        private readonly UtteranceClock _clock = new UtteranceClock();
        private readonly StringBuilder _stderr = new StringBuilder();
        private readonly Process _process;
        private readonly AsrModel _refine;
        private readonly int _rate;
        private readonly Dictionary<int, LiveCaption> _byId = new Dictionary<int, LiveCaption>();   // 2단계가 바꿀 줄(최근 것만)
        private bool _inputDone;
        private volatile bool _stopped, _ready;
        private long _pushedChunks, _writtenChunks, _droppedChunks, _pushedSamples;   // 추적 로그용
        private float _peak;            // 추적 로그용: 지난 기록 뒤 가장 큰 소리(절댓값)
        private double _sumSquares;     // 〃 제곱합(평균 크기)
        private long _levelSamples;

        /// <param name="refine">2단계 모델(Whisper·SenseVoice, 확정된 말을 다시 받아써 글을 바꿈). null이면 1단계 글만.</param>
        public LocalLiveEngine(string pluginDirectory, string modelFolder, int sampleRate, AsrModel refine = null)
        {
            _refine = refine;
            _rate = sampleRate;
            string exe = TranscribeJob.WorkerPath(pluginDirectory);
            if (!File.Exists(exe))
                throw new FileNotFoundException("작업 프로세스가 플러그인에 없습니다: " + exe);
            var m = ModelCatalog.KoreanStreaming;
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var a in new[]
            {
                "listen", "--rate", sampleRate.ToString(CultureInfo.InvariantCulture),
                "--encoder", Path.Combine(modelFolder, m[0].Name), "--decoder", Path.Combine(modelFolder, m[1].Name),
                "--joiner", Path.Combine(modelFolder, m[2].Name), "--tokens", Path.Combine(modelFolder, m[3].Name)
            })
                info.ArgumentList.Add(a);
            if (refine != null)
            {
                info.ArgumentList.Add("--second");
                info.ArgumentList.Add(refine.Kind);
                info.ArgumentList.Add("--second-model");
                info.ArgumentList.Add(string.Join(";", refine.Models.Select(f => Path.Combine(modelFolder, f.Name))));
                info.ArgumentList.Add("--second-tokens");
                info.ArgumentList.Add(Path.Combine(modelFolder, refine.Tokens.Name));
                // 1단계가 한국어 전용이라 이 엔진은 콘텐츠 언어가 한국어일 때만 시작한다(LiveCaptionSettings.Reason) — 보정 언어도 명시한다
                info.ArgumentList.Add("--lang");
                info.ArgumentList.Add(ContentLanguage.Korean);
            }
            if (LiveTrace.Enabled)
            {
                info.ArgumentList.Add("--trace");
                info.ArgumentList.Add("1");
                LiveTrace.Write("engine", "start local rate=" + sampleRate + " refine=" + (refine?.Key ?? "none") + " args=" + string.Join(" ", info.ArgumentList.Select(a => a.Contains(Path.DirectorySeparatorChar) ? string.Join(";", a.Split(';').Select(Path.GetFileName)) : a)));
            }
            var p = new Process { StartInfo = info, EnableRaisingEvents = true };
            p.OutputDataReceived += (s, e) => OnLine(e.Data);
            p.ErrorDataReceived += (s, e) =>
            {
                if (e.Data == null)
                    return;
                if (e.Data.StartsWith("TRACE ", StringComparison.Ordinal))
                {
                    LiveTrace.Write("worker", e.Data.Substring(6));
                    return;
                }
                LiveTrace.Write("worker!", e.Data);
                lock (_stderr)
                {
                    _stderr.AppendLine(e.Data);
                    if (_stderr.Length > 4000)
                        _stderr.Remove(0, _stderr.Length - 4000);
                }
            };
            p.Exited += (s, e) =>
            {
                bool expected = _stopped;
                _stopped = true;
                LiveTrace.Write("engine", "worker exited code=" + SafeExitCode(p) + (expected ? "" : " (예상 못함)"));
                if (!expected)
                    Raise(() => Problem?.Invoke("이 PC 받아쓰기 작업 프로세스가 끝났습니다(종료 코드 " + SafeExitCode(p) + ")." + LastError(), true));
            };
            p.Start();
            JobObject.KillWithParent(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _process = p;
            // 소리는 캡처 스레드에서 큐에 넣고, 쓰기 스레드가 파이프로 보낸다(모델을 올리는 2~3초 동안 캡처 스레드가 막히지 않게)
            new Thread(() => WriteLoop(p.StandardInput.BaseStream)) { IsBackground = true, Name = "FolderssVoice live writer" }.Start();
        }

        public event Action<LiveCaption> Caption;
        public event Action<string> Partial;
        public event Action<string, bool> Problem;
        public event Action<LiveCaption, string> Revised;

        public string Target
        {
            get
            {
                if (!_ready)
                    return "이 PC 모델을 올리는 중…";
                return "이 PC에서 받아쓰는 중" + (_refine != null ? " + " + _refine.Kind switch { "whisper" => "Whisper", "sensevoice" => "SenseVoice", _ => _refine.Kind } + " 보정" : "") + "(소리를 보내지 않음)";
            }
        }
        public int Pending { get { return 0; } }
        public bool Stopped { get { return _stopped; } }

        /// <summary>이 PC에 없거나 크기가 다른 모델 파일.</summary>
        public static List<ModelFile> MissingModels(string modelFolder)
        {
            return ModelCatalog.Missing(modelFolder, ModelCatalog.KoreanStreaming);
        }

        public void Push(float[] samples, int count, string recordingPath, double? recordingSeconds)
        {
            if (count <= 0 || _stopped)
                return;
            _clock.Pushed(recordingPath, recordingSeconds);
            Interlocked.Increment(ref _pushedChunks);
            Interlocked.Add(ref _pushedSamples, count);
            if (LiveTrace.Enabled)
            {
                float peak = 0;
                double sum = 0;
                for (int i = 0; i < count; i++)
                {
                    float v = Math.Abs(samples[i]);
                    if (v > peak) peak = v;
                    sum += (double)samples[i] * samples[i];
                }
                lock (_gate)
                {
                    if (peak > _peak) _peak = peak;
                    _sumSquares += sum;
                    _levelSamples += count;
                }
            }
            var bytes = new byte[count * 4];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            lock (_gate)
            {
                if (_inputDone)
                    return;
                if (_pending.Count >= MaxQueued)
                {
                    _pending.Dequeue();
                    _droppedChunks++;
                }
                _pending.Enqueue(bytes);
                Monitor.Pulse(_gate);
            }
        }

        private void WriteLoop(Stream input)
        {
            var lastStat = DateTime.UtcNow;
            try
            {
                while (true)
                {
                    byte[] chunk;
                    int queued;
                    lock (_gate)
                    {
                        if (_pending.Count == 0 && !_inputDone)
                            Monitor.Wait(_gate, 1000);
                        if (_pending.Count == 0 && _inputDone)
                            break;
                        chunk = _pending.Count > 0 ? _pending.Dequeue() : null;
                        queued = _pending.Count;
                    }
                    if (LiveTrace.Enabled && (DateTime.UtcNow - lastStat).TotalSeconds >= 5)
                    {
                        string level;
                        lock (_gate)
                        {
                            double rms = _levelSamples > 0 ? Math.Sqrt(_sumSquares / _levelSamples) : 0;
                            level = " peak=" + Db(_peak) + " rms=" + Db(rms);
                            _peak = 0;
                            _sumSquares = 0;
                            _levelSamples = 0;
                        }
                        lastStat = DateTime.UtcNow;
                        LiveTrace.Write("queue", "pushed=" + Interlocked.Read(ref _pushedChunks) + " written=" + _writtenChunks + " queued=" + queued
                            + " dropped=" + _droppedChunks + " audio=" + (Interlocked.Read(ref _pushedSamples) / (double)Math.Max(1, _rate)).ToString("0.0", CultureInfo.InvariantCulture) + "s ready=" + _ready + level);
                    }
                    if (chunk == null)
                        continue;       // 1초 동안 소리가 안 옴(모니터링 멈춤 등) — 상태만 남긴다
                    input.Write(chunk, 0, chunk.Length);
                    input.Flush();
                    _writtenChunks++;
                }
            }
            catch (Exception) { /* 작업 프로세스가 먼저 끝남 — Exited가 알린다 */ }
            finally
            {
                try { input.Close(); } catch (Exception) { }
            }
        }

        private void OnLine(string line)
        {
            var m = DictationMessage.Parse(line);
            if (m == null)
                return;
            switch (m.Type)
            {
                case DictationMessage.Ready:
                    _ready = true;
                    LiveTrace.Write("engine", "ready");
                    break;
                case DictationMessage.Partial:
                    _clock.Partial(m.Text);
                    Raise(() => Partial?.Invoke(m.Text ?? ""));
                    break;
                case DictationMessage.Final:
                    if (!string.IsNullOrWhiteSpace(m.Text))
                    {
                        var c = _clock.Final(m.Text.Trim());
                        if (m.Id.HasValue)
                            lock (_byId)
                            {
                                _byId[m.Id.Value] = c;
                                _byId.Remove(m.Id.Value - 20);      // 2단계는 늦어도 몇 줄 안 — 오래된 것은 잊는다
                            }
                        Raise(() => Partial?.Invoke(""));
                        Raise(() => Caption?.Invoke(c));
                    }
                    break;
                case DictationMessage.Revise:
                    LiveCaption target = null;
                    if (m.Id.HasValue && !string.IsNullOrWhiteSpace(m.Text))
                        lock (_byId)
                            _byId.TryGetValue(m.Id.Value, out target);
                    if (target == null)
                        LiveTrace.Write("engine", "revise id=" + m.Id + " 받을 줄 없음(오래됨)");
                    if (target != null)
                        Raise(() => Revised?.Invoke(target, m.Text.Trim()));
                    break;
                case DictationMessage.Error:
                    if (m.Fatal)
                        _stopped = true;
                    LiveTrace.Write("engine", "error fatal=" + m.Fatal + " " + m.Text);
                    Raise(() => Problem?.Invoke(m.Text ?? "", m.Fatal));
                    break;
            }
        }

        public void Dispose()
        {
            if (_stopped && _inputDone)
                return;
            LiveTrace.Write("engine", "stop local");
            _stopped = true;
            lock (_gate)
            {
                _inputDone = true;
                Monitor.PulseAll(_gate);
            }
            var p = _process;
            Task.Run(() =>
            {
                try
                {
                    if (!p.WaitForExit(3000))
                        p.Kill(true);
                    else
                        p.WaitForExit();        // 남은 출력(마지막 확정 글)까지 받는다
                }
                catch (Exception) { }
                finally
                {
                    p.Dispose();
                }
            });
        }

        private string LastError()
        {
            lock (_stderr)
            {
                foreach (var l in _stderr.ToString().Split('\n').Reverse())
                    if (!string.IsNullOrWhiteSpace(l) && !l.Contains("resampler") && !l.Contains("sample_rate"))
                        return " " + l.Trim();
            }
            return "";
        }

        private static string Db(double v)
        {
            return v <= 1e-6 ? "-inf" : (20 * Math.Log10(v)).ToString("0", CultureInfo.InvariantCulture) + "dBFS";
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
    /// Windows 음성 인식(작업 프로세스 dictation\FolderssVoice.Dictation.exe, Microsoft 온라인 음성 인식). Windows가 마이크를 따로 연다 —
    /// <see cref="Push"/>는 녹음 위치만 기록한다. 언어는 저장값 → 한국어 → Windows 음성 언어 순으로 이 PC에 설치된 것 중에서 고른다.
    /// </summary>
    internal sealed class WindowsLiveEngine : ILiveCaptionEngine
    {
        private readonly UtteranceClock _clock = new UtteranceClock();
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private WindowsDictationEngine _engine;
        private string _language;
        private volatile bool _stopped;

        public WindowsLiveEngine(string pluginDirectory, string savedLanguage)
        {
            _ = StartAsync(pluginDirectory, savedLanguage);
        }

        public event Action<LiveCaption> Caption;
        public event Action<string> Partial;
        public event Action<string, bool> Problem;
        public event Action<LiveCaption, string> Revised { add { } remove { } }

        public string Target { get { return _language == null ? "Windows 음성 언어를 확인하는 중…" : "→ Microsoft 온라인 음성 인식(" + _language + ")"; } }
        public int Pending { get { return 0; } }
        public bool Stopped { get { return _stopped; } }

        private async Task StartAsync(string pluginDirectory, string savedLanguage)
        {
            try
            {
                var result = await WindowsDictationEngine.LanguagesAsync(pluginDirectory, _cancel.Token).ConfigureAwait(false);
                var items = result.Items ?? new List<DictationLanguage>();
                string lang = DictationText.ChooseLanguage(savedLanguage, items, result.System);
                if (lang == null)
                    throw new InvalidOperationException("이 PC에 Windows 음성 인식 언어가 없습니다. Windows 설정 > 시간 및 언어 > 음성에서 추가하세요.");
                if (_cancel.IsCancellationRequested)
                    return;
                var engine = new WindowsDictationEngine(pluginDirectory, lang);
                engine.Partial += t =>
                {
                    _clock.Partial(t);
                    Partial?.Invoke(t);
                };
                engine.Final += t =>
                {
                    if (string.IsNullOrWhiteSpace(t))
                        return;
                    var c = _clock.Final(t.Trim());
                    Partial?.Invoke("");
                    Caption?.Invoke(c);
                };
                engine.Problem += (code, text, fatal) =>
                {
                    if (fatal)
                        _stopped = true;
                    Problem?.Invoke(text, fatal);
                };
                _language = lang;
                engine.Start();
                _engine = engine;
                if (_cancel.IsCancellationRequested)
                    engine.Dispose();
                else if (!items.Any(l => string.Equals(l.Tag, "ko-KR", StringComparison.OrdinalIgnoreCase)))
                    Raise(() => Problem?.Invoke("Windows 음성 인식에 한국어가 없어 " + lang + "로 받아씁니다. 한국어는 '이 PC' 엔진을 쓰세요.", false));
            }
            catch (Exception ex)
            {
                if (_cancel.IsCancellationRequested)
                    return;
                _stopped = true;
                Raise(() => Problem?.Invoke("Windows 음성 인식을 시작하지 못했습니다: " + ex.Message, true));
            }
        }

        public void Push(float[] samples, int count, string recordingPath, double? recordingSeconds)
        {
            _clock.Pushed(recordingPath, recordingSeconds);
        }

        public void Dispose()
        {
            _stopped = true;
            _cancel.Cancel();
            var engine = Interlocked.Exchange(ref _engine, null);
            if (engine != null)
                Task.Run(() => engine.Dispose());       // 작업 프로세스 정리(최대 2초)를 화면이 기다리지 않게
        }

        private static void Raise(Action a)
        {
            try { a(); } catch (Exception) { }
        }
    }
}
