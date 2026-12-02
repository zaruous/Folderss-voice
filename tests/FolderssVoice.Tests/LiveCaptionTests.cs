using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    /// <summary>합성 신호: 잡음 바닥 위에 소리 버스트(구간).</summary>
    internal static class Signal
    {
        /// <summary>
        /// <paramref name="seconds"/> 길이, 바탕 잡음 <paramref name="noiseDb"/>(dBFS RMS), 그 위에 (시작초, 끝초, 크기dB) 버스트.
        /// 버스트는 음성 대역 톤 두 개를 음절처럼 4 Hz로 오르내리게 한 소리.
        /// </summary>
        public static float[] Make(int rate, double seconds, double noiseDb, params (double From, double To, double Db)[] bursts)
        {
            var rng = new Random(11);
            var x = new float[(int)(rate * seconds)];
            double noise = Math.Pow(10, noiseDb / 20) * Math.Sqrt(3);      // 균등 분포 RMS = a/√3
            for (int i = 0; i < x.Length; i++)
                x[i] = (float)((rng.NextDouble() * 2 - 1) * noise);
            foreach (var b in bursts)
            {
                double amp = Math.Pow(10, b.Db / 20) * Math.Sqrt(2) / 2;     // 톤 두 개 합의 RMS ≈ 목표(음절 꼭대기)
                for (int i = (int)(b.From * rate); i < Math.Min(x.Length, (int)(b.To * rate)); i++)
                {
                    double t = (double)i / rate;
                    // 음절처럼 초당 4번 크기가 오르내린다(골에서 −14 dB) — 일정한 소리는 5초 뒤 잡음으로 보므로
                    double env = 0.6 + 0.4 * Math.Cos(2 * Math.PI * 4 * (t - b.From));
                    x[i] += (float)(amp * env * (Math.Sin(2 * Math.PI * 220 * t) + Math.Sin(2 * Math.PI * 1300 * t)));
                }
            }
            return x;
        }

        public static List<SpeechChunk> Chunk(float[] x, int rate, SpeechChunkerOptions o = null, int block = 0)
        {
            var c = new SpeechChunker(rate, o);
            var list = new List<SpeechChunk>();
            if (block <= 0)
                c.Add(x, x.Length, list.Add);
            else
                for (int i = 0; i < x.Length; i += block)
                {
                    int n = Math.Min(block, x.Length - i);
                    var part = new float[n];
                    Array.Copy(x, i, part, 0, n);
                    c.Add(part, n, list.Add);
                }
            c.Flush(list.Add);
            return list;
        }
    }

    public sealed class SpeechChunkerTests
    {
        private const int Rate = 16000;
        private const double Frame = 0.02;
        private static readonly SpeechChunkerOptions D = new SpeechChunkerOptions();
        /// <summary>말 구간 경계만 보는 시험용: 짧은 조각 합치기를 끈다(합치기는 아래 Merge_ 시험에서 따로).</summary>
        internal static SpeechChunkerOptions NoMerge() { return new SpeechChunkerOptions { MinChunkMs = 0 }; }
        private static readonly double Pre = D.PreRollMs / 1000.0, Tail = D.TailMs / 1000.0;

        private static double Start(SpeechChunk c) { return (double)c.StartSample / Rate; }
        private static double End(SpeechChunk c) { return (double)(c.StartSample + c.Samples.Length) / Rate; }

        [Fact]
        public void TwoBursts_TwoChunks_WithPreRollAndTail()
        {
            // 1초 무음 → 1.5초 소리 → 1초 무음 → 2초 소리 → 1초 무음
            var x = Signal.Make(Rate, 6.5, -70, (1.0, 2.5, -20), (3.5, 5.5, -20));
            var chunks = Signal.Chunk(x, Rate, NoMerge());

            Assert.Equal(2, chunks.Count);
            // 시작 = 소리 시작 − 앞 여유, 끝 = 소리 끝 + 뒤 여유 (프레임 하나 오차)
            Assert.InRange(Start(chunks[0]), 1.0 - Pre - Frame, 1.0 - Pre + Frame);
            Assert.InRange(End(chunks[0]), 2.5 + Tail - Frame, 2.5 + Tail + Frame);
            Assert.InRange(Start(chunks[1]), 3.5 - Pre - Frame, 3.5 - Pre + Frame);
            Assert.InRange(End(chunks[1]), 5.5 + Tail - Frame, 5.5 + Tail + Frame);
            Assert.All(chunks, c => Assert.False(c.Forced));
            // 조각의 샘플은 원본 그대로
            Assert.Equal(x.Skip((int)chunks[1].StartSample).Take(100), chunks[1].Samples.Take(100));
        }

        [Fact]
        public void ShortPause_InsideSpeech_StaysOneChunk()
        {
            // 0.5초 쉼은 끝 판정(0.8초)보다 짧다 → 한 조각
            var x = Signal.Make(Rate, 5, -70, (1.0, 2.0, -20), (2.5, 3.5, -20));
            var chunks = Signal.Chunk(x, Rate, NoMerge());
            Assert.Single(chunks);
            Assert.InRange(End(chunks[0]), 3.5 + Tail - Frame, 3.5 + Tail + Frame);

            // 1.2초 쉼은 끝 판정보다 길다 → 두 조각(합치기를 끄면)
            Assert.Equal(2, Signal.Chunk(Signal.Make(Rate, 6, -70, (1.0, 2.0, -20), (3.2, 4.0, -20)), Rate, NoMerge()).Count);
        }

        [Fact]
        public void LongSpeech_ForcedSplitAtMaxLength_Exact()
        {
            var o = new SpeechChunkerOptions { MaxChunkMs = 5000, SplitSearchMs = 0 };
            var x = Signal.Make(Rate, 14, -70, (1.0, 13.0, -20));          // 12초 연속
            var chunks = Signal.Chunk(x, Rate, o);

            Assert.Equal(3, chunks.Count);
            Assert.True(chunks[0].Forced);
            Assert.True(chunks[1].Forced);
            Assert.False(chunks[2].Forced);
            Assert.All(chunks.Take(2), c => Assert.InRange(c.Samples.Length, 5000 * Rate / 1000 - 1, 5000 * Rate / 1000 + (int)(Frame * Rate)));
            // 이어지는 조각은 빈틈·겹침 없이 붙는다
            Assert.Equal(chunks[0].StartSample + chunks[0].Samples.Length, chunks[1].StartSample);
            Assert.Equal(chunks[1].StartSample + chunks[1].Samples.Length, chunks[2].StartSample);
            Assert.InRange(End(chunks[2]), 13.0 + Tail - Frame, 13.0 + Tail + Frame);
        }

        [Fact]
        public void LongSpeech_ForcedSplitAtQuietestPoint()
        {
            // 기본: 최대 길이 직전 몇 초 안에서 가장 조용한 곳(음절 사이 골)에서 끊는다
            var o = new SpeechChunkerOptions { MaxChunkMs = 5000, SplitSearchMs = 2000 };
            var x = Signal.Make(Rate, 14, -70, (1.0, 13.0, -20));
            var chunks = Signal.Chunk(x, Rate, o);

            Assert.True(chunks.Count >= 3);
            Assert.All(chunks.Take(chunks.Count - 1), c => Assert.True(c.Forced));
            for (int i = 1; i < chunks.Count; i++)
                Assert.Equal(chunks[i - 1].StartSample + chunks[i - 1].Samples.Length, chunks[i].StartSample);   // 빈틈·겹침 없음
            Assert.All(chunks, c => Assert.True(c.Samples.Length <= 5000 * Rate / 1000 + Frame * Rate));
            Assert.All(chunks.Take(chunks.Count - 1), c => Assert.True(c.Samples.Length >= 3000 * Rate / 1000 - Frame * Rate));   // 찾는 범위 안
            // 끊은 곳은 음절의 골 근처: 크기 곡선 0.6 + 0.4·cos(2π·4·(t − 1))의 최소(t − 1 = 0.125 + k/4)에서 한 프레임 안.
            // 말이 끝난 뒤(13초 뒤 쉼)에서 끊었으면 그곳이 가장 조용한 곳이다
            foreach (var c in chunks.Take(chunks.Count - 1).Where(c => End(c) < 13.0))
            {
                double t = End(c) - 1.0;
                double phase = (t - 0.125) * 4 - Math.Round((t - 0.125) * 4);
                Assert.True(Math.Abs(phase) / 4 <= Frame + 1e-9, "끊은 곳 " + End(c).ToString("0.000") + "초가 골에서 " + (Math.Abs(phase) / 4).ToString("0.000") + "초");
            }
            Assert.InRange(End(chunks.Last()), 13.0, 13.0 + Math.Max(Tail, D.HangoverMs / 1000.0) + Frame);
        }

        [Fact]
        public void ShortBlip_Dropped_ButMinLengthKept()
        {
            // 0.2초 소리(책상 두드림)는 버리고, 0.5초는 남긴다(최소 0.4초)
            var x = Signal.Make(Rate, 5, -70, (1.0, 1.2, -15), (3.0, 3.5, -20));
            var chunks = Signal.Chunk(x, Rate);
            Assert.Single(chunks);
            Assert.InRange(Start(chunks[0]), 3.0 - Pre - Frame, 3.0 - Pre + Frame);
        }

        [Fact]
        public void QuietRoom_VeryLowSound_NotSpeech()
        {
            // 잡음 바닥보다는 크지만 −50 dBFS보다 작은 소리는 말로 보지 않는다
            var x = Signal.Make(Rate, 4, -85, (1.0, 3.0, -58));
            Assert.Empty(Signal.Chunk(x, Rate));
        }

        [Fact]
        public void NoiseFloor_AdaptsToFan_SpeechStillDetected()
        {
            // 처음 2초 −70 dB, 이후 선풍기(−40 dB 잡음)가 켜진 상태로 12초 → 바닥이 따라 올라가 잡음 자체는 말로 계속 잡히지 않는다
            int n = Rate * 20;
            var x = Signal.Make(Rate, 20, -70, (16.0, 17.5, -15));
            var rng = new Random(5);
            for (int i = 2 * Rate; i < n; i++)
                x[i] += (float)((rng.NextDouble() * 2 - 1) * Math.Pow(10, -40 / 20.0) * Math.Sqrt(3));
            var c = new SpeechChunker(Rate);
            var chunks = new List<SpeechChunk>();
            c.Add(x, x.Length, chunks.Add);
            c.Flush(chunks.Add);

            Assert.InRange(c.NoiseFloorDb, -43, -37);
            // 선풍기가 켜진 순간 잡음은 한 조각으로 잡힐 수 있지만(바닥이 따라가는 중), 이후 말 구간은 따로 잡힌다
            var speech = chunks.Where(ch => Start(ch) > 10).ToList();
            Assert.Single(speech);
            Assert.InRange(Start(speech[0]), 16.0 - Pre - Frame, 16.0 - Pre + Frame);
            Assert.True(chunks.Count <= 2, "조각 수 " + chunks.Count);
        }

        [Fact]
        public void BlockSize_DoesNotChangeResult()
        {
            var x = Signal.Make(Rate, 6, -65, (0.8, 2.0, -25), (3.1, 4.9, -18));
            var whole = Signal.Chunk(x, Rate);
            var blocks = Signal.Chunk(x, Rate, null, 160 * 3 + 7);         // 프레임과 맞지 않는 크기
            Assert.Equal(whole.Select(c => (c.StartSample, c.Samples.Length)), blocks.Select(c => (c.StartSample, c.Samples.Length)));
        }

        [Fact]
        public void Flush_EmitsSpeechInProgress()
        {
            var x = Signal.Make(Rate, 3, -70, (1.0, 3.0, -20));            // 끝날 때까지 말하는 중
            var chunks = Signal.Chunk(x, Rate);
            Assert.Single(chunks);
            Assert.InRange(End(chunks[0]), 3.0 - Frame, 3.0);
        }

        [Fact]
        public void StartsLoud_FloorFallsThenDetects()
        {
            // 첫 프레임부터 소리(바닥이 소리 크기로 시작) → 쉼에서 바닥이 내려가고 다음 말은 잡힌다
            var x = Signal.Make(Rate, 6, -70, (0.0, 1.0, -20), (3.0, 4.0, -20));
            var chunks = Signal.Chunk(x, Rate, NoMerge());
            Assert.Contains(chunks, ch => Math.Abs(Start(ch) - (3.0 - Pre)) <= Frame);
        }

        // ── 짧은 조각 합치기 ──

        [Fact]
        public void Merge_ShortUtterancesWithin2_5s_BecomeOneChunk_StartAtFirstSpeech()
        {
            // 1초 말 → 1.5초 쉼 → 1초 말: 각각 3초 미만이라 하나로 합친다(사이 쉼 포함)
            var x = Signal.Make(Rate, 8, -70, (1.0, 2.0, -20), (3.5, 4.5, -20));
            var chunks = Signal.Chunk(x, Rate);
            var c = Assert.Single(chunks);
            Assert.InRange(Start(c), 1.0 - Pre - Frame, 1.0 - Pre + Frame);          // 첫 말 기준
            Assert.InRange(End(c), 4.5 + Tail - Frame, 4.5 + Tail + Frame);
            Assert.False(c.Forced);
            Assert.Equal(x.Skip((int)c.StartSample).Take(c.Samples.Length), c.Samples);   // 원본 그대로 이어짐(빈틈 없음)
            // 합치기를 끄면 두 조각
            Assert.Equal(2, Signal.Chunk(x, Rate, NoMerge()).Count);
        }

        [Fact]
        public void Merge_ThreeShortUtterances_ChainUntilLongEnough()
        {
            // 0.5초 말 세 개(쉼 0.9초 — 끝 판정 0.8초보다 길어 각각 끝난다): 첫 둘을 합쳐도(쉼 포함 2.7초) 3초 미만이라
            // 계속 들고 있다가 셋째까지 이어 붙인다
            var x = Signal.Make(Rate, 10, -70, (1.0, 1.5, -20), (2.4, 2.9, -20), (3.8, 4.3, -20));
            Assert.Equal(3, Signal.Chunk(x, Rate, NoMerge()).Count);
            var c = Assert.Single(Signal.Chunk(x, Rate));
            Assert.InRange(Start(c), 1.0 - Pre - Frame, 1.0 - Pre + Frame);
            Assert.InRange(End(c), 4.3 + Tail - Frame, 4.3 + Tail + Frame);
        }

        [Fact]
        public void Merge_SilenceLongerThanWait_EmitsShortChunkAlone_WithoutWaitingForNextSpeech()
        {
            // 1초 말 → 4초 조용 → 3.5초 말: 첫 말은 짧아도 2.5초 기다린 뒤 혼자 나온다(다음 말이 오기 전에)
            var x = Signal.Make(Rate, 12, -70, (1.0, 2.0, -20), (6.0, 9.5, -20));
            var c = new SpeechChunker(Rate);
            var chunks = new List<(SpeechChunk Chunk, long At)>();
            c.Add(x, x.Length, ch => chunks.Add((ch, c.SamplesIn)));
            c.Flush(ch => chunks.Add((ch, c.SamplesIn)));

            Assert.Equal(2, chunks.Count);
            var first = chunks[0];
            Assert.InRange(Start(first.Chunk), 1.0 - Pre - Frame, 1.0 - Pre + Frame);
            Assert.InRange(End(first.Chunk), 2.0 + Tail - Frame, 2.0 + Tail + Frame);    // 뒤 쉼은 넣지 않는다
            // 나온 때: 말 끝(+뒤 여유) + 기다림 2.5초 무렵 — 다음 말(6초)보다 먼저
            double emittedAt = (double)first.At / Rate;
            Assert.InRange(emittedAt, 2.0 + Tail + D.MaxMergeWaitMs / 1000.0 - Frame, 2.0 + Tail + D.MaxMergeWaitMs / 1000.0 + 2 * Frame);
            Assert.True(emittedAt < 6.0);
            Assert.InRange(Start(chunks[1].Chunk), 6.0 - Pre - Frame, 6.0 - Pre + Frame);
        }

        [Fact]
        public void Merge_NeverExceedsMaxChunk()
        {
            // 1초 말과 1초 쉼이 30초 동안 반복: 합치되 12초를 넘지 않는다
            var bursts = Enumerable.Range(0, 15).Select(i => (1.0 + 2 * i, 2.0 + 2 * i, -20.0)).ToArray();
            var x = Signal.Make(Rate, 33, -70, bursts);
            var chunks = Signal.Chunk(x, Rate);
            int max = D.MaxChunkMs * Rate / 1000;
            Assert.True(chunks.Count >= 3 && chunks.Count < 15, "조각 수 " + chunks.Count);
            Assert.All(chunks, ch => Assert.True(ch.Samples.Length <= max + Frame * Rate, "조각 " + ch.Samples.Length / (double)Rate + "초"));
            // 모든 말이 어느 조각 안에 들어 있다
            foreach (var b in bursts)
                Assert.Contains(chunks, ch => Start(ch) <= b.Item1 + Frame && End(ch) >= b.Item2 - Frame);
        }

        [Fact]
        public void Merge_FlushEmitsHeldChunk()
        {
            // 짧은 말 뒤 1초 만에 입력이 끝남(기다림 2.5초 전) → Flush가 들고 있던 조각을 내보낸다
            var x = Signal.Make(Rate, 3.0, -70, (1.0, 1.8, -20));
            var c = new SpeechChunker(Rate);
            var chunks = new List<SpeechChunk>();
            c.Add(x, x.Length, chunks.Add);
            Assert.Empty(chunks);                       // 아직 들고 있다
            c.Flush(chunks.Add);
            var ch = Assert.Single(chunks);
            Assert.InRange(Start(ch), 1.0 - Pre - Frame, 1.0 - Pre + Frame);
            Assert.InRange(End(ch), 1.8 + Tail - Frame, 1.8 + Tail + Frame);
        }

        [Fact]
        public void Merge_StillDropsTooShortBlip()
        {
            // 0.2초 소리 하나만 있으면 합치기를 기다리지 않고 버린다(최소 말 0.4초)
            Assert.Empty(Signal.Chunk(Signal.Make(Rate, 6, -70, (1.0, 1.2, -15)), Rate));
        }

        [Theory]
        [InlineData(48000, 48000 * 2, 32000)]
        [InlineData(48000, 4801, 1600)]
        [InlineData(44100, 44100, 16000)]
        [InlineData(16000, 1234, 1234)]
        public void Resample_ToRecognizerRate_Length(int from, int n, int expected)
        {
            var y = WavAudio.Resample(new float[n], from, LiveCaptioner.RecognizerRate);
            Assert.Equal(expected, y.Length);
        }
    }

    /// <summary>요청을 기록하고 정해진 응답을 돌려주는 가짜 처리기.</summary>
    internal sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _respond;
        private int _count;
        /// <summary>보낸 요청과 그때 읽어 둔 multipart 조각(요청은 보낸 뒤 해제되므로 미리 읽는다).</summary>
        public readonly ConcurrentQueue<(HttpRequestMessage Request, Part[] Parts)> Requests = new ConcurrentQueue<(HttpRequestMessage, Part[])>();

        public sealed class Part
        {
            public string Name, FileName, ContentType;
            public byte[] Data;
            public string Text { get { return Encoding.UTF8.GetString(Data); } }
        }

        public FakeHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> respond) { _respond = respond; }
        public FakeHandler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> respond) : this((r, n, c) => respond(r, n)) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var parts = new List<Part>();
            if (request.Content is MultipartFormDataContent form)
                foreach (var p in form)
                    parts.Add(new Part
                    {
                        Name = p.Headers.ContentDisposition?.Name?.Trim('"'),
                        FileName = p.Headers.ContentDisposition?.FileName?.Trim('"'),
                        ContentType = p.Headers.ContentType?.MediaType,
                        Data = await p.ReadAsByteArrayAsync(cancel)
                    });
            Requests.Enqueue((request, parts.ToArray()));
            int n = Interlocked.Increment(ref _count) - 1;
            cancel.ThrowIfCancellationRequested();
            return await _respond(request, n, cancel);
        }

        public static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK)
        {
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    public sealed class OpenAiTranscriberTests
    {
        private const string Url = "http://11.2.0.179:11800/v1/audio/transcriptions";

        [Fact]
        public async Task Request_HasOpenAiFields_AndReturnsText()
        {
            var handler = new FakeHandler((r, n) => Task.FromResult(FakeHandler.Json("{\"text\":\" 안녕하세요 \"}")));
            var client = new OpenAiTranscriber(new HttpClient(handler), Url, "", "ko", "secret");
            var samples = SpectrumAnalyzerTests.Sine(16000, 440, 0.3f, 16000);

            string text = await client.RecognizeAsync(samples, 16000, CancellationToken.None);

            Assert.Equal(" 안녕하세요 ", text);
            Assert.Single(handler.Requests);
            handler.Requests.TryPeek(out var sent);
            Assert.Equal(HttpMethod.Post, sent.Request.Method);
            Assert.Equal(Url, sent.Request.RequestUri.ToString());
            Assert.Equal("Bearer secret", sent.Request.Headers.Authorization.ToString());
            var parts = sent.Parts;
            Assert.Equal(new[] { "file", "model", "language", "response_format", "temperature" }, parts.Select(p => p.Name));
            var file = parts[0];
            Assert.Equal("audio.wav", file.FileName);
            Assert.Equal("audio/wav", file.ContentType);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(file.Data, 0, 4));
            Assert.Equal(16000, BitConverter.ToInt32(file.Data, 24));       // 샘플레이트
            Assert.Equal(1, BitConverter.ToInt16(file.Data, 22));           // 모노
            Assert.Equal(44 + 16000 * 2, file.Data.Length);
            Assert.Equal("whisper-1", parts[1].Text);      // 모델을 비우면 whisper-1
            Assert.Equal("ko", parts[2].Text);
            Assert.Equal("json", parts[3].Text);
            Assert.Equal("0", parts[4].Text);
            Assert.Equal("11.2.0.179:11800", client.Target);
        }

        [Fact]
        public async Task NoKey_NoAuthorizationHeader_NoLanguageField()
        {
            var handler = new FakeHandler((r, n) => Task.FromResult(FakeHandler.Json("{\"text\":\"x\"}")));
            var client = new OpenAiTranscriber(new HttpClient(handler), Url, "large-v3", null, null);
            await client.RecognizeAsync(new float[1600], 16000, CancellationToken.None);
            handler.Requests.TryPeek(out var sent);
            Assert.Null(sent.Request.Headers.Authorization);
            Assert.DoesNotContain(sent.Parts, p => p.Name == "language");
            Assert.Equal("large-v3", sent.Parts.Single(p => p.Name == "model").Text);
        }

        [Theory]
        [InlineData(500, "{\"detail\":\"CUDA out of memory\"}", "500", "CUDA out of memory")]
        [InlineData(404, "{\"detail\":\"Not Found\"}", "404", "Not Found")]
        [InlineData(200, "<html>proxy</html>", "JSON 아님", "proxy")]
        public async Task ErrorResponses_BecomeTranscriptionException(int code, string body, string expect1, string expect2)
        {
            var handler = new FakeHandler((r, n) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body) }));
            var client = new OpenAiTranscriber(new HttpClient(handler), Url, null, "ko", null);
            var ex = await Assert.ThrowsAsync<TranscriptionException>(() => client.RecognizeAsync(new float[160], 16000, CancellationToken.None));
            Assert.Contains(expect1, ex.Message);
            Assert.Contains(expect2, ex.Message);
        }

        [Theory]
        [InlineData("오늘 회의에서는 배포 일정을", "오늘 회의에서는 배포 일정을")]
        [InlineData("  앞 글  ", "앞 글")]
        public async Task Prompt_SentWhenGiven(string prompt, string expected)
        {
            var handler = new FakeHandler((r, n) => Task.FromResult(FakeHandler.Json("{\"text\":\"x\"}")));
            await new OpenAiTranscriber(new HttpClient(handler), Url, null, "ko", null).RecognizeAsync(new float[1600], 16000, CancellationToken.None, prompt);
            handler.Requests.TryPeek(out var sent);
            Assert.Equal(new[] { "file", "model", "language", "response_format", "temperature", "prompt" }, sent.Parts.Select(p => p.Name));
            Assert.Equal(expected, sent.Parts.Last().Text);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task Prompt_NotSentWhenEmpty(string prompt)
        {
            var handler = new FakeHandler((r, n) => Task.FromResult(FakeHandler.Json("{\"text\":\"x\"}")));
            await new OpenAiTranscriber(new HttpClient(handler), Url, null, "ko", null).RecognizeAsync(new float[1600], 16000, CancellationToken.None, prompt);
            handler.Requests.TryPeek(out var sent);
            Assert.DoesNotContain(sent.Parts, p => p.Name == "prompt");
        }

        [Fact]
        public async Task MissingText_IsEmpty()
        {
            var handler = new FakeHandler((r, n) => Task.FromResult(FakeHandler.Json("{\"segments\":[]}")));
            var client = new OpenAiTranscriber(new HttpClient(handler), Url, null, "ko", null);
            Assert.Equal("", await client.RecognizeAsync(new float[160], 16000, CancellationToken.None));
        }

        [Fact]
        public async Task ConnectionFailure_And_Timeout_AreTranscriptionException()
        {
            var refused = new FakeHandler((r, n) => throw new HttpRequestException("Connection refused"));
            var ex = await Assert.ThrowsAsync<TranscriptionException>(() => new OpenAiTranscriber(new HttpClient(refused), Url, null, "ko", null).RecognizeAsync(new float[160], 16000, CancellationToken.None));
            Assert.Contains("연결하지 못했습니다(11.2.0.179:11800)", ex.Message);

            var slow = new FakeHandler(async (r, n, c) => { await Task.Delay(5000, c); return FakeHandler.Json("{\"text\":\"x\"}"); });
            var http = new HttpClient(slow) { Timeout = TimeSpan.FromMilliseconds(100) };
            ex = await Assert.ThrowsAsync<TranscriptionException>(() => new OpenAiTranscriber(http, Url, null, "ko", null).RecognizeAsync(new float[160], 16000, CancellationToken.None));
            Assert.Contains("제한 시간 초과", ex.Message);
        }

        [Fact]
        public async Task Cancel_IsOperationCanceled_NotTranscriptionException()
        {
            var slow = new FakeHandler(async (r, n, c) => { await Task.Delay(5000, c); return FakeHandler.Json("{}"); });
            var client = new OpenAiTranscriber(new HttpClient(slow), Url, null, "ko", null);
            using (var cts = new CancellationTokenSource(100))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RecognizeAsync(new float[160], 16000, cts.Token));
        }
    }

    public sealed class LiveCaptionTextTests
    {
        [Fact]
        public void Format_RecordingLinesOnly_InRecordingOrder()
        {
            var t = new DateTime(2026, 12, 2, 14, 3, 21);
            var lines = new[]
            {
                new LiveCaption { Time = t, RecordingPath = "a.wav", RecordingSeconds = 75.46, Text = "둘째" },
                new LiveCaption { Time = t, Text = "녹음 전" },
                new LiveCaption { Time = t, RecordingPath = "a.wav", RecordingSeconds = 3.2, Text = "첫째" },
                new LiveCaption { Time = t, RecordingPath = "a.wav", RecordingSeconds = 3723.99, Text = "셋째" },
            };
            Assert.Equal("[00:00:03.2] 첫째\r\n[00:01:15.4] 둘째\r\n[01:02:03.9] 셋째\r\n", LiveCaptionText.Format(lines));
            Assert.Equal("● 00:01:15", LiveCaptionText.TimeLabel(lines[0]));
            Assert.Equal("14:03:21", LiveCaptionText.TimeLabel(lines[1]));
            Assert.Equal("", LiveCaptionText.Format(new LiveCaption[0]));
        }
    }

    public sealed class LiveCaptionerTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

        /// <summary>요청 순서대로 "말N"을 돌려주되 지연이 제각각(앞 요청이 더 늦게 끝남)인 서버.</summary>
        private static FakeHandler NumberedServer(Func<int, int> delayMs, Func<int, HttpStatusCode> status = null)
        {
            return new FakeHandler(async (r, n) =>
            {
                await Task.Delay(delayMs(n));
                var code = status?.Invoke(n) ?? HttpStatusCode.OK;
                return FakeHandler.Json(code == HttpStatusCode.OK ? "{\"text\":\"말" + n + "\"}" : "{\"detail\":\"boom\"}", code);
            });
        }

        private static float[] ThreeUtterances(int rate)
        {
            return Signal.Make(rate, 9, -70, (1.0, 2.0, -20), (3.5, 4.5, -20), (6.0, 7.5, -20));
        }

        private static void PushInBlocks(LiveCaptioner live, float[] x, int rate, Func<int, (string, double?)> recording = null)
        {
            int block = rate / 100;     // 10 ms(캡처 콜백 크기)
            var buf = new float[block];
            for (int i = 0; i < x.Length; i += block)
            {
                int n = Math.Min(block, x.Length - i);
                Array.Copy(x, i, buf, 0, n);
                var (path, sec) = recording?.Invoke(i) ?? (null, null);
                live.Push(buf, n, path, sec);       // 같은 배열을 다시 쓴다 — Push가 복사해야 한다
            }
        }

        [Fact]
        public async Task Captions_InSpokenOrder_EvenWhenEarlierRequestIsSlower()
        {
            const int rate = 48000;
            var handler = NumberedServer(n => n == 0 ? 600 : 20);
            var captions = new ConcurrentQueue<LiveCaption>();
            using (var live = new LiveCaptioner(rate, new OpenAiTranscriber(new HttpClient(handler), "http://s/v1/audio/transcriptions", null, "ko", null), SpeechChunkerTests.NoMerge()))
            {
                live.Caption += captions.Enqueue;
                PushInBlocks(live, ThreeUtterances(rate), rate);
                live.Complete();
                Assert.True(live.Completion.Wait(Wait));
                Assert.Equal(0, live.Pending);
            }
            Assert.Equal(new[] { "말0", "말1", "말2" }, captions.Select(c => c.Text));
            Assert.True(captions.Select(c => c.Time).SequenceEqual(captions.Select(c => c.Time).OrderBy(t => t)));
            // 서버에는 16 kHz로 바꿔 보낸다: 첫 말은 1초 + 앞뒤 여유
            handler.Requests.TryPeek(out var first);
            var file = first.Parts[0].Data;
            var o = new SpeechChunkerOptions();
            double expected = 1.0 + Math.Min(o.PreRollMs, 1000) / 1000.0 + o.TailMs / 1000.0;    // 앞 여유는 입력 시작(0초)에서 멈춘다
            Assert.Equal(16000, BitConverter.ToInt32(file, 24));
            Assert.InRange((file.Length - 44) / 2 / 16000.0, expected - 0.03, expected + 0.03);
            Assert.Null(captions.First().RecordingSeconds);
        }

        [Fact]
        public async Task RecordingTime_MapsToChunkStart()
        {
            const int rate = 16000;
            var handler = NumberedServer(n => 5);
            var captions = new ConcurrentQueue<LiveCaption>();
            using (var live = new LiveCaptioner(rate, new OpenAiTranscriber(new HttpClient(handler), "http://s/v1/audio/transcriptions", null, "ko", null), SpeechChunkerTests.NoMerge()))
            {
                live.Caption += captions.Enqueue;
                // 녹음은 입력 2초부터 시작(녹음 기준 0초), 그 앞은 모니터링만
                PushInBlocks(live, ThreeUtterances(rate), rate, i => i >= 2 * rate ? ("rec.wav", (i - 2.0 * rate) / rate) : (null, null));
                live.Complete();
                Assert.True(live.Completion.Wait(Wait));
            }
            var list = captions.ToList();
            Assert.Equal(3, list.Count);
            Assert.Null(list[0].RecordingPath);                         // 녹음 전에 시작한 말
            Assert.Equal("rec.wav", list[1].RecordingPath);
            double pre = new SpeechChunkerOptions().PreRollMs / 1000.0, tail = new SpeechChunkerOptions().TailMs / 1000.0;
            Assert.InRange(list[1].RecordingSeconds.Value, 3.5 - pre - 2 - 0.02, 3.5 - pre - 2 + 0.02);   // 말 시작 − 앞 여유 − 녹음 시작
            Assert.InRange(list[2].RecordingSeconds.Value, 6.0 - pre - 2 - 0.02, 6.0 - pre - 2 + 0.02);
            Assert.InRange(list[2].DurationSeconds, 1.5 + pre + tail - 0.03, 1.5 + pre + tail + 0.03);
        }

        [Fact]
        public async Task OneFailure_Reported_ThenContinues()
        {
            var handler = NumberedServer(n => 5, n => n == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
            var captions = new ConcurrentQueue<LiveCaption>();
            var problems = new ConcurrentQueue<(string, bool)>();
            using (var live = new LiveCaptioner(16000, new OpenAiTranscriber(new HttpClient(handler), "http://s/v1/audio/transcriptions", null, "ko", null), SpeechChunkerTests.NoMerge()))
            {
                live.Caption += captions.Enqueue;
                live.Problem += (m, f) => problems.Enqueue((m, f));
                PushInBlocks(live, ThreeUtterances(16000), 16000);
                live.Complete();
                Assert.True(live.Completion.Wait(Wait));
                Assert.False(live.Stopped);
            }
            Assert.Equal(new[] { "말0", "말2" }, captions.Select(c => c.Text));
            var p = Assert.Single(problems);
            Assert.False(p.Item2);
            Assert.Contains("500", p.Item1);
        }

        [Fact]
        public async Task ConsecutiveFailures_StopAndReportFatal()
        {
            var handler = NumberedServer(n => 5, n => HttpStatusCode.BadGateway);
            var problems = new ConcurrentQueue<(string Message, bool Fatal)>();
            using (var live = new LiveCaptioner(16000, new OpenAiTranscriber(new HttpClient(handler), "http://s/v1/audio/transcriptions", null, "ko", null), SpeechChunkerTests.NoMerge(), maxConsecutiveFailures: 2))
            {
                live.Problem += (m, f) => problems.Enqueue((m, f));
                PushInBlocks(live, ThreeUtterances(16000), 16000);
                live.Complete();
                Assert.True(live.Completion.Wait(Wait));
                Assert.True(live.Stopped);
                live.Push(new float[1600], 1600);        // 멈춘 뒤에 넣어도 아무 일 없음
            }
            Assert.Equal(2, handler.Requests.Count);     // 세 번째 말은 보내지 않는다
            Assert.True(problems.Last().Fatal);
            Assert.Contains("멈췄습니다", problems.Last().Message);
        }

        [Fact]
        public async Task SlowServer_DropsOldestPending()
        {
            var gate = new SemaphoreSlim(0);
            var handler = new FakeHandler(async (r, n) => { await gate.WaitAsync(); return FakeHandler.Json("{\"text\":\"말" + n + "\"}"); });
            var captions = new ConcurrentQueue<LiveCaption>();
            using (var live = new LiveCaptioner(16000, new OpenAiTranscriber(new HttpClient(handler), "http://s/v1/audio/transcriptions", null, "ko", null), SpeechChunkerTests.NoMerge(), maxPendingChunks: 1))
            {
                live.Caption += captions.Enqueue;
                // 말 5개: 첫째가 서버에서 멈춰 있는 동안 나머지가 쌓인다 → 대기 1개만 남고 나머지는 버림.
                // 첫째가 서버에 닿은 뒤에 나머지를 넣는다(코어가 하나뿐이면 첫째가 나가기 전에 둘째가 와서 첫째까지 버려질 수 있다)
                var x = Signal.Make(16000, 16, -70, (1, 2, -20), (4, 5, -20), (7, 8, -20), (10, 11, -20), (13, 14, -20));
                int split = 16000 * 3;
                PushInBlocks(live, x.Take(split).ToArray(), 16000);
                for (int i = 0; i < 500 && handler.Requests.Count == 0; i++)
                    await Task.Delay(10);
                Assert.Single(handler.Requests);
                PushInBlocks(live, x.Skip(split).ToArray(), 16000);
                live.Complete();
                for (int i = 0; i < 200 && live.Dropped < 3; i++)
                    await Task.Delay(20);
                gate.Release(10);
                Assert.True(live.Completion.Wait(Wait));
                Assert.Equal(3, live.Dropped);
            }
            Assert.Equal(2, captions.Count);        // 서버에 간 첫째 + 마지막에 대기하던 하나
        }

        [Fact]
        public void Dispose_CancelsInFlightRequest_WithoutThrowing()
        {
            var started = new ManualResetEventSlim();
            // 실제 HttpClientHandler처럼 취소 토큰을 따르는 느린 서버
            var handler = new FakeHandler(async (r, n, cancel) => { started.Set(); await Task.Delay(TimeSpan.FromSeconds(30), cancel); return FakeHandler.Json("{}"); });
            var live = new LiveCaptioner(16000, new OpenAiTranscriber(new HttpClient(handler), "http://s/v1/audio/transcriptions", null, "ko", null), SpeechChunkerTests.NoMerge());
            var problems = new ConcurrentQueue<string>();
            live.Problem += (m, f) => problems.Enqueue(m);
            PushInBlocks(live, ThreeUtterances(16000), 16000);
            Assert.True(started.Wait(Wait));
            live.Dispose();
            Assert.True(live.Completion.Wait(TimeSpan.FromSeconds(5)), "취소 후 바로 끝나야 한다");
            Assert.False(live.Completion.IsFaulted);
            Assert.Empty(problems);              // 사용자가 끈 것은 오류가 아니다
        }

        /// <summary>받은 prompt를 기록하고 정해진 답을 돌려주는 가짜 인식기.</summary>
        private sealed class RecordingRecognizer : ISpeechRecognizer
        {
            private readonly Func<int, string> _answer;
            private int _n;
            public readonly List<string> Prompts = new List<string>();
            public RecordingRecognizer(Func<int, string> answer) { _answer = answer; }
            public string Target { get { return "fake"; } }

            public Task<string> RecognizeAsync(float[] samples, int sampleRate, CancellationToken cancel, string prompt = null)
            {
                int n = _n++;
                lock (Prompts) Prompts.Add(prompt);
                string a = _answer(n);
                if (a == "!")
                    throw new TranscriptionException("실패 " + n);
                return Task.FromResult(a);
            }
        }

        private static List<string> RunPrompts(Func<int, string> answer, int utterances, int contextCaptions)
        {
            var bursts = Enumerable.Range(0, utterances).Select(i => (1.0 + 3 * i, 2.0 + 3 * i, -20.0)).ToArray();
            var x = Signal.Make(16000, 3 * utterances + 2, -70, bursts);
            var recognizer = new RecordingRecognizer(answer);
            using (var live = new LiveCaptioner(16000, recognizer, SpeechChunkerTests.NoMerge(), contextCaptions: contextCaptions))
            {
                PushInBlocks(live, x, 16000);
                live.Complete();
                Assert.True(live.Completion.Wait(Wait));
            }
            Assert.Equal(utterances, recognizer.Prompts.Count);
            return recognizer.Prompts;
        }

        [Fact]
        public void Prompt_OffByDefault()
        {
            // 기본(0개): 앞 글을 넘기지 않는다
            var recognizer = new RecordingRecognizer(n => "말" + n);
            var x = Signal.Make(16000, 8, -70, (1, 2, -20), (4, 5, -20));
            using (var live = new LiveCaptioner(16000, recognizer, SpeechChunkerTests.NoMerge()))
            {
                PushInBlocks(live, x, 16000);
                live.Complete();
                Assert.True(live.Completion.Wait(Wait));
            }
            Assert.Equal(new string[] { null, null }, recognizer.Prompts);
            Assert.Equal(new string[] { null, null, null }, RunPrompts(n => "말" + n, 3, 0));
        }

        [Theory]
        [InlineData(1, new[] { null, "말0", "말1", "말2" })]
        [InlineData(2, new[] { null, "말0", "말0 말1", "말1 말2" })]
        [InlineData(5, new[] { null, "말0", "말0 말1", "말0 말1 말2" })]
        public void Prompt_PassesLastNCaptions(int count, string[] expected)
        {
            Assert.Equal(expected, RunPrompts(n => "말" + n, 4, count));
        }

        [Fact]
        public void Prompt_CountClampedTo0To5()
        {
            var prompts = RunPrompts(n => "말" + n, 7, 99);
            Assert.Equal("말1 말2 말3 말4 말5", prompts[6]);          // 최대 5개
            Assert.All(RunPrompts(n => "말" + n, 3, -3), p => Assert.Null(p));
        }

        [Fact]
        public void Prompt_SkipsFailedAndEmptyResults()
        {
            // 0: 글, 1: 실패, 2: 빈 글, 3: 글 → 문맥에는 글이 나온 것만 이어진다
            var prompts = RunPrompts(n => n == 1 ? "!" : n == 2 ? "  " : "말" + n, 5, 2);
            Assert.Equal(new[] { null, "말0", "말0", "말0", "말0 말3" }, prompts);
        }

        [Fact]
        public void Prompt_CappedAtMaxChars()
        {
            // 한 번에 89자씩, 5개: 합치면 300자를 넘으므로 끝부분만, 낱말 중간에서 시작하지 않게
            string Word(int n) => string.Join(" ", Enumerable.Repeat("문장" + n + "번", 15));
            var prompts = RunPrompts(Word, 5, 5);
            Assert.All(prompts.Skip(1), p => Assert.True(p.Length <= LiveCaptioner.MaxPromptChars, "길이 " + p.Length));
            Assert.Equal(Word(2) + " " + Word(3), RunPrompts(Word, 5, 2)[4]);      // 2개면 자르지 않는다(179자)
            Assert.EndsWith(Word(3), prompts[4]);
            Assert.StartsWith("문장", prompts[4]);
            Assert.Equal("다 라", LiveCaptioner.Tail("가나 다 라", 4));
            Assert.Equal("abc", LiveCaptioner.Tail("abc", 4));
        }

        [Fact]
        public void SubscriberException_DoesNotStopCaptioner()
        {
            var handler = NumberedServer(n => 5);
            int seen = 0;
            using (var live = new LiveCaptioner(16000, new OpenAiTranscriber(new HttpClient(handler), "http://s/v1/audio/transcriptions", null, "ko", null), SpeechChunkerTests.NoMerge()))
            {
                live.Caption += c => { Interlocked.Increment(ref seen); throw new InvalidOperationException("화면 오류"); };
                PushInBlocks(live, ThreeUtterances(16000), 16000);
                live.Complete();
                Assert.True(live.Completion.Wait(Wait));
                Assert.False(live.Completion.IsFaulted);
            }
            Assert.Equal(3, seen);
        }
    }
}
