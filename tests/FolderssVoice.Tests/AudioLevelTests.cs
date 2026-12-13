using System;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    public class AudioLevelTests
    {
        /// <summary>말소리처럼 켜졌다 꺼지는 400 Hz(크기 <paramref name="amp"/>) + 바닥 소음.</summary>
        private static float[] Speechy(float amp, int rate = 16000, double seconds = 10)
        {
            var rnd = new Random(1);
            var a = new float[(int)(rate * seconds)];
            for (int i = 0; i < a.Length; i++)
            {
                double t = (double)i / rate;
                double env = Math.Max(0, Math.Sin(Math.PI * t / 1.5));      // 1.5초마다 말 한 덩어리
                a[i] = (float)(amp * env * Math.Sin(2 * Math.PI * 400 * t) + 0.001 * (rnd.NextDouble() * 2 - 1));
            }
            return a;
        }

        [Fact]
        public void Measure_QuietRecording_ThenFileGain_BringsSpeechToTarget()
        {
            var a = Speechy(0.015f);
            var before = AudioLevel.Measure(a, 16000);
            Assert.InRange(before.SpeechDb, -42, -36);
            double gain = AudioLevel.FileGainDb(before);
            Assert.InRange(gain, 15, 22);
            AudioLevel.ApplyWithLimit(a, gain);
            var after = AudioLevel.Measure(a, 16000);
            Assert.InRange(after.SpeechDb, -21.5, -18.5);
            Assert.True(after.PeakDb <= 0);
        }

        [Fact]
        public void FileGain_LimitedByNearPeak_AndRareClickIsSoftLimited()
        {
            var a = Speechy(0.3f);                    // 이미 큼: 상위 0.1%가 천장 근처라 거의 안 키움
            a[1000] = 0.99f;                          // 딸깍 하나 — 실질 최고에는 안 들어감
            var level = AudioLevel.Measure(a, 16000);
            double gain = AudioLevel.FileGainDb(level);
            Assert.True(gain < 10, "gain " + gain);
            AudioLevel.ApplyWithLimit(a, 12);
            foreach (var v in a)
                Assert.InRange(v, -1f, 1f);
            Assert.Equal(0.5f, AudioLevel.SoftLimit(0.5f));
        }

        [Fact]
        public void PlanMic_RaisesWindowsFirst_ThenGain_AndLowersGainFirst()
        {
            // 말소리 -39: 17 dB 모자람. Windows 20 dB(최대 30) → 30까지 10, 남은 7은 게인
            var p = AudioLevel.PlanMic(-39, 20, 0, 30, 0);
            Assert.Equal(30, p.WindowsDb);
            Assert.Equal(7, p.GainDb);
            // Windows가 이미 최대(지금 H710 상태) → 게인만 17
            p = AudioLevel.PlanMic(-39, 30, 0, 30, 0);
            Assert.Equal(30, p.WindowsDb);
            Assert.Equal(17, p.GainDb);
            // 너무 큼(-8): 14 dB 줄임. 게인 10 → 0, 남은 4는 Windows
            p = AudioLevel.PlanMic(-8, 30, 0, 30, 10);
            Assert.Equal(0, p.GainDb);
            Assert.Equal(26, p.WindowsDb);
            // Windows 볼륨을 못 바꾸면 게인만(최대 24)
            p = AudioLevel.PlanMic(-60, null, 0, 30, 0);
            Assert.Null(p.WindowsDb);
            Assert.Equal(24, p.GainDb);
        }
    }
}
