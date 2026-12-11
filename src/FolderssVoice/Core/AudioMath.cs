using System;

namespace FolderssVoice.Core
{
    /// <summary>캡처 버퍼의 샘플 형식. WASAPI 공유 모드는 보통 Float32지만 장치에 따라 PCM이 올 수 있다.</summary>
    public enum SampleKind { Float32, Pcm16, Pcm24, Pcm32 }

    /// <summary>샘플 변환·게인·레벨 계산. WPF·NAudio를 쓰지 않는다(단위 시험이 Linux에서 돈다).</summary>
    public static class AudioMath
    {
        /// <summary>인터리브된 다채널 바이트를 모노 float(-1..1)로 바꾼다(채널 평균). 만든 샘플 수를 돌려준다.</summary>
        public static int ToMonoFloat(byte[] source, int byteCount, SampleKind kind, int channels, float[] destination)
        {
            if (channels < 1)
                throw new ArgumentOutOfRangeException(nameof(channels));
            int bytesPerSample = BytesPerSample(kind);
            int frameBytes = bytesPerSample * channels;
            int frames = Math.Min(byteCount / frameBytes, destination.Length);
            for (int f = 0; f < frames; f++)
            {
                int offset = f * frameBytes;
                float sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += ReadSample(source, offset + c * bytesPerSample, kind);
                destination[f] = sum / channels;
            }
            return frames;
        }

        public static int BytesPerSample(SampleKind kind)
        {
            switch (kind)
            {
                case SampleKind.Pcm16: return 2;
                case SampleKind.Pcm24: return 3;
                default: return 4;
            }
        }

        private static float ReadSample(byte[] b, int i, SampleKind kind)
        {
            switch (kind)
            {
                case SampleKind.Float32: return BitConverter.ToSingle(b, i);
                case SampleKind.Pcm16: return (short)(b[i] | (b[i + 1] << 8)) / 32768f;
                case SampleKind.Pcm24: return ((b[i] << 8) | (b[i + 1] << 16) | (b[i + 2] << 24)) / 2147483648f;
                default: return BitConverter.ToInt32(b, i) / 2147483648f;
            }
        }

        /// <summary>
        /// 게인을 곱하고 -1..1로 자른다. 자른 뒤의 최대 절댓값과 클리핑 여부를 돌려준다.
        /// 클리핑 = 게인을 곱한 값이 1 이상(16-bit로 저장하면 찌그러지는 소리).
        /// </summary>
        public static float ApplyGain(float[] samples, int count, float gain, out bool clipped)
        {
            float peak = 0;
            clipped = false;
            for (int i = 0; i < count; i++)
            {
                float v = samples[i] * gain;
                if (v >= 1f) { v = 1f; clipped = true; }
                else if (v <= -1f) { v = -1f; clipped = true; }
                samples[i] = v;
                float a = v < 0 ? -v : v;
                if (a > peak)
                    peak = a;
            }
            return peak;
        }

        public static float DbToGain(double db)
        {
            return (float)Math.Pow(10, db / 20);
        }

        /// <summary>선형 크기(1 = 0 dBFS)를 dB로. 0이면 <see cref="SilenceDb"/>.</summary>
        public static double ToDb(double linear)
        {
            return linear <= 1e-9 ? SilenceDb : 20 * Math.Log10(linear);
        }

        public const double SilenceDb = -180;
    }
}
