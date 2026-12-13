using System;
using System.Linq;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    /// <summary>
    /// 마이크 상태 판정. 말소리 흉내: 0.5초 소리(부드럽게 켜고 끔) / 0.5초 조용함을 되풀이. 소리는 1/f 크기의 사인 여러 개(말처럼 고음이 약함).
    /// 실제 녹음으로 잰 경계값 근거는 MicHealth 주석(정상 -16 ~ -24dB, 먹먹한 헤드셋 -39 ~ -45dB).
    /// </summary>
    public class MicHealthTests
    {
        private const int Rate = 48000;

        private static float[] SpeechLike(double seconds, double gain, bool withHigh, double noise = 1e-4)
        {
            // 먹먹한 소리: 2kHz 위가 없음(실제 문제 헤드셋은 4kHz 위가 30~60dB 약했다)
            var freqs = new[] { 150.0, 300, 450, 700, 1200, 2000 }.Concat(withHigh ? new[] { 3000.0, 4500, 6000, 7500 } : new double[0]).ToArray();
            var rnd = new Random(1);
            var x = new float[(int)(seconds * Rate)];
            for (int i = 0; i < x.Length; i++)
            {
                double t = (double)i / Rate, v = 0;
                double env = Math.Max(0, Math.Sin(2 * Math.PI * t));      // 부드럽게 켜고 끔(갑자기 끊으면 그 자리에 고음이 생긴다)
                env *= env;
                if (env > 0)
                    foreach (var f in freqs)
                        v += 150.0 / f * Math.Sin(2 * Math.PI * f * t + f);
                x[i] = (float)(v * env * gain + (rnd.NextDouble() * 2 - 1) * noise);
            }
            return x;
        }

        private static MicHealth Feed(float[] x)
        {
            var an = new SpectrumAnalyzer(Rate);
            var h = new MicHealth();
            h.Reset(Rate, an.FftSize);
            for (int i = 0; i + 4800 <= x.Length; i += 4800)
                an.Add(x.Skip(i).Take(4800).ToArray(), 4800, f => h.Add(f));
            return h;
        }

        private static HealthItem Item(MicHealth h, string name) { return h.Evaluate().First(i => i.Name.StartsWith(name)); }

        [Fact]
        public void ClearFullBandSpeech_IsGood()
        {
            var h = Feed(SpeechLike(6, 0.25, withHigh: true));
            var items = h.Evaluate();
            Assert.All(items, i => Assert.Equal(HealthGrade.Good, i.Grade));
            Assert.Equal(HealthGrade.Good, MicHealth.Overall(items).Grade);
            Assert.Contains(MicHealth.Overall(items).Text, new[] { "아주좋음", "좋음" });     // 좋을 때는 원인 없이 낱말만
        }

        [Fact]
        public void MuffledSpeech_HighBandBad_WithAdvice()
        {
            var h = Feed(SpeechLike(6, 0.25, withHigh: false));
            var tilt = Item(h, "고음");
            Assert.Equal(HealthGrade.Bad, tilt.Grade);
            Assert.Contains("오디오 향상", tilt.Advice);
            var overall = MicHealth.Overall(h.Evaluate());
            Assert.Equal(HealthGrade.Bad, overall.Grade);
            Assert.Matches(@"^(나쁨|아주나쁨) \(.*고음.*\)$", overall.Text);                // 예: "나쁨 (고음)"
        }

        [Fact]
        public void QuietSpeech_LevelBad()
        {
            var h = Feed(SpeechLike(6, 0.0005, withHigh: true, noise: 1e-6));
            Assert.Equal(HealthGrade.Bad, Item(h, "말소리").Grade);
        }

        [Fact]
        public void NoSpeech_Unknown_NotBad()
        {
            var rnd = new Random(2);
            var x = Enumerable.Range(0, Rate * 4).Select(_ => (float)((rnd.NextDouble() * 2 - 1) * 1e-4)).ToArray();
            var h = Feed(x);
            Assert.Equal(HealthGrade.Unknown, Item(h, "말소리").Grade);
            Assert.Contains("말해 보세요", Item(h, "말소리").Text);
            Assert.NotEqual(HealthGrade.Bad, MicHealth.Overall(h.Evaluate()).Grade);
        }

        private static HealthItem[] Items(double speech, HealthGrade sg, double tilt, HealthGrade tg, double noise, HealthGrade ng, double snr, HealthGrade rg)
        {
            return new[]
            {
                new HealthItem { Name = "말소리", Value = speech, Grade = sg }, new HealthItem { Name = "고음", Value = tilt, Grade = tg },
                new HealthItem { Name = "잡음", Value = noise, Grade = ng }, new HealthItem { Name = "말/잡음", Value = snr, Grade = rg }
            };
        }

        [Fact]
        public void Overall_FiveLevels_WithCause()
        {
            var g = HealthGrade.Good;
            Assert.Equal("아주좋음", MicHealth.Overall(Items(-20, g, -22, g, -70, g, 50, g)).Text);
            Assert.Equal("좋음", MicHealth.Overall(Items(-38, g, -35, g, -55, g, 22, g)).Text);
            Assert.Equal("보통 (잡음)", MicHealth.Overall(Items(-20, g, -22, g, -45, HealthGrade.Warn, 25, g)).Text);
            Assert.Equal("나쁨 (고음)", MicHealth.Overall(Items(-20, g, -44, HealthGrade.Bad, -55, g, 35, g)).Text);
            Assert.Equal("아주나쁨 (고음)", MicHealth.Overall(Items(-20, g, -50, HealthGrade.Bad, -55, g, 35, g)).Text);       // 나쁨 구간 깊숙이
            Assert.Equal("아주나쁨 (고음, 잡음)", MicHealth.Overall(Items(-20, g, -44, HealthGrade.Bad, -38, HealthGrade.Bad, 18, HealthGrade.Warn)).Text);
        }

        [Fact]
        public void Clipped_LevelBad()
        {
            var h = Feed(SpeechLike(6, 0.25, withHigh: true));
            Assert.Equal(HealthGrade.Bad, h.Evaluate(clipped: true).First().Grade);
        }

        [Fact]
        public void TooFewFrames_Measuring()
        {
            var h = Feed(SpeechLike(0.1, 0.25, withHigh: true));
            Assert.All(h.Evaluate(), i => Assert.Equal(HealthGrade.Unknown, i.Grade));
        }
    }
}
