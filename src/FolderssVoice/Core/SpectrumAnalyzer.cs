using System;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 모노 샘플을 받아 FFT 프레임(Hann 창, 50% 겹침)마다 크기 스펙트럼(dBFS)을 낸다.
    /// 진폭 1인 사인파가 그 주파수 빈에서 약 0 dB가 되도록 정규화한다.
    /// 한 스레드(캡처 스레드)에서만 부른다.
    /// </summary>
    public sealed class SpectrumAnalyzer
    {
        private readonly double[] _window;
        private readonly double[] _re;
        private readonly double[] _im;
        private readonly float[] _buffer;
        private readonly double _scale;
        private int _filled;

        public SpectrumAnalyzer(int sampleRate, int fftSize = 2048)
        {
            if (fftSize < 16 || (fftSize & (fftSize - 1)) != 0)
                throw new ArgumentException("fftSize는 16 이상의 2의 거듭제곱이어야 합니다.", nameof(fftSize));
            SampleRate = sampleRate;
            FftSize = fftSize;
            _window = new double[fftSize];
            double sum = 0;
            for (int i = 0; i < fftSize; i++)
            {
                _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (fftSize - 1));
                sum += _window[i];
            }
            _scale = 2.0 / sum;
            _re = new double[fftSize];
            _im = new double[fftSize];
            _buffer = new float[fftSize];
        }

        public int SampleRate { get; }
        public int FftSize { get; }
        public int BinCount { get { return FftSize / 2; } }
        public double BinHz { get { return (double)SampleRate / FftSize; } }

        /// <summary>샘플을 넣는다. 프레임이 찰 때마다 <paramref name="onFrame"/>에 새 배열(길이 <see cref="BinCount"/>, dBFS)을 넘긴다.</summary>
        public void Add(float[] samples, int count, Action<float[]> onFrame)
        {
            int hop = FftSize / 2;
            for (int i = 0; i < count; i++)
            {
                _buffer[_filled++] = samples[i];
                if (_filled < FftSize)
                    continue;
                onFrame(Compute());
                Array.Copy(_buffer, hop, _buffer, 0, FftSize - hop);
                _filled = FftSize - hop;
            }
        }

        private float[] Compute()
        {
            for (int i = 0; i < FftSize; i++)
            {
                _re[i] = _buffer[i] * _window[i];
                _im[i] = 0;
            }
            Fft(_re, _im);
            var result = new float[BinCount];
            for (int k = 0; k < BinCount; k++)
            {
                double mag = Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) * _scale;
                result[k] = (float)AudioMath.ToDb(mag);
            }
            return result;
        }

        /// <summary>제자리 반복 radix-2 FFT.</summary>
        internal static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = a + len / 2;
                        double xr = re[b] * cr - im[b] * ci;
                        double xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }
    }
}
