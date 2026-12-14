using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using FolderssVoice.Core;

namespace FolderssVoice
{
    /// <summary>
    /// 녹음기 시각화 그리기: 한 비트맵(늘려서 그림)에 왼쪽 위 스펙트로그램(0 ~ SGW), 오른쪽 위 지금 스펙트럼(SPX ~ BW),
    /// 아래(WY ~ BH) 왼쪽은 소리 크기 줄(dB, 스펙트로그램과 같은 시간축 — FFT 프레임마다 한 칸), 오른쪽은 지금 파형(최근 0.5초, dB로 눌러 그림).
    /// 예전 파형은 크기를 그대로(선형) 그려 말소리(-30dB ≈ 0.03)가 1px 남짓이라 거의 안 보였다.
    /// 위 둘은 로그 주파수 행(SH)을 같이 쓴다. 예전에는 <c>RecorderView</c> 안에 있었다(agy 코드 구조 리뷰 — 책임 분리).
    /// <see cref="PushSamples"/>만 캡처 스레드에서 부르고, 나머지는 UI 스레드.
    /// </summary>
    internal sealed class VizRenderer
    {
        public const int BW = 560, BH = 270, SGW = 420, SPX = 426, SH = 176, WY = 184;     // 아래 소리 크기 줄 86px(예전 파형 56px)
        private const double FMin = 50;
        private const double DbFloor = -100, DbRange = 80;     // 색 범위: -100 ~ -20 dBFS
        private const int WaveRing = 24000;
        private static readonly int Bg = unchecked((int)0xFF0E1013);
        private static readonly int HighBandBg = unchecked((int)0xFF191A2A);
        private static readonly int[] Palette = BuildPalette();
        private static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Consolas, Courier New");

        private readonly int[] _pixels = new int[BW * BH];
        private readonly float[] _specSmooth = new float[SH];
        private readonly object _waveLock = new object();
        private readonly float[] _wave = new float[WaveRing];
        private int _wavePos;
        // 소리 크기 줄: 캡처 스레드가 모은 최대·제곱합(_waveLock) → FFT 프레임마다 TakeLevel로 한 칸
        private float _accPeak; private double _accSq; private int _accN;
        private float _lastPeakDb = LevelFloorDb, _lastRmsDb = LevelFloorDb;
        private readonly float[] _peakHist = new float[SGW], _rmsHist = new float[SGW];
        private readonly bool[] _voiceHist = new bool[SGW];      // 칸이 들어올 때 한 번 정한 말소리 여부(다시 칠하지 않음)
        private readonly VoiceGate _voiceGate = new VoiceGate();
        private const float LevelFloorDb = -60;     // 소리 크기 줄 아래 끝(이보다 작으면 0)
        private double _fMax = 8000;
        private int[] _rowLo, _rowHi;
        private float[] _lastFrame;
        private Canvas _axis;

        public VizRenderer()
        {
            Bitmap = new WriteableBitmap(BW, BH, 96, 96, PixelFormats.Bgra32, null);
            Clear();
        }

        public WriteableBitmap Bitmap { get; }

        /// <summary>캡처 스레드: 파형 링 버퍼에 샘플을 넣는다.</summary>
        public void PushSamples(float[] samples, int count)
        {
            lock (_waveLock)
            {
                for (int i = 0; i < count; i++)
                {
                    float a = Math.Abs(samples[i]);
                    if (a > _accPeak) _accPeak = a;
                    _accSq += (double)samples[i] * samples[i];
                    _accN++;
                    _wave[_wavePos] = samples[i];
                    if (++_wavePos == WaveRing)
                        _wavePos = 0;
                }
            }
        }

        /// <summary>
        /// 캡처 스레드(분석기 프레임 콜백): 지난 프레임 뒤로 들어온 소리의 최대·RMS(dBFS). 한 블록에서 프레임이 여럿 나오면
        /// 첫 프레임이 블록 전체 값을 받고 나머지는 같은 값을 이어 받는다(블록은 약 10ms라 눈에 띄지 않음).
        /// </summary>
        public (float PeakDb, float RmsDb) TakeLevel()
        {
            lock (_waveLock)
            {
                if (_accN > 0)
                {
                    _lastPeakDb = ToDb(_accPeak);
                    _lastRmsDb = ToDb((float)Math.Sqrt(_accSq / _accN));
                    _accPeak = 0; _accSq = 0; _accN = 0;
                }
                return (_lastPeakDb, _lastRmsDb);
            }
        }

        /// <summary>배경 소리 크기: 10초 RMS 중 하위 10%(소리가 들어온 칸만). 들어온 칸이 적으면 아래 끝.</summary>
        private float NoiseFloorDb()
        {
            var vals = new List<float>(SGW);
            foreach (float v in _rmsHist)
                if (v > LevelFloorDb)
                    vals.Add(v);
            if (vals.Count < 20)
                return LevelFloorDb;
            vals.Sort();
            return vals[vals.Count / 10];
        }

        private static float ToDb(float amplitude)
        {
            return amplitude <= 1e-6f ? -120 : (float)(20 * Math.Log10(amplitude));
        }

        /// <summary>dBFS → 0 ~ 1 (LevelFloorDb 아래는 0).</summary>
        private static float DbFrac(float db)
        {
            return Math.Max(0, Math.Min(1, (db - LevelFloorDb) / -LevelFloorDb));
        }

        /// <summary>화면 갱신: 지금 스펙트럼(<paramref name="fresh"/> = 이번에 새 프레임이 있었음)과 파형을 그리고 비트맵에 올린다.</summary>
        public void Present(bool fresh)
        {
            if (_lastFrame != null)
                DrawSpectrum(_lastFrame, fresh);
            DrawWave();
            RenderBitmap();
        }

        /// <summary>비트맵 행 y(0 = 위)마다 담당할 FFT 빈 범위. 세로축은 로그 주파수(FMin ~ fMax).</summary>
        public void Reset(SpectrumAnalyzer analyzer)
        {
            _fMax = Math.Min(8000, analyzer.SampleRate / 2.0 * 0.95);
            _rowLo = new int[SH];
            _rowHi = new int[SH];
            for (int y = 0; y < SH; y++)
            {
                double fTop = RowFrequency(y - 0.5), fBottom = RowFrequency(y + 0.5);
                int lo = (int)Math.Floor(fBottom / analyzer.BinHz), hi = (int)Math.Ceiling(fTop / analyzer.BinHz);
                lo = Math.Max(1, Math.Min(analyzer.BinCount - 1, lo));
                hi = Math.Max(lo, Math.Min(analyzer.BinCount - 1, hi));
                _rowLo[y] = lo;
                _rowHi[y] = hi;
            }
        }

        private double RowFrequency(double y)
        {
            return FMin * Math.Pow(_fMax / FMin, (SH - 1 - y) / (SH - 1));
        }

        private float RowLevel(float[] frame, int y)
        {
            float max = float.MinValue;
            for (int k = _rowLo[y]; k <= _rowHi[y] && k < frame.Length; k++)
                if (frame[k] > max)
                    max = frame[k];
            return (float)Math.Max(0, Math.Min(1, (max - DbFloor) / DbRange));
        }

        /// <summary>새 FFT 프레임: 스펙트로그램을 한 칸 밀고 오른쪽 끝에 그린다.</summary>
        public void AddFrame(float[] frame, float peakDb = LevelFloorDb, float rmsDb = LevelFloorDb)
        {
            _lastFrame = frame;
            Array.Copy(_peakHist, 1, _peakHist, 0, SGW - 1);
            Array.Copy(_rmsHist, 1, _rmsHist, 0, SGW - 1);
            Array.Copy(_voiceHist, 1, _voiceHist, 0, SGW - 1);
            _peakHist[SGW - 1] = peakDb;
            _rmsHist[SGW - 1] = rmsDb;
            _voiceHist[SGW - 1] = _voiceGate.Step(rmsDb, NoiseFloorDb());
            if (_rowLo == null)
                return;
            for (int y = 0; y < SH; y++)
            {
                int row = y * BW;
                Array.Copy(_pixels, row + 1, _pixels, row, SGW - 1);
                _pixels[row + SGW - 1] = Palette[(int)(RowLevel(frame, y) * (Palette.Length - 1))];
            }
        }

        private void DrawSpectrum(float[] frame, bool fresh)
        {
            if (_rowLo == null)
                return;
            const int width = BW - SPX;
            for (int y = 0; y < SH; y++)
            {
                float v = RowLevel(frame, y);
                float s = _specSmooth[y];
                s = fresh && v > s ? v : Math.Max(v, s - 0.015f);   // 빨리 오르고 천천히 내려감
                _specSmooth[y] = s;
                int len = (int)(s * width);
                int color = Palette[(int)(Math.Min(1, s * 0.85 + 0.15) * (Palette.Length - 1))];
                int back = RowFrequency(y) >= MicHealth.HfFrom ? HighBandBg : Bg;     // 마이크 상태의 "고음" 대역을 살짝 칠해 둔다
                int row = y * BW + SPX;
                for (int x = 0; x < width; x++)
                    _pixels[row + x] = x < len ? color : back;
            }
        }

        private readonly float[] _waveCopy = new float[WaveRing];      // 그릴 때 쓰는 사본(33ms마다 새로 만들지 않게)

        private void DrawWave()
        {
            var copy = _waveCopy;
            int pos;
            lock (_waveLock)
            {
                Array.Copy(_wave, copy, WaveRing);
                pos = _wavePos;
            }
            for (int i = WY * BW; i < BH * BW; i++)
                _pixels[i] = Bg;
            int half = (BH - WY) / 2, mid = WY + half;
            int grid = unchecked((int)0xFF2B3037), peakColor = unchecked((int)0xFF2F4F8A), rmsColor = unchecked((int)0xFF4F8CFF), hot = unchecked((int)0xFFE0A030);
            int voiceColor = unchecked((int)0xFF3CC47A), voicePeak = unchecked((int)0xFF1F6B44);
            // 왼쪽 소리 크기 줄: 아래(BH-4)에서 위로 막대. 높이 = (dB - LevelFloorDb) / -LevelFloorDb. 맨 아래 3px은 말소리 띠
            int baseY = BH - 5, barH = baseY - WY - 2;
            foreach (float db in new float[] { -20, -40 })
            {
                int y = baseY - (int)(DbFrac(db) * barH);
                for (int x = 0; x < SGW; x += 3)
                    _pixels[y * BW + x] = grid;
            }
            // 그 구간에 말소리가 있는지 보는 용도 — 말소리 칸(초록)은 칸이 들어올 때 VoiceGate가 한 번 정한다
            // (배경보다 10dB 크고 -50dB 넘으면 켜고, 7dB 아래로 내려간 뒤 0.2초 지나 끔). 지나간 칸은 다시 칠하지 않아 깜빡이지 않는다.
            // 켜는 기준은 실시간 자막 말 구간 끊기(SpeechChunker 기본값)와 같다. 그 밖은 파랑. 옅은 = 최대, 진한 = RMS, -3dB 넘는 최대는 주황
            for (int x = 0; x < SGW; x++)
            {
                int hp = (int)(DbFrac(_peakHist[x]) * barH), hr = (int)(DbFrac(_rmsHist[x]) * barH);
                bool voice = _voiceHist[x];
                int pc = _peakHist[x] > -3 ? hot : voice ? voicePeak : peakColor;
                int rc = voice ? voiceColor : rmsColor;
                if (voice)
                    for (int y = BH - 3; y < BH; y++)
                        _pixels[y * BW + x] = voiceColor;
                for (int d = 0; d <= hp; d++)
                    _pixels[(baseY - d) * BW + x] = d <= hr ? rc : pc;
            }
            // 오른쪽 지금 파형은 위아래 대칭(가운데 선)
            for (int x = SPX; x < BW; x++)
                _pixels[mid * BW + x] = grid;
            // 오른쪽: 지금 파형(최근 0.5초). 크기를 dB로 눌러 작은 말소리도 보이게
            const int width = BW - SPX;
            int per = WaveRing / width;
            for (int x = 0; x < width; x++)
            {
                float lo = 0, hi = 0;
                for (int k = 0; k < per; k++)
                {
                    float v = copy[(pos + x * per + k) % WaveRing];
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
                int yTop = mid - (int)(DbFrac(ToDb(hi)) * (half - 1)), yBottom = mid + (int)(DbFrac(ToDb(-lo)) * (half - 1));
                for (int y = Math.Max(WY, yTop); y <= Math.Min(BH - 1, yBottom); y++)
                    _pixels[y * BW + SPX + x] = rmsColor;
            }
        }

                public void Clear()
        {
            for (int i = 0; i < SGW; i++)
                _peakHist[i] = _rmsHist[i] = LevelFloorDb;
            for (int i = 0; i < _pixels.Length; i++)
                _pixels[i] = Bg;
            RenderBitmap();
        }

        private void RenderBitmap()
        {
            Bitmap.WritePixels(new Int32Rect(0, 0, BW, BH), _pixels, BW * 4, 0);
        }

        /// <summary>왼쪽 주파수 눈금(위쪽 영역만)과 세 영역 이름을 <paramref name="axis"/>에 다시 그린다(크기가 바뀔 때).</summary>
        public void LayoutAxis(Canvas axis)
        {
            _axis = axis;
            _axis.Children.Clear();
            if (_axis.ActualHeight <= 0)
                return;
            double h = _axis.ActualHeight * SH / BH;          // 주파수 축은 위쪽(스펙트로그램·스펙트럼)만
            var fg = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
            foreach (double f in new double[] { 100, 250, 500, 1000, 2000, 4000, 8000 })
            {
                if (f > _fMax)
                    continue;
                double frac = 1 - Math.Log(f / FMin) / Math.Log(_fMax / FMin);
                double y = frac * h;
                var t = new TextBlock { Text = f >= 1000 ? (f / 1000) + "k" : f.ToString(CultureInfo.InvariantCulture), FontFamily = Mono, FontSize = 10, Foreground = fg };
                Canvas.SetLeft(t, 6);
                Canvas.SetTop(t, Math.Max(0, Math.Min(h - 13, y - 7)));
                _axis.Children.Add(t);
                var tick = new Rectangle { Width = 6, Height = 1, Fill = fg };
                Canvas.SetLeft(tick, 33);
                Canvas.SetTop(tick, Math.Max(0, Math.Min(h - 1, y)));
                _axis.Children.Add(tick);
            }
            // 영역 이름: 이미지는 왼쪽 40px 뒤로 늘려 그린다
            double imgW = Math.Max(0, _axis.ActualWidth - 40);
            Caption("스펙트로그램 (시간 →)", 40 + 4, 2);
            Caption("스펙트럼", 40 + imgW * SPX / BW + 4, 2);
            Caption("소리 크기 (dB)", 40 + 4, _axis.ActualHeight * WY / BH + 1);
            Caption("지금 파형", 40 + imgW * SPX / BW + 4, _axis.ActualHeight * WY / BH + 1);
            // 소리 크기 눈금: -20·-40dB (막대 아래 끝 = BH-5, 높이 = BH-5-WY-2)
            double scale = _axis.ActualHeight / BH, baseY = (BH - 5) * scale, barH = (BH - 5 - WY - 2) * scale;
            foreach (float db in new float[] { -20, -40 })
            {
                double y = baseY - DbFrac(db) * barH;
                var t = new TextBlock { Text = db.ToString(CultureInfo.InvariantCulture), FontFamily = Mono, FontSize = 9, Foreground = fg };
                Canvas.SetLeft(t, 8);
                Canvas.SetTop(t, y - 6);
                _axis.Children.Add(t);
            }
        }

        private void Caption(string text, double x, double y)
        {
            var t = new TextBlock { Text = text, FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCD, 0xD6)), Padding = new Thickness(3, 0, 3, 0),
                Background = new SolidColorBrush(Color.FromArgb(0x99, 0x0E, 0x10, 0x13)) };
            Canvas.SetLeft(t, x);
            Canvas.SetTop(t, y);
            _axis.Children.Add(t);
        }

        private static int[] BuildPalette()
        {
            var stops = new[] { new[] { 14, 16, 19 }, new[] { 29, 52, 110 }, new[] { 34, 140, 170 }, new[] { 120, 200, 120 }, new[] { 250, 220, 80 }, new[] { 255, 250, 220 } };
            var p = new int[256];
            for (int i = 0; i < 256; i++)
            {
                double x = i / 255.0 * (stops.Length - 1);
                int a = (int)Math.Floor(x), b = Math.Min(a + 1, stops.Length - 1);
                double t = x - a;
                int r = (int)(stops[a][0] + (stops[b][0] - stops[a][0]) * t);
                int g = (int)(stops[a][1] + (stops[b][1] - stops[a][1]) * t);
                int bl = (int)(stops[a][2] + (stops[b][2] - stops[a][2]) * t);
                p[i] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | bl;
            }
            return p;
        }
    }
}
