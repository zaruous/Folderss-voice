using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using FolderssVoice.Core;
using SherpaOnnx;

namespace FolderssVoice.Worker
{
    /// <summary>
    /// 받아쓰기(이 PC, 스트리밍): FolderssVoice.Worker listen --rate 48000 --encoder e.onnx --decoder d.onnx --joiner j.onnx --tokens t.txt [--threads N] [--end-silence 초]
    ///   [--second whisper|sensevoice --second-model 파일[;파일] --second-tokens t.txt [--lang ko]] [--agc 0] [--trace 1]
    /// 표준 입력: 모노 float32(리틀 엔디언) 샘플이 --rate로 계속 들어온다. 입력이 닫히면 남은 말을 확정하고 끝낸다.
    /// 표준 출력: 한 줄에 <see cref="DictationMessage"/> JSON 하나 — ready, partial(말하는 중), final(말 끝 확정, id, start·end: 입력 소리 기준 초),
    /// revise(2단계: --second를 주면 확정된 말 덩어리의 소리를 그 모델로 다시 받아써 같은 id의 글을 바꾼다), error.
    /// 소리는 이 프로세스 밖으로 나가지 않는다. 샘플레이트 변환은 sherpa-onnx가 한다.
    /// </summary>
    internal static class Listener
    {
        /// <summary>
        /// 말을 시작한 뒤 이만큼 조용하면 한 덩어리로 확정한다(초). 글 내용은 이 값과 무관하고 끊는 위치·지연만 바뀐다.
        /// TTS 시험(docs/experiments/stt-quality): 0.8 → 대화(줄 사이 0.6초)가 4덩어리로 뭉침, 확정 지연 1.31초 /
        /// 0.5 → 대화 한 곳만 합쳐지고 나머지는 쉼표·문장 끝에서 나뉨, 1.01초 / 0.3 → 합쳐짐 없지만 낱말 중간까지 쪼갬.
        /// </summary>
        private const float EndSilence = 0.5f;

        /// <summary>스트림을 만들 때 앞에 넣는 무음(밀리초). <see cref="Program"/>의 자막 만들기 스트리밍 인식도 같은 값을 쓴다.</summary>
        internal const int LeadSilenceMs = 1000;

        /// <summary>--trace 1: 표준 오류에 "TRACE …" 줄로 상태를 남긴다(개발용, 플러그인이 추적 로그에 옮긴다).</summary>
        internal static bool TraceOn;

        internal static void Trace(string text)
        {
            if (!TraceOn)
                return;
            lock (EmitGate)
                Console.Error.WriteLine("TRACE " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text);
        }

        public static int Run(Dictionary<string, string> o)
        {
            TraceOn = o.TryGetValue("trace", out var tr) && tr == "1";
            int rate = int.Parse(Program.Need(o, "rate"), CultureInfo.InvariantCulture);
            if (rate < 8000 || rate > 384000)
                throw new ArgumentException("--rate 값이 이상합니다: " + rate);
            int threads = o.TryGetValue("threads", out var th) ? int.Parse(th, CultureInfo.InvariantCulture) : Math.Max(1, Math.Min(2, Environment.ProcessorCount - 1));

            var config = new OnlineRecognizerConfig();
            config.FeatConfig.SampleRate = 16000;
            config.FeatConfig.FeatureDim = 80;
            config.ModelConfig.Transducer.Encoder = Program.Need(o, "encoder");
            config.ModelConfig.Transducer.Decoder = Program.Need(o, "decoder");
            config.ModelConfig.Transducer.Joiner = Program.Need(o, "joiner");
            config.ModelConfig.Tokens = Program.Need(o, "tokens");
            config.ModelConfig.NumThreads = threads;
            config.ModelConfig.Provider = "cpu";
            config.DecodingMethod = "greedy_search";
            config.MaxActivePaths = 4;
            config.EnableEndpoint = 1;
            config.Rule1MinTrailingSilence = 2.4f;      // 아무 말 없이 이만큼 지나면 비운다
            config.Rule2MinTrailingSilence = o.TryGetValue("end-silence", out var es) ? float.Parse(es, CultureInfo.InvariantCulture) : EndSilence;
            config.Rule3MinUtteranceLength = 20f;       // 쉬지 않고 길게 말해도 20초마다 끊는다

            foreach (var f in new[] { config.ModelConfig.Transducer.Encoder, config.ModelConfig.Transducer.Decoder, config.ModelConfig.Transducer.Joiner, config.ModelConfig.Tokens })
                if (!File.Exists(f))
                    throw new FileNotFoundException("모델 파일이 없습니다: " + f);

            Refiner refiner = null;
            if (o.TryGetValue("second", out var secondKind))
                refiner = new Refiner(secondKind, Program.Need(o, "second-model"), Program.Need(o, "second-tokens"),
                    o.TryGetValue("lang", out var lang) ? lang : "ko", Math.Max(1, Math.Min(4, Environment.ProcessorCount - 2)),
                    o.TryGetValue("second-backlog", out var bl) ? int.Parse(bl, CultureInfo.InvariantCulture) : 3);

            using (var recognizer = new OnlineRecognizer(config))
            using (var stream = recognizer.CreateStream())
            {
                // 스트림 맨 앞에 무음이 없으면 이 모델은 첫 몇 초의 낱말을 빠뜨린다(그 사이 끝점이 잘못 잡혀 문장이 쪼개지기도 함).
                // TTS 시험 음성 2-1·7-1에서 확인: 앞 무음 0.15초 → 가운데 낱말이 빠짐, 1초 → 거의 정확(docs/experiments/stt-quality).
                stream.AcceptWaveform(rate, new float[rate * LeadSilenceMs / 1000]);
                Emit(new DictationMessage { Type = DictationMessage.Ready });
                Trace("ready rate=" + rate + " threads=" + threads + " endSilence=" + config.Rule2MinTrailingSilence + " second=" + (refiner != null ? secondKind : "none"));
                var started = DateTime.UtcNow;
                var lastStat = started;
                var state = new Segment { Rate = rate, Refiner = refiner };
                var agc = o.TryGetValue("agc", out var ag) && ag == "0" ? null : new Agc(rate);
                var input = Console.OpenStandardInput();
                var bytes = new byte[rate / 10 * 4];     // 0.1초씩
                int carry = 0;
                while (true)
                {
                    int n = input.Read(bytes, carry, bytes.Length - carry);
                    if (n <= 0)
                        break;
                    int total = carry + n, count = total / 4;
                    var samples = new float[count];
                    Buffer.BlockCopy(bytes, 0, samples, 0, count * 4);
                    carry = total - count * 4;          // 샘플 하나가 두 번에 나뉘어 온 경우
                    if (carry > 0)
                        Buffer.BlockCopy(bytes, count * 4, bytes, 0, carry);
                    if (count == 0)
                        continue;
                    agc?.Apply(samples);
                    stream.AcceptWaveform(rate, samples);
                    state.Received += count;
                    state.Audio.AddRange(samples);
                    if (TraceOn && (DateTime.UtcNow - lastStat).TotalSeconds >= 5)
                    {
                        lastStat = DateTime.UtcNow;
                        Trace("stream audio=" + state.Now.ToString("0.0", CultureInfo.InvariantCulture) + "s wall=" + (lastStat - started).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                            + "s segment=" + ((double)state.Audio.Count / rate).ToString("0.0", CultureInfo.InvariantCulture) + "s shown=\"" + state.Shown + "\"" + (agc != null ? " gain=" + agc.GainDb : "") + (refiner != null ? " refineBacklog=" + refiner.Backlog : ""));
                    }
                    Decode(recognizer, stream, state);
                }

                // 입력이 닫힘([중지]): 끝 말이 잘리지 않게 조금 조용한 소리를 넣고 마무리한다
                stream.AcceptWaveform(rate, new float[rate * 6 / 10]);
                stream.InputFinished();
                while (recognizer.IsReady(stream))
                    recognizer.Decode(stream);
                string last = Clean(recognizer.GetResult(stream).Text);
                if (last.Length > 0)
                    state.Finish(last);
            }
            refiner?.Finish(o.TryGetValue("second-wait", out var sw) ? int.Parse(sw, CultureInfo.InvariantCulture) : 10000);     // 남은 2단계를 마저(화면은 3초까지만 기다린다)
            return 0;
        }

        /// <summary>지금 말 한 덩어리의 상태. 시각은 입력 소리 기준 초(앞에 넣은 무음 제외).</summary>
        private sealed class Segment
        {
            public int Rate;
            public long Received;
            public string Shown = "";
            public double? Start;
            public int Count;
            public Refiner Refiner;
            /// <summary>지난 끝점 뒤로 들어온 소리(입력 샘플레이트) — 2단계에 넘긴다. 끝점 규칙(20초)으로 길이가 묶인다.</summary>
            public readonly List<float> Audio = new List<float>();
            public double Now { get { return Math.Round((double)Received / Rate, 2); } }

            /// <summary>
            /// 끝점을 알아챈 때는 말이 끝나고 약 1.1~1.3초 뒤(끝점 쉼 0.5초 + 모델 지연)라 다음 말 앞부분이 이미 들어와 있을 수 있다
            /// (TTS 시험: 줄 사이 1초에서 0.1~0.3초 겹침 → 2단계가 다음 말 첫 낱말을 앞 덩어리에 붙이거나 지어냄).
            /// 그래서 2단계에는 끝점 0.6초 전까지만 넘기고, 그 0.6초는 다음 덩어리 앞에 남긴다.
            /// </summary>
            private const double CarrySeconds = 0.6;

            /// <summary>말 덩어리 하나를 확정해 final을 내고, 그 소리를 2단계에 넘긴다.</summary>
            public void Finish(string text)
            {
                int id = ++Count;
                Emit(new DictationMessage { Type = DictationMessage.Final, Id = id, Text = text, Start = Start ?? Now, End = Now });
                Trace("final id=" + id + " at=" + Now.ToString("0.00", CultureInfo.InvariantCulture) + "s audio=" + ((double)Math.Max(0, Audio.Count - Carry) / Rate).ToString("0.00", CultureInfo.InvariantCulture) + "s text=\"" + text + "\"");
                if (Refiner != null)
                    Refiner.Enqueue(id, Audio.GetRange(0, Math.Max(0, Audio.Count - Carry)).ToArray(), Rate, text);
                Reset();
            }

            public void Reset()
            {
                int keep = Math.Min(Carry, Audio.Count);
                Audio.RemoveRange(0, Audio.Count - keep);
                Shown = "";
                Start = null;
            }

            private int Carry { get { return (int)(Rate * CarrySeconds); } }
        }

        /// <summary>
        /// 쌓인 소리를 풀고, 글이 바뀌면 partial, 말이 끝났으면 final을 낸다.
        /// final에는 말 덩어리의 시각(start: 글이 처음 나온 때 — 실제 말 시작보다 조금 늦음, end: 끝점을 알아챈 때)을 붙인다.
        /// </summary>
        private static void Decode(OnlineRecognizer recognizer, OnlineStream stream, Segment seg)
        {
            while (recognizer.IsReady(stream))
                recognizer.Decode(stream);
            string text = Clean(recognizer.GetResult(stream).Text);
            if (text.Length > 0 && seg.Start == null)
                seg.Start = seg.Now;
            if (recognizer.IsEndpoint(stream))
            {
                if (text.Length > 0)
                    seg.Finish(text);
                else
                {
                    if (seg.Shown.Length > 0)
                        Emit(new DictationMessage { Type = DictationMessage.Partial, Text = "" });
                    seg.Reset();
                }
                recognizer.Reset(stream);
                return;
            }
            if (text != seg.Shown)
                Emit(new DictationMessage { Type = DictationMessage.Partial, Text = text });
            seg.Shown = text;
        }

        private static string Clean(string text)
        {
            return (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        }

        /// <summary>
        /// 자동 소리 크기 맞춤. 마이크가 작으면(노트북 내장 마이크·멀리서 말함) 모델이 말을 못 알아듣는다 — TTS 시험: 말 최대 -29dBFS까지는 정상,
        /// -35dBFS에서는 거의 비어 나옴. 실제 사용 로그에서 말 최대가 -26~-37dBFS라 아무 글도 안 나온 일이 있었다.
        /// 최근 최대값(바로 올라가고 초당 약 3dB씩 내려감)을 -6dBFS로 맞추되 키우는 것은 최대 20dB, 줄이는 것은 곧바로. 2단계 보정도 키운 소리를 받는다.
        /// </summary>
        internal sealed class Agc
        {
            private const float Target = 0.5f, MaxGain = 10f, SpeechPeak = 0.01f;
            private readonly int _rate;
            private float _env = 0.05f, _gain = 1f;

            public Agc(int rate) { _rate = rate; }

            public string GainDb { get { return (20 * Math.Log10(_gain)).ToString("0", CultureInfo.InvariantCulture) + "dB"; } }

            public void Apply(float[] x)
            {
                float peak = 0;
                foreach (var v in x)
                    peak = Math.Max(peak, Math.Abs(v));
                float decay = (float)Math.Pow(10, -3.0 / 20 * x.Length / _rate);     // 초당 3dB씩 내려감
                // 말소리로 보이는 크기(-40dBFS 이상)일 때만 잰다. 조용할 때는 그대로 두어 잡음을 더 키우지 않는다
                // (처음 구현은 조용할 때도 내려가 늘 최대로 키웠고, 잡음에서 "아"·"올랄라" 같은 글과 보정의 "(끝)"이 나왔다).
                if (peak >= SpeechPeak)
                    _env = peak > _env ? peak : Math.Max(peak, _env * decay);
                float want = Math.Max(1f, Math.Min(MaxGain, Target / _env));
                _gain = want < _gain ? want : _gain + (want - _gain) * 0.2f;
                if (Math.Abs(_gain - 1f) < 0.01f)
                    return;
                for (int i = 0; i < x.Length; i++)
                    x[i] = Math.Max(-1f, Math.Min(1f, x[i] * _gain));
            }
        }

        private static readonly object EmitGate = new object();

        internal static void Emit(DictationMessage m)
        {
            lock (EmitGate)     // 스트리밍과 2단계 스레드가 함께 쓴다
            {
                Console.Out.WriteLine(m.ToLine());
                Console.Out.Flush();
            }
        }

        /// <summary>
        /// 2단계: 확정된 말 덩어리의 소리를 비스트리밍 모델(Whisper·SenseVoice)로 다시 받아쓴다. 따로 스레드에서 돌아 스트리밍을 막지 않는다.
        /// 밀리면(대기 3개 넘음) 오래된 것부터 건너뛴다 — 그 덩어리는 1단계 글이 그대로 남는다(실시간성 우선).
        /// 모델이 없는 말을 지어내는 경우(아주 짧은 소리, 길이가 1단계와 크게 다름)는 바꾸지 않는다.
        /// </summary>
        internal sealed class Refiner
        {
            private readonly int _maxBacklog;     // 기본 3. 시험에서 실시간보다 빨리 넣을 때는 크게(건너뛰지 않게)
            private readonly BlockingCollection<(int Id, float[] Samples, int Rate, string First)> _jobs = new BlockingCollection<(int, float[], int, string)>();
            private readonly Thread _thread;

            public Refiner(string kind, string models, string tokens, string lang, int threads, int maxBacklog)
            {
                _maxBacklog = Math.Max(1, maxBacklog);
                foreach (var f in models.Split(';'))
                    if (!File.Exists(f))
                        throw new FileNotFoundException("2단계 모델 파일이 없습니다: " + f);
                _thread = new Thread(() => Loop(kind, models, tokens, lang, threads)) { IsBackground = true, Name = "refine" };
                _thread.Start();
            }

            public void Enqueue(int id, float[] samples, int rate, string first)
            {
                if (_jobs.IsAddingCompleted)
                    return;
                while (_jobs.Count >= _maxBacklog && _jobs.TryTake(out var dropped))
                    Trace("refine drop id=" + dropped.Id + " (밀림 — 1단계 글 유지)");
                _jobs.Add((id, samples, rate, first));
            }

            public int Backlog { get { return _jobs.Count; } }

            private static string Sec(double s) { return s.ToString("0.00", CultureInfo.InvariantCulture) + "s"; }

            public void Finish(int timeoutMs)
            {
                _jobs.CompleteAdding();
                _thread.Join(timeoutMs);
            }

            private void Loop(string kind, string models, string tokens, string lang, int threads)
            {
                Program.IRecognizer recognizer;
                var loadWatch = Stopwatch.StartNew();
                try
                {
                    recognizer = new Program.LocalRecognizer(Program.CreateRecognizer(kind, models, tokens, lang, threads), kind == "whisper");
                    Trace("refine loaded kind=" + kind + " threads=" + threads + " took=" + loadWatch.ElapsedMilliseconds + "ms");
                }
                catch (Exception ex)
                {
                    Emit(DictationMessage.MakeError(DictationMessage.CodeOther, "2단계 모델을 올리지 못해 1단계 글만 냅니다: " + ex.Message, false));
                    foreach (var _ in _jobs.GetConsumingEnumerable()) { }
                    return;
                }
                using (recognizer)
                    foreach (var job in _jobs.GetConsumingEnumerable())
                    {
                        double seconds = (double)job.Samples.Length / job.Rate;
                        if (seconds < 0.4)
                        {
                            Trace("refine skip id=" + job.Id + " audio=" + Sec(seconds) + " (너무 짧음)");
                            continue;
                        }
                        string text;
                        var watch = Stopwatch.StartNew();
                        try
                        {
                            text = Clean(recognizer.Recognize(job.Samples, job.Rate));
                        }
                        catch (Exception ex)
                        {
                            Trace("refine fail id=" + job.Id + " " + ex.Message);
                            continue;
                        }
                        bool ok = Plausible(job.First, text, seconds);
                        Trace("refine id=" + job.Id + " audio=" + Sec(seconds) + " took=" + watch.ElapsedMilliseconds + "ms backlog=" + _jobs.Count
                            + " result=" + (ok ? "바꿈" : text == job.First ? "같음" : "버림") + " text=\"" + text + "\"");
                        if (ok)
                            Emit(new DictationMessage { Type = DictationMessage.Revise, Id = job.Id, Text = StripBrackets(text) });
                    }
            }

            /// <summary>
            /// 2단계 글로 바꿔도 되나. 기준은 1단계 글이 아니라 소리 길이다 — 1단계가 말을 거의 못 알아들은 때일수록 2단계가 필요하다
            /// (실제 마이크: 1단계 "자꾸" / 2단계 "소리를 자동으로 맞추게 고쳤고"를 예전 기준이 버렸다).
            /// 버리는 것: 빈 글·1단계와 같은 글, 괄호로만 된 글("(끝)" 같은 소리 설명), Whisper가 무음·잡음에 흔히 지어내는 문구,
            /// 소리 길이에 비해 글자가 너무 많음(초당 8자 + 4 초과 — 한국어 말은 초당 5~7음절), 1단계보다 크게 짧음(통째 누락).
            /// </summary>
            internal static bool Plausible(string first, string second, double seconds)
            {
                string text = StripBrackets(second);
                int a = Letters(first), b = Letters(text);
                if (b == 0 || second == first)
                    return false;
                if (Hallucinations.Contains(OnlyLetters(text)))
                    return false;
                return b <= seconds * 8 + 4 && b * 2 + 6 >= a;
            }

            private static readonly HashSet<string> Hallucinations = new HashSet<string>
            {
                "감사합니다", "고맙습니다", "시청해주셔서감사합니다", "시청해주셔서고맙습니다", "구독과좋아요부탁드립니다", "다음영상에서만나요", "끝"
            };

            /// <summary>괄호·대괄호 안(소리 설명)을 뺀다.</summary>
            private static string StripBrackets(string s)
            {
                var sb = new System.Text.StringBuilder();
                int depth = 0;
                foreach (char c in s ?? "")
                {
                    if (c == '(' || c == '[' || c == '（') depth++;
                    else if ((c == ')' || c == ']' || c == '）') && depth > 0) depth--;
                    else if (depth == 0) sb.Append(c);
                }
                return sb.ToString().Trim();
            }

            private static string OnlyLetters(string s)
            {
                var sb = new System.Text.StringBuilder();
                foreach (char c in s)
                    if (char.IsLetterOrDigit(c))
                        sb.Append(c);
                return sb.ToString();
            }

            private static int Letters(string s)
            {
                int n = 0;
                foreach (char c in s ?? "")
                    if (char.IsLetterOrDigit(c))
                        n++;
                return n;
            }
        }
    }
}
