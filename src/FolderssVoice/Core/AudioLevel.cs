using System;
using System.Collections.Generic;

namespace FolderssVoice.Core
{
    /// <summary>녹음 파일의 크기(말소리·바닥 소음·최고).</summary>
    public sealed class FileLevel
    {
        /// <summary>말소리 크기: 0.1초 RMS의 상위 10%(dBFS).</summary>
        public double SpeechDb { get; set; }
        /// <summary>바닥 소음: 0.1초 RMS의 하위 5%(dBFS).</summary>
        public double NoiseDb { get; set; }
        /// <summary>최고 샘플(dBFS).</summary>
        public double PeakDb { get; set; }
        /// <summary>상위 0.1% 샘플 크기(dBFS) — 한두 번 튄 소리(딸깍)를 뺀 실질 최고.</summary>
        public double NearPeakDb { get; set; }
    }

    /// <summary>
    /// 마이크·녹음 크기 맞추기. 말소리 목표는 -20 dBFS 근처(편한 범위 -35 ~ -10, <see cref="MicHealth"/>와 같은 기준).
    /// 마이크 쪽은 Windows 입력 볼륨(장치 앞단)을 먼저 쓰고 모자라면 녹음 게인(디지털)으로 — 앞단에서 키우는 편이 양자화 잡음이 적다.
    /// </summary>
    public static class AudioLevel
    {
        public const double FileTargetDb = -20, MicTargetDb = -22;
        /// <summary>볼륨 맞추기에서 넘지 않을 실질 최고(dBFS). 그 위로 튀는 드문 소리는 <see cref="SoftLimit"/>가 누른다.</summary>
        public const double CeilingDb = -1;
        public const double MaxFileGainDb = 30, MinFileGainDb = -20;
        public const double GainMaxDb = 24;

        public static FileLevel Measure(float[] samples, int sampleRate)
        {
            int block = Math.Max(1, sampleRate / 10);
            var rms = new List<double>();
            for (int i = 0; i + block <= samples.Length; i += block)
            {
                double sum = 0;
                for (int k = 0; k < block; k++)
                    sum += (double)samples[i + k] * samples[i + k];
                rms.Add(AudioMath.ToDb(Math.Sqrt(sum / block)));
            }
            var abs = new float[samples.Length];
            float peak = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                abs[i] = Math.Abs(samples[i]);
                if (abs[i] > peak) peak = abs[i];
            }
            Array.Sort(abs);
            rms.Sort();
            return new FileLevel
            {
                SpeechDb = rms.Count == 0 ? -120 : rms[Math.Min(rms.Count - 1, (int)(rms.Count * 0.9))],
                NoiseDb = rms.Count == 0 ? -120 : rms[(int)(rms.Count * 0.05)],
                PeakDb = AudioMath.ToDb(peak),
                NearPeakDb = abs.Length == 0 ? -120 : AudioMath.ToDb(abs[Math.Min(abs.Length - 1, (int)(abs.Length * 0.999))]),
            };
        }

        /// <summary>파일 볼륨 맞추기 게인(dB): 말소리를 목표로, 단 실질 최고가 <see cref="CeilingDb"/>를 넘지 않게.</summary>
        public static double FileGainDb(FileLevel level)
        {
            double gain = Math.Min(FileTargetDb - level.SpeechDb, CeilingDb - level.NearPeakDb);
            return Math.Max(MinFileGainDb, Math.Min(MaxFileGainDb, gain));
        }

        /// <summary>게인을 곱하고, 0.7(약 -3 dBFS)을 넘는 부분은 부드럽게 눌러 1을 넘지 않게 한다(딸깍 같은 드문 큰 소리).</summary>
        public static void ApplyWithLimit(float[] samples, double gainDb)
        {
            float g = AudioMath.DbToGain(gainDb);
            for (int i = 0; i < samples.Length; i++)
                samples[i] = SoftLimit(samples[i] * g);
        }

        public static float SoftLimit(float x)
        {
            const float t = 0.7f;
            float a = Math.Abs(x);
            if (a <= t)
                return x;
            float y = t + (1 - t) * (float)Math.Tanh((a - t) / (1 - t));
            return x < 0 ? -y : y;
        }

        /// <summary>
        /// 자동 맞춤: 지금 말소리(<paramref name="speechDb"/>, 게인 적용 후)를 <see cref="MicTargetDb"/>로.
        /// 키울 때는 Windows 볼륨을 최대까지 먼저, 남은 만큼 게인. 줄일 때는 게인을 먼저 0까지, 남은 만큼 Windows 볼륨.
        /// Windows 볼륨을 못 바꾸면(<paramref name="windowsDb"/> null) 게인만.
        /// </summary>
        public static (double? WindowsDb, double GainDb) PlanMic(double speechDb, double? windowsDb, double windowsMinDb, double windowsMaxDb, double gainDb)
        {
            double need = MicTargetDb - speechDb;
            double? win = windowsDb;
            double gain = gainDb;
            if (need > 0)
            {
                if (win.HasValue)
                {
                    double up = Math.Min(need, Math.Max(0, windowsMaxDb - win.Value));
                    win += up;
                    need -= up;
                }
                gain = Math.Min(GainMaxDb, gain + need);
            }
            else if (need < 0)
            {
                double down = Math.Max(need, -gain);
                gain += down;
                need -= down;
                if (win.HasValue && need < 0)
                    win = Math.Max(windowsMinDb, win.Value + need);
            }
            return (win, Math.Round(Math.Max(0, gain)));
        }
    }
}
