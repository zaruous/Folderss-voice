using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderssVoice.Core
{
    /// <summary>마이크 상태 한 항목의 판정.</summary>
    public enum HealthGrade { Unknown, Good, Warn, Bad }

    /// <summary>마이크 상태 한 항목: 값과 판정, 짧은 설명(나쁠 때 할 일).</summary>
    public sealed class HealthItem
    {
        public string Name { get; set; }
        public double? Value { get; set; }
        public HealthGrade Grade { get; set; }
        public string Text { get; set; }
        public string Advice { get; set; }
    }

    /// <summary>
    /// 녹음기 화면의 "마이크 상태": FFT 프레임(<see cref="SpectrumAnalyzer"/>, dBFS)을 받아 최근 약 6초로 네 가지를 판정한다.
    /// 기준은 2026-12-13 실측(docs/운영/모델-평가.md, docs/design.md "먹먹한 마이크"):
    /// - 말소리 크기: 말 구간 프레임 크기(상위 10%). 작으면 받아쓰기가 비어 나온다(작업 프로세스가 최대 +20dB까지 키우지만 그보다 작으면 못 씀).
    /// - 고음(먹먹함): 말 구간에서 4~8kHz ÷ 1kHz 아래 에너지 비. 이 클래스로 잰 값: 정상(TTS) -16 ~ -24dB, 설정을 고친 헤드셋 -28 ~ -38dB,
    ///   문제였던 헤드셋 녹음 -39 ~ -45dB(스트리밍 모델 오류율 16 → 99%), 4kHz 위를 자른 소리 -44 ~ -49dB(98%).
    /// - 잡음: 조용한 구간 프레임 크기(하위 10%).
    /// - 말/잡음 차이.
    /// UI 스레드 한 곳에서만 부른다.
    /// </summary>
    public sealed class MicHealth
    {
        /// <summary>판정에 쓰는 기간(프레임 수로 환산). 50% 겹침 FFT라 48kHz·2048이면 초당 약 47프레임.</summary>
        public const double WindowSeconds = 6;

        // 경계값(실측 근거는 클래스 주석)
        public const double SpeechBad = -55, SpeechWarn = -42, SpeechLoud = -6;
        public const double TiltBad = -43, TiltWarn = -38;
        public const double NoiseWarn = -50, NoiseBad = -40;
        public const double SnrWarn = 20, SnrBad = 12;

        /// <summary>고음 대역 시작(Hz). 2kHz로는 4kHz 위가 잘린 소리(스트리밍 모델 오류율 98%)를 못 가려 4kHz로 한다.</summary>
        public const double HfFrom = 4000;
        /// <summary>잡음은 계속 말하는 동안에도 잡을 수 있게 더 긴 기간(초)의 하위 5%로 잰다.</summary>
        public const double NoiseSeconds = 20;

        private readonly Queue<Frame> _frames = new Queue<Frame>();
        private readonly Queue<double> _levels = new Queue<double>();
        private int _capacity = 280, _noiseCapacity = 940;
        private double _binHz;
        private int _lfTop, _hfBottom;

        private struct Frame
        {
            public double Level, Lf, Hf;       // 전체 크기(dB), 1kHz 아래·4~8kHz 에너지(선형)
        }

        /// <summary>장치를 열 때(샘플레이트가 바뀔 수 있음) 부른다. 쌓인 값을 비운다.</summary>
        public void Reset(int sampleRate, int fftSize)
        {
            _frames.Clear();
            _levels.Clear();
            _binHz = (double)sampleRate / fftSize;
            _lfTop = (int)Math.Floor(1000 / _binHz);
            _hfBottom = (int)Math.Ceiling(HfFrom / _binHz);
            double framesPerSecond = sampleRate / (fftSize / 2.0);
            _capacity = Math.Max(20, (int)(framesPerSecond * WindowSeconds));
            _noiseCapacity = Math.Max(_capacity, (int)(framesPerSecond * NoiseSeconds));
        }

        public void Clear() { _frames.Clear(); _levels.Clear(); }

        /// <summary>FFT 프레임 하나(빈마다 dBFS).</summary>
        public void Add(float[] frameDb)
        {
            if (_binHz <= 0 || frameDb == null)
                return;
            double total = 0, lf = 0, hf = 0;
            int hfTop = Math.Min(frameDb.Length - 1, (int)(8000 / _binHz));      // 8kHz 위는 보지 않는다(16kHz 모델이 듣는 범위)
            for (int k = 1; k < frameDb.Length; k++)
            {
                double p = Math.Pow(10, frameDb[k] / 10.0);
                total += p;
                if (k <= _lfTop)
                    lf += p;
                else if (k >= _hfBottom && k <= hfTop)
                    hf += p;
            }
            double level = 10 * Math.Log10(total + 1e-20);
            _frames.Enqueue(new Frame { Level = level, Lf = lf, Hf = hf });
            while (_frames.Count > _capacity)
                _frames.Dequeue();
            _levels.Enqueue(level);
            while (_levels.Count > _noiseCapacity)
                _levels.Dequeue();
        }

        /// <summary>쌓인 프레임 수(시험용).</summary>
        public int Count { get { return _frames.Count; } }

        /// <summary>지금 판정. 순서: 말소리 크기, 고음, 잡음, 말/잡음 차이.</summary>
        public IReadOnlyList<HealthItem> Evaluate(bool clipped = false)
        {
            var speechItem = new HealthItem { Name = "말소리" };
            var tiltItem = new HealthItem { Name = "고음" };
            var noiseItem = new HealthItem { Name = "잡음" };
            var snrItem = new HealthItem { Name = "말/잡음" };
            var items = new[] { speechItem, tiltItem, noiseItem, snrItem };
            if (_frames.Count < 20)
            {
                foreach (var i in items)
                    i.Text = "재는 중…";
                return items;
            }
            var levels = _levels.OrderBy(x => x).ToArray();
            double noise = levels[(int)(levels.Length * 0.05)];
            noiseItem.Value = noise;
            noiseItem.Grade = noise >= NoiseBad ? HealthGrade.Bad : noise >= NoiseWarn ? HealthGrade.Warn : HealthGrade.Good;
            noiseItem.Text = Db(noise);
            noiseItem.Advice = noiseItem.Grade == HealthGrade.Good ? null : "주변 소음이나 마이크 자체 잡음이 큽니다 — 조용한 곳, 마이크 잡음 억제 확인";

            // 말 구간: 잡음보다 12dB 이상 크고 너무 작지 않은 프레임
            var speech = _frames.Where(f => f.Level >= noise + 12 && f.Level >= -75).ToArray();
            if (speech.Length < 10)
            {
                speechItem.Text = tiltItem.Text = snrItem.Text = "말소리 없음 — 말해 보세요";
                speechItem.Grade = tiltItem.Grade = snrItem.Grade = HealthGrade.Unknown;
                return items;
            }
            var sl = speech.Select(f => f.Level).OrderBy(x => x).ToArray();
            double level = sl[(int)(sl.Length * 0.9)];
            speechItem.Value = level;
            speechItem.Text = Db(level);
            if (clipped || level >= SpeechLoud)
            {
                speechItem.Grade = clipped ? HealthGrade.Bad : HealthGrade.Warn;
                speechItem.Advice = "너무 커서 깨질 수 있습니다 — 녹음 게인이나 Windows 마이크 볼륨을 내리세요";
            }
            else if (level < SpeechBad)
            {
                speechItem.Grade = HealthGrade.Bad;
                speechItem.Advice = "너무 작아 받아쓰기가 비어 나옵니다 — 마이크를 입 가까이, 녹음 게인이나 Windows 마이크 볼륨을 올리세요";
            }
            else if (level < SpeechWarn)
            {
                speechItem.Grade = HealthGrade.Warn;
                speechItem.Advice = "작습니다(실시간 자막이 자동으로 키우지만 잡음도 커짐) — 녹음 게인이나 마이크 볼륨을 올리세요";
            }
            else
                speechItem.Grade = HealthGrade.Good;

            double lf = speech.Sum(f => f.Lf), hf = speech.Sum(f => f.Hf);
            double tilt = 10 * Math.Log10((hf + 1e-20) / (lf + 1e-20));
            tiltItem.Value = tilt;
            tiltItem.Text = Db(tilt);
            tiltItem.Grade = tilt < TiltBad ? HealthGrade.Bad : tilt < TiltWarn ? HealthGrade.Warn : HealthGrade.Good;
            tiltItem.Advice = tiltItem.Grade == HealthGrade.Good ? null
                : "소리가 먹먹합니다(고음 부족 — 실시간 자막 정확도가 크게 떨어짐) — Windows 마이크 속성의 '오디오 향상'·잡음 억제를 끄고, 마이크가 입을 향하게 하세요";

            double snr = level - noise;
            snrItem.Value = snr;
            snrItem.Text = snr.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " dB";
            snrItem.Grade = snr < SnrBad ? HealthGrade.Bad : snr < SnrWarn ? HealthGrade.Warn : HealthGrade.Good;
            snrItem.Advice = snrItem.Grade == HealthGrade.Good ? null : "말소리가 잡음에 묻힙니다 — 마이크를 입 가까이, 주변 소음을 줄이세요";
            return items;
        }

        /// <summary>종합 다섯 단계(화면에는 이 낱말과 원인 항목만 — 예: "나쁨 (고음)").</summary>
        public static readonly string[] Levels = { "아주좋음", "좋음", "보통", "나쁨", "아주나쁨" };

        /// <summary>
        /// 종합: 다섯 단계 + 원인. 모두 좋음이고 여유가 있으면 아주좋음, 모두 좋음이면 좋음, 주의가 있으면 보통,
        /// 나쁨이 하나면 나쁨, 나쁨이 둘 이상이거나 하나가 나쁨 구간 깊숙이(아래 경계) 있으면 아주나쁨.
        /// Text = 단계 낱말 + 좋음이 아닐 때 " (원인 항목들)". Advice = 첫 원인의 할 일(화면에서는 툴팁).
        /// </summary>
        public static HealthItem Overall(IReadOnlyList<HealthItem> items)
        {
            var known = items.Where(i => i.Grade != HealthGrade.Unknown).ToList();
            if (known.Count == 0)
                return new HealthItem { Name = "종합", Grade = HealthGrade.Unknown, Text = "재는 중", Advice = items.Count > 0 ? items[0].Text : null };
            var worst = known.Max(i => i.Grade);
            var causes = known.Where(i => i.Grade == worst && worst != HealthGrade.Good).ToList();
            int level;
            if (worst == HealthGrade.Good)
                level = known.Count == items.Count && Comfortable(items) ? 0 : 1;
            else if (worst == HealthGrade.Warn)
                level = 2;
            else
                level = causes.Count >= 2 || causes.Any(DeepBad) ? 4 : 3;
            string text = Levels[level] + (causes.Count > 0 ? " (" + string.Join(", ", causes.Select(i => i.Name)) + ")" : "");
            return new HealthItem { Name = "종합", Grade = worst, Value = level, Text = text, Advice = causes.Select(i => i.Advice).FirstOrDefault(a => a != null) };
        }

        /// <summary>좋음 구간 안에서도 경계에서 넉넉히 떨어짐(아주좋음).</summary>
        private static bool Comfortable(IReadOnlyList<HealthItem> items)
        {
            double? speech = items[0].Value, tilt = items[1].Value, noise = items[2].Value, snr = items[3].Value;
            return speech >= -35 && speech <= -10 && tilt >= -30 && noise <= -60 && snr >= 30;
        }

        /// <summary>나쁨 구간 깊숙이(아주나쁨).</summary>
        private static bool DeepBad(HealthItem i)
        {
            if (!i.Value.HasValue)
                return false;
            double v = i.Value.Value;
            switch (i.Name)
            {
                case "말소리": return v < SpeechBad - 8;
                case "고음": return v < TiltBad - 5;
                case "잡음": return v > NoiseBad + 5;
                case "말/잡음": return v < SnrBad - 6;
                default: return false;
            }
        }

        private static string Db(double v) { return v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " dB"; }
    }
}
