using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FolderssVoice.Core
{
    /// <summary>실시간 자막 한 줄.</summary>
    public sealed class LiveCaption
    {
        /// <summary>말이 시작된 벽시계 시각.</summary>
        public DateTime Time { get; set; }
        /// <summary>녹음 중에 시작한 말이면 그 녹음 파일과 녹음 기준 시각(초, 일시정지 구간 제외). 아니면 null.</summary>
        public string RecordingPath { get; set; }
        public double? RecordingSeconds { get; set; }
        public double DurationSeconds { get; set; }
        public string Text { get; set; }
    }

    /// <summary>실시간 자막 글 형식.</summary>
    public static class LiveCaptionText
    {
        /// <summary>녹음 옆에 남기는 실시간 자막 파일: <c>녹음.wav.live.txt</c>.</summary>
        public const string Suffix = ".live.txt";

        /// <summary>화면 표시용 시각: 녹음 중에 시작한 말은 녹음 기준(● 00:03:21), 아니면 벽시계(14:03:21).</summary>
        public static string TimeLabel(LiveCaption c)
        {
            return c.RecordingSeconds.HasValue ? "● " + Clock(c.RecordingSeconds.Value) : c.Time.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }

        public static string Clock(double seconds)
        {
            int s = (int)Math.Floor(Math.Max(0, seconds));
            return (s / 3600).ToString("00") + ":" + (s / 60 % 60).ToString("00") + ":" + (s % 60).ToString("00");
        }

        /// <summary><see cref="Format"/>으로 쓴 글을 다시 읽는다: (녹음 기준 초, 글). 형식이 아닌 줄은 건너뛴다.</summary>
        public static List<(double Seconds, string Text)> Parse(string content)
        {
            var list = new List<(double, string)>();
            foreach (var raw in (content ?? "").Split('\n'))
            {
                string line = raw.TrimEnd('\r').TrimStart('\uFEFF');
                int close = line.IndexOf(']');
                if (!line.StartsWith("[") || close < 0)
                    continue;
                var parts = line.Substring(1, close - 1).Split(':');
                if (parts.Length != 3 || !int.TryParse(parts[0], out int h) || !int.TryParse(parts[1], out int m)
                    || !double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sec))
                    continue;
                string text = line.Substring(close + 1).Trim();
                if (text.Length > 0)
                    list.Add((h * 3600 + m * 60 + sec, text));
            }
            list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            return list;
        }

        /// <summary>
        /// 녹음 중에 받아쓴 실시간 자막을 자막 표(<see cref="Transcript"/>)로: 화자 하나("실시간 자막"), 줄 끝은 다음 줄 시작(마지막은 녹음 끝, 최대 +10초).
        /// 녹음 파일 탭이 화자별 자막(.voice.json)이 없을 때 보여 준다 — 파일로 저장하지는 않는다(고치면 그때 .voice.json이 된다).
        /// </summary>
        public static Transcript ToTranscript(IReadOnlyList<(double Seconds, string Text)> lines, double duration)
        {
            var t = new Transcript { Engine = "실시간 자막" };
            t.Speakers.Add(new TranscriptSpeaker { Id = "live", Name = "실시간 자막" });
            for (int i = 0; i < lines.Count; i++)
            {
                double start = lines[i].Seconds;
                double end = i + 1 < lines.Count ? lines[i + 1].Seconds : Math.Min(start + 10, Math.Max(start + 0.5, duration));
                t.Lines.Add(new TranscriptLine { Start = start, End = Math.Max(start + 0.1, end), Speaker = "live", Text = lines[i].Text });
            }
            return t;
        }

        /// <summary>.live.txt 내용: 녹음 시각이 있는 줄만, 녹음 시각 순으로 "[00:03:21.4] 글".</summary>
        public static string Format(IEnumerable<LiveCaption> lines)
        {
            var sb = new System.Text.StringBuilder();
            var timed = new List<LiveCaption>();
            foreach (var c in lines)
                if (c.RecordingSeconds.HasValue)
                    timed.Add(c);
            timed.Sort((a, b) => a.RecordingSeconds.Value.CompareTo(b.RecordingSeconds.Value));
            foreach (var c in timed)
            {
                long tenths = (long)Math.Floor(Math.Max(0, c.RecordingSeconds.Value) * 10 + 1e-6);     // 1.2 → 12(소수 오차로 11이 되지 않게)
                sb.Append('[').Append(Clock(tenths / 10)).Append('.').Append(tenths % 10).Append("] ").Append(c.Text).Append("\r\n");
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// 실시간 자막(비동기, 말 단위). 캡처 스레드는 <see cref="Push"/>로 소리를 복사해 넣기만 한다.
    /// 백그라운드 두 단계: ① 말 구간 나누기(<see cref="SpeechChunker"/>) → ② 16 kHz로 바꿔 인식기에 하나씩 보냄.
    /// ②가 하나씩 차례로 보내므로 글은 말한 순서대로 나온다. <c>contextCaptions</c>가 1 이상이면 바로 앞에서 받아쓴 글 그만큼을
    /// 문맥(prompt)으로 함께 넘긴다(기본 0 = 넘기지 않음 — 대본 낭독에서는 나아졌지만 무관한 문장이 이어지는 대화에서는
    /// 앞 글에 끌려가 크게 나빠져, 당분간 끄고 설정에서 고르게 한다). 서버가 따라오지 못하면 가장 오래된 대기 조각부터 버린다.
    /// 이벤트는 백그라운드 스레드에서 온다(화면은 Dispatcher로 넘길 것). 처리기 예외는 삼킨다 — 호스트(Folderss)를 죽이지 않게.
    /// </summary>
    public sealed class LiveCaptioner : IDisposable
    {
        public const int RecognizerRate = 16000;
        /// <summary>
        /// 문맥으로 넘기는 글의 최대 길이(글자). faster-whisper는 prompt를 223토큰까지만 쓰고(한국어 약 340자) 넘는 앞부분을 버리므로
        /// 그보다 조금 짧게 끝부분만 보낸다.
        /// </summary>
        public const int MaxPromptChars = 300;
        /// <summary>문맥으로 넘길 수 있는 앞 글(줄) 개수의 최대.</summary>
        public const int MaxContextCaptions = 5;

        private sealed class Block
        {
            public float[] Samples;
            public DateTime Time;
            public string RecordingPath;
            public double? RecordingSeconds;
        }

        private sealed class Mark
        {
            public long Sample;
            public DateTime Time;
            public string RecordingPath;
            public double? RecordingSeconds;
        }

        private readonly int _rate;
        private readonly ISpeechRecognizer _recognizer;
        private readonly SpeechChunker _chunker;
        private readonly Channel<Block> _input;
        private readonly Channel<(SpeechChunk Chunk, Mark At)> _chunks;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly List<Mark> _marks = new List<Mark>();
        private readonly int _maxFailures;
        private int _pending, _dropped, _failures;
        private readonly int _contextCaptions;
        private readonly Queue<string> _context = new Queue<string>();   // 바로 앞에서 받아쓴 글(최대 _contextCaptions개) — 인식 단계 전용
        private long _fed;

        /// <param name="inputRate">Push로 넣는 소리의 샘플레이트(장치 샘플레이트)</param>
        /// <param name="maxPendingChunks">인식을 기다리는 말 조각 최대 개수. 넘치면 가장 오래된 것부터 버린다</param>
        /// <param name="maxConsecutiveFailures">연달아 이만큼 실패하면 멈춘다(서버가 꺼졌을 때 계속 보내지 않게)</param>
        /// <param name="contextCaptions">앞에서 받아쓴 글 몇 개를 다음 요청의 문맥(prompt)으로 넘길지. 0이면 넘기지 않는다(0~5)</param>
        public LiveCaptioner(int inputRate, ISpeechRecognizer recognizer, SpeechChunkerOptions options = null, int maxPendingChunks = 8, int maxConsecutiveFailures = 3, int contextCaptions = 0)
        {
            _contextCaptions = Math.Max(0, Math.Min(MaxContextCaptions, contextCaptions));
            _rate = inputRate;
            _recognizer = recognizer ?? throw new ArgumentNullException(nameof(recognizer));
            _chunker = new SpeechChunker(inputRate, options);
            _maxFailures = Math.Max(1, maxConsecutiveFailures);
            // 소리 블록(보통 10 ms): 2만 개 ≈ 200초. 말 나누기는 가벼워서 실제로는 거의 쌓이지 않는다
            _input = Channel.CreateBounded<Block>(new BoundedChannelOptions(20000) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
            // 서버가 밀려 대기열이 차면 가장 오래된 조각을 버린다(늦은 자막보다 지금 말이 중요)
            _chunks = Channel.CreateBounded<(SpeechChunk, Mark)>(
                new BoundedChannelOptions(Math.Max(1, maxPendingChunks)) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest },
                dropped =>
                {
                    Interlocked.Decrement(ref _pending);
                    int n = Interlocked.Increment(ref _dropped);
                    Report("인식 서버가 따라오지 못해 말 구간을 건너뛰었습니다(지금까지 " + n + "개).", false);
                });
            var chunking = Task.Run(ChunkLoop);
            var recognizing = Task.Run(RecognizeLoop);
            Completion = Task.WhenAll(chunking, recognizing);
        }

        /// <summary>인식된 줄(빈 글은 오지 않는다).</summary>
        public event Action<LiveCaption> Caption;
        /// <summary>문제 알림. fatal이면 실시간 자막이 멈췄다.</summary>
        public event Action<string, bool> Problem;

        /// <summary>인식을 기다리거나 진행 중인 말 조각 수.</summary>
        public int Pending { get { return Volatile.Read(ref _pending); } }
        /// <summary>서버가 따라오지 못해 버린 말 조각 수.</summary>
        public int Dropped { get { return Volatile.Read(ref _dropped); } }
        public bool Stopped { get { return _cancel.IsCancellationRequested; } }
        public string Target { get { return _recognizer.Target; } }
        /// <summary>두 백그라운드 단계가 모두 끝나면 완료(예외로 끝나지 않는다).</summary>
        public Task Completion { get; }

        /// <summary>
        /// 소리를 넣는다(캡처 스레드에서 불러도 됨 — 복사만 하고 돌아간다). <paramref name="recordingPath"/>·<paramref name="recordingSeconds"/>는
        /// 이 블록이 녹음 파일의 어디에 들어가는지(녹음 중이 아니거나 일시정지면 null).
        /// </summary>
        public void Push(float[] samples, int count, string recordingPath = null, double? recordingSeconds = null)
        {
            if (count <= 0 || _cancel.IsCancellationRequested)
                return;
            var copy = new float[count];
            Array.Copy(samples, copy, count);
            _input.Writer.TryWrite(new Block { Samples = copy, Time = DateTime.Now, RecordingPath = recordingPath, RecordingSeconds = recordingSeconds });
        }

        /// <summary>입력을 끝낸다: 하던 말 조각까지 인식하고 멈춘다(시험·정상 종료용). 끝까지 기다리려면 <see cref="Completion"/>.</summary>
        public void Complete()
        {
            _input.Writer.TryComplete();
        }

        /// <summary>대기 중인 조각과 진행 중인 요청을 취소한다. 기다리지 않는다.</summary>
        public void Dispose()
        {
            _input.Writer.TryComplete();
            try { _cancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task ChunkLoop()
        {
            var token = _cancel.Token;
            try
            {
                while (await _input.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (_input.Reader.TryRead(out var block))
                    {
                        _marks.Add(new Mark { Sample = _fed, Time = block.Time, RecordingPath = block.RecordingPath, RecordingSeconds = block.RecordingSeconds });
                        _fed += block.Samples.Length;
                        _chunker.Add(block.Samples, block.Samples.Length, EnqueueChunk);
                    }
                }
                _chunker.Flush(EnqueueChunk);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Report("실시간 자막 처리 중 오류: " + ex.Message, true);
                Stop();
            }
            finally
            {
                _chunks.Writer.TryComplete();
            }
        }

        private void EnqueueChunk(SpeechChunk chunk)
        {
            var at = MarkAt(chunk.StartSample);
            Interlocked.Increment(ref _pending);
            if (!_chunks.Writer.TryWrite((chunk, at)))
                Interlocked.Decrement(ref _pending);       // 이미 멈춤
        }

        /// <summary>조각 시작 샘플이 들어온 블록을 찾아 벽시계·녹음 시각을 계산한다. 지난 표시는 정리한다.</summary>
        private Mark MarkAt(long sample)
        {
            int i = _marks.Count - 1;
            while (i > 0 && _marks[i].Sample > sample)
                i--;
            var m = _marks[Math.Max(0, i)];
            double offset = (double)(sample - m.Sample) / _rate;
            var result = new Mark
            {
                Sample = sample,
                Time = m.Time.AddSeconds(offset),
                RecordingPath = m.RecordingSeconds.HasValue ? m.RecordingPath : null,
                RecordingSeconds = m.RecordingSeconds.HasValue ? m.RecordingSeconds + offset : null
            };
            if (i > 0)
                _marks.RemoveRange(0, i);       // 다음 조각은 이보다 앞에서 시작하지 않는다
            return result;
        }

        private async Task RecognizeLoop()
        {
            var token = _cancel.Token;
            try
            {
                while (await _chunks.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (_chunks.Reader.TryRead(out var item))
                    {
                        try
                        {
                            var samples = _rate == RecognizerRate ? item.Chunk.Samples : WavAudio.Resample(item.Chunk.Samples, _rate, RecognizerRate);
                            string prompt = _context.Count > 0 ? Tail(string.Join(" ", _context), MaxPromptChars) : null;
                            string text = (await _recognizer.RecognizeAsync(samples, RecognizerRate, token, prompt).ConfigureAwait(false) ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
                            _failures = 0;
                            if (text.Length > 0 && _contextCaptions > 0)
                            {
                                // 빈 글·실패한 조각은 문맥에 넣지 않는다
                                _context.Enqueue(text);
                                while (_context.Count > _contextCaptions)
                                    _context.Dequeue();
                            }
                            if (text.Length > 0)
                                Raise(new LiveCaption
                                {
                                    Time = item.At.Time,
                                    RecordingPath = item.At.RecordingPath,
                                    RecordingSeconds = item.At.RecordingSeconds,
                                    DurationSeconds = (double)item.Chunk.Samples.Length / _rate,
                                    Text = text
                                });
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            if (++_failures >= _maxFailures)
                            {
                                Report("실시간 자막을 멈췄습니다 — " + _failures + "번 연달아 실패: " + ex.Message, true);
                                Stop();
                                return;
                            }
                            Report(ex.Message, false);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _pending);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Report("실시간 자막 처리 중 오류: " + ex.Message, true);
                Stop();
            }
        }

        /// <summary>글의 끝 <paramref name="max"/>자. 낱말 중간에서 잘리면 그 낱말은 뺀다.</summary>
        internal static string Tail(string text, int max)
        {
            if (text.Length <= max)
                return text;
            string tail = text.Substring(text.Length - max);
            int space = tail.IndexOf(' ');
            return space >= 0 && space < tail.Length - 1 ? tail.Substring(space + 1) : tail;
        }

        private void Stop()
        {
            _input.Writer.TryComplete();
            try { _cancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        private void Raise(LiveCaption caption)
        {
            try { Caption?.Invoke(caption); } catch (Exception) { }
        }

        private void Report(string message, bool fatal)
        {
            try { Problem?.Invoke(message, fatal); } catch (Exception) { }
        }
    }
}
