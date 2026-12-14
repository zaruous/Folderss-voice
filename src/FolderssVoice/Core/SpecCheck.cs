using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FolderssVoice.Core
{
    /// <summary>이 PC 사양. 읽지 못한 값은 null(모름) — 판정은 모르는 값을 건너뛴다.</summary>
    public sealed class PcSpec
    {
        public string CpuName { get; set; }
        /// <summary>논리 코어(스레드) 수. 0이면 모름.</summary>
        public int LogicalCores { get; set; }
        public long? TotalMemory { get; set; }
        public long? FreeMemory { get; set; }
        /// <summary>전용 메모리가 가장 큰 하드웨어 GPU(소프트웨어 어댑터 제외).</summary>
        public string GpuName { get; set; }
        public long? GpuMemory { get; set; }
        /// <summary>PCI 제조사 번호(NVIDIA 0x10DE, AMD 0x1002, Intel 0x8086). 0이면 모름.</summary>
        public int GpuVendorId { get; set; }
        /// <summary>모델 폴더가 있는 드라이브의 여유 공간.</summary>
        public long? DiskFree { get; set; }

        public const int NvidiaVendor = 0x10DE;
        public bool IsNvidia { get { return GpuVendorId == NvidiaVendor; } }
    }

    public enum Fit { Unknown, Good, Caution, Poor }

    /// <summary>모델 한 벌의 판정: 등급, 짧은 글(표 칸), 이유(툴팁).</summary>
    public sealed class Verdict
    {
        public Fit Level { get; set; }
        public string Short { get; set; }
        public string Reason { get; set; }
        /// <summary>디스크가 모자라 [받기]를 막아야 함.</summary>
        public bool BlockDownload { get; set; }
        /// <summary>측정값으로 판정했는지(아니면 사양 추정).</summary>
        public bool Measured { get; set; }
    }

    /// <summary>모델 용도 — 측정값(RTF) 기준이 다르다.</summary>
    public enum ModelUse { Realtime, Refine, Transcribe, Speakers }

    /// <summary>판정 대상 모델 한 벌의 요구 사항.</summary>
    public sealed class ModelNeed
    {
        /// <summary>설정 키(<c>bench.&lt;Key&gt;</c>)와 작업 프로세스 <c>bench --model</c>에 쓰는 이름.</summary>
        public string Key { get; set; }
        public string Name { get; set; }
        public ModelUse Use { get; set; }
        public int MinCores { get; set; }
        public long MinFreeMemory { get; set; }
    }

    /// <summary>[성능 측정] 결과 한 건. 설정에는 "rtf;loadMs;peakMB;측정일시[;스레드]"(문화권 무관)로 저장한다.</summary>
    public sealed class BenchResult
    {
        /// <summary>처리 시간 / 소리 길이(작을수록 빠름, 1이면 실시간과 같은 속도).</summary>
        public double Rtf { get; set; }
        public int LoadMs { get; set; }
        public int PeakMB { get; set; }
        public DateTime When { get; set; }
        public int Threads { get; set; }

        public string Format()
        {
            var c = CultureInfo.InvariantCulture;
            return Rtf.ToString("0.0000", c) + ";" + LoadMs.ToString(c) + ";" + PeakMB.ToString(c) + ";" + When.ToString("yyyy-MM-ddTHH:mm:ss", c)
                + (Threads > 0 ? ";" + Threads.ToString(c) : "");
        }

        /// <summary>작업 프로세스 <c>bench</c>가 쓴 JSON 한 줄(rtf·loadMs·peakMB·threads) → 결과. 측정일시는 초 단위로 자른다.</summary>
        public static BenchResult FromWorkerJson(string json, DateTime when)
        {
            using (var doc = System.Text.Json.JsonDocument.Parse(json))
            {
                var r = doc.RootElement;
                return new BenchResult
                {
                    Rtf = r.GetProperty("rtf").GetDouble(),
                    LoadMs = (int)r.GetProperty("loadMs").GetInt64(),
                    PeakMB = (int)r.GetProperty("peakMB").GetInt64(),
                    Threads = r.TryGetProperty("threads", out var t) ? t.GetInt32() : 0,
                    When = new DateTime(when.Year, when.Month, when.Day, when.Hour, when.Minute, when.Second)
                };
            }
        }

        /// <summary>저장된 글 → 결과. 비었거나 형식이 틀리면 null(측정 안 함으로 본다).</summary>
        public static BenchResult Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            var p = text.Trim().Split(';');
            var c = CultureInfo.InvariantCulture;
            if (p.Length < 4
                || !double.TryParse(p[0], NumberStyles.Float, c, out double rtf) || double.IsNaN(rtf) || double.IsInfinity(rtf) || rtf < 0
                || !int.TryParse(p[1], NumberStyles.Integer, c, out int load) || load < 0
                || !int.TryParse(p[2], NumberStyles.Integer, c, out int peak) || peak < 0
                || !DateTime.TryParseExact(p[3], "yyyy-MM-ddTHH:mm:ss", c, DateTimeStyles.None, out var when))
                return null;
            int threads = 0;
            if (p.Length >= 5 && !int.TryParse(p[4], NumberStyles.Integer, c, out threads))
                threads = 0;
            return new BenchResult { Rtf = rtf, LoadMs = load, PeakMB = peak, When = when, Threads = Math.Max(0, threads) };
        }
    }

    /// <summary>
    /// 설정 > 녹음기 > [설치] 탭의 "이 PC에서 돌리기 충분한가" 판정. 측정값([성능 측정])이 있으면 그것으로, 없으면 사양으로 추정한다.
    /// 기준값은 모두 이 클래스의 상수 — 사양 기준은 모델 크기·sherpa-onnx CPU 실행 경험에서 잡은 <b>추정값</b>이다(docs/design.md "설치 탭 사양 판정·성능 측정").
    /// </summary>
    public static class SpecCheck
    {
        public const long MB = 1024L * 1024;
        public const long GB = 1024L * MB;

        // ── 사양 기준(추정) ──
        /// <summary>권장 논리 코어 수(실시간 Zipformer·Whisper small). 이보다 적으면 주의, <see cref="MinCoresPoor"/> 이하면 부족.</summary>
        public const int RecommendedCores = 4;
        public const int MinCoresPoor = 1;
        /// <summary>모델을 올리는 데 필요한 여유 메모리(추정, 측정 최대 메모리 + 여유).</summary>
        public const long ZipformerMemory = 1 * GB, WhisperSmallMemory = 1536 * MB, WhisperLargeMemory = 4 * GB, SpeakersMemory = 1 * GB;
        /// <summary>Whisper large-v3(CPU)의 권장 논리 코어 수.</summary>
        public const int WhisperLargeCores = 8;
        /// <summary>받을 때 모델 크기 말고 더 남겨 둘 디스크.</summary>
        public const long DiskReserve = 200 * MB;

        // ── 측정 기준(RTF = 처리 시간 / 소리 길이) ──
        /// <summary>실시간 자막 1단계: 다른 일(보정·소리 분석)과 함께 돌아도 밀리지 않게 절반 이하면 적합.</summary>
        public const double RealtimeGood = 0.5, RealtimeCaution = 0.8;
        /// <summary>
        /// 실시간 보정(Whisper small): 5초 말 덩어리를 2초 안에 고치면(0.4 이하) 적합, 실시간보다 느리면(1.0 초과) 부족.
        /// Whisper는 조각 길이와 상관없이 30초 창을 처리해 조각마다 걸리는 시간이 거의 같다 — 처음 잡은 0.3(1초 안)은 이 PC(Ryzen 5 5600X, 스레드 4) 측정 0.31~0.34로 넘어서 0.4로 정했다.
        /// </summary>
        public const double RefineGood = 0.4, RefineCaution = 1.0;
        /// <summary>자막 만들기 전용 받아쓰기(Whisper large-v3 CPU): 녹음 길이 안에 끝나면 적합, 두 배 넘게 걸리면 부족.</summary>
        public const double TranscribeGood = 1.0, TranscribeCaution = 2.0;
        /// <summary>화자 나누기(녹음 뒤 자막 만들기): 녹음 길이 절반 안에 끝나면 적합, 녹음보다 오래 걸리면 부족.</summary>
        public const double SpeakersGood = 0.5, SpeakersCaution = 1.0;

        // ── Whisper large 서버(Docker Speaches) ──
        /// <summary>
        /// NVIDIA GPU 전용 메모리 권장(large-v3 float16 약 3~4.5GB + 여유). 이보다 적으면 주의, NVIDIA가 아니면 부족.
        /// 6GB 카드는 DXGI가 5.8GB 안팎으로 보고하므로(예: RTX 4050) 6GB가 아닌 5.5GB로 잡는다.
        /// </summary>
        public const long ServerGpuMemory = 11 * GB / 2;

        public static readonly ModelNeed Zipformer = new ModelNeed { Key = "ko-streaming", Name = "한국어 스트리밍 Zipformer", Use = ModelUse.Realtime, MinCores = RecommendedCores, MinFreeMemory = ZipformerMemory };
        public static readonly ModelNeed WhisperSmall = new ModelNeed { Key = "whisper-small", Name = "Whisper small", Use = ModelUse.Refine, MinCores = RecommendedCores, MinFreeMemory = WhisperSmallMemory };
        public static readonly ModelNeed WhisperLarge = new ModelNeed { Key = "whisper-large-v3", Name = "Whisper large-v3", Use = ModelUse.Transcribe, MinCores = WhisperLargeCores, MinFreeMemory = WhisperLargeMemory };
        public static readonly ModelNeed Speakers = new ModelNeed { Key = "speakers", Name = "화자 나누기", Use = ModelUse.Speakers, MinCores = 2, MinFreeMemory = SpeakersMemory };

        public static readonly ModelNeed[] All = { Zipformer, WhisperSmall, WhisperLarge, Speakers };

        public const string BenchKeyPrefix = "bench.";
        public static string BenchKey(ModelNeed need) { return BenchKeyPrefix + need.Key; }

        public static void Thresholds(ModelUse use, out double good, out double caution)
        {
            switch (use)
            {
                case ModelUse.Realtime: good = RealtimeGood; caution = RealtimeCaution; break;
                case ModelUse.Refine: good = RefineGood; caution = RefineCaution; break;
                case ModelUse.Transcribe: good = TranscribeGood; caution = TranscribeCaution; break;
                default: good = SpeakersGood; caution = SpeakersCaution; break;
            }
        }

        public static string FitLabel(Fit fit)
        {
            switch (fit)
            {
                case Fit.Good: return "적합";
                case Fit.Caution: return "주의";
                case Fit.Poor: return "부족";
                default: return "모름";
            }
        }

        /// <summary>
        /// 판정. 순서: (1) 설치 안 됐고 디스크가 모자라면 부족(받기 막음), (2) 측정값이 있으면 RTF로, (3) 사양(코어·메모리)으로 추정.
        /// </summary>
        /// <param name="missingBytes">아직 받아야 할 크기(설치됐으면 0).</param>
        public static Verdict Judge(ModelNeed need, PcSpec spec, BenchResult bench, long missingBytes)
        {
            spec = spec ?? new PcSpec();
            if (missingBytes > 0 && spec.DiskFree.HasValue && spec.DiskFree.Value < missingBytes + DiskReserve)
                return new Verdict
                {
                    Level = Fit.Poor,
                    Short = "디스크 부족",
                    BlockDownload = true,
                    Reason = "모델 폴더 드라이브 여유 " + Size(spec.DiskFree.Value) + " — 받으려면 " + Size(missingBytes) + " + 여유 " + Size(DiskReserve) + "가 필요합니다. 공간을 비운 뒤 [새로 고침]."
                };

            Thresholds(need.Use, out double good, out double caution);
            string rule = "측정 기준(RTF = 처리 시간 / 소리 길이): " + Num(good) + " 이하 적합, " + Num(caution) + " 이하 주의, 넘으면 부족 — " + UseText(need.Use) + ".";
            if (bench != null)
            {
                var level = bench.Rtf <= good ? Fit.Good : bench.Rtf <= caution ? Fit.Caution : Fit.Poor;
                string measured = "측정값(" + bench.When.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "): RTF " + Num(bench.Rtf)
                    + (bench.Rtf > 0 ? " (실시간의 " + (1 / bench.Rtf).ToString("0.#", CultureInfo.InvariantCulture) + "배 빠름)" : "")
                    + ", 모델 올리기 " + (bench.LoadMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "초, 최대 메모리 " + bench.PeakMB + "MB"
                    + (bench.Threads > 0 ? ", 스레드 " + bench.Threads : "") + ".";
                string memory = spec.FreeMemory.HasValue && spec.FreeMemory.Value < bench.PeakMB * MB
                    ? " 지금 여유 메모리(" + Size(spec.FreeMemory.Value) + ")가 측정 때 쓴 메모리보다 적습니다." : "";
                return new Verdict
                {
                    Level = level,
                    Short = FitLabel(level) + " (측정)",
                    Measured = true,
                    Reason = measured + memory + "\n" + rule + "\n내용 정확도는 재지 않았습니다(코드로 만든 의사 음성)."
                };
            }

            // 사양 추정
            var reasons = new List<string>();
            var fit = Fit.Good;
            bool anyKnown = false;
            if (spec.LogicalCores > 0)
            {
                anyKnown = true;
                if (spec.LogicalCores <= MinCoresPoor)
                {
                    fit = Worse(fit, Fit.Poor);
                    reasons.Add("논리 코어 " + spec.LogicalCores + "개 — 너무 적습니다(권장 " + need.MinCores + "개 이상).");
                }
                else if (spec.LogicalCores < need.MinCores)
                {
                    fit = Worse(fit, Fit.Caution);
                    reasons.Add("논리 코어 " + spec.LogicalCores + "개 — 권장 " + need.MinCores + "개보다 적어 느릴 수 있습니다.");
                }
                else
                    reasons.Add("논리 코어 " + spec.LogicalCores + "개(권장 " + need.MinCores + "개 이상) 충족.");
            }
            else
                reasons.Add("코어 수: 모름.");
            if (spec.TotalMemory.HasValue || spec.FreeMemory.HasValue)
            {
                anyKnown = true;
                if (spec.TotalMemory.HasValue && spec.TotalMemory.Value < need.MinFreeMemory)
                {
                    fit = Worse(fit, Fit.Poor);
                    reasons.Add("전체 메모리 " + Size(spec.TotalMemory.Value) + " — 필요 " + Size(need.MinFreeMemory) + "보다 적습니다.");
                }
                else if (spec.FreeMemory.HasValue && spec.FreeMemory.Value < need.MinFreeMemory)
                {
                    fit = Worse(fit, Fit.Caution);
                    reasons.Add("여유 메모리 " + Size(spec.FreeMemory.Value) + " — 필요 " + Size(need.MinFreeMemory) + "보다 적습니다(다른 프로그램을 닫으면 될 수 있음).");
                }
                else if (spec.FreeMemory.HasValue)
                    reasons.Add("여유 메모리 " + Size(spec.FreeMemory.Value) + "(필요 " + Size(need.MinFreeMemory) + ") 충족.");
                else
                    reasons.Add("여유 메모리: 모름(전체 " + Size(spec.TotalMemory.Value) + ").");
            }
            else
                reasons.Add("메모리: 모름.");
            if (!anyKnown)
                return new Verdict { Level = Fit.Unknown, Short = "모름", Reason = "이 PC 사양을 읽지 못했습니다. [성능 측정]으로 실제 속도를 재 보세요.\n" + rule };
            return new Verdict
            {
                Level = fit,
                Short = FitLabel(fit),
                Reason = "사양 기준(추정): " + string.Join(" ", reasons) + "\n[성능 측정]을 하면 실제 속도로 판정합니다. " + rule
            };
        }

        /// <summary>Whisper large 서버(Docker Speaches, GPU) — 이 PC GPU 기준 판정만(설치하지 않음).</summary>
        public static Verdict JudgeServerGpu(PcSpec spec)
        {
            spec = spec ?? new PcSpec();
            if (string.IsNullOrEmpty(spec.GpuName))
                return new Verdict { Level = Fit.Unknown, Short = "모름", Reason = "GPU를 읽지 못했습니다." };
            string gpu = spec.GpuName + (spec.GpuMemory.HasValue ? " " + Size(spec.GpuMemory.Value) : "");
            if (!spec.IsNvidia)
                return new Verdict { Level = Fit.Poor, Short = "부족", Reason = gpu + " — NVIDIA GPU(CUDA)가 아니어서 GPU 가속을 쓸 수 없습니다." };
            if (!spec.GpuMemory.HasValue)
                return new Verdict { Level = Fit.Unknown, Short = "모름", Reason = gpu + " — 전용 메모리를 읽지 못했습니다." };
            return spec.GpuMemory.Value >= ServerGpuMemory
                ? new Verdict { Level = Fit.Good, Short = "적합", Reason = gpu + " — 전용 메모리 " + Size(ServerGpuMemory) + " 이상." }
                : new Verdict { Level = Fit.Caution, Short = "주의", Reason = gpu + " — 전용 메모리가 권장 " + Size(ServerGpuMemory) + "보다 적어 large-v3가 안 올라가거나 느릴 수 있습니다." };
        }

        /// <summary>"이 PC" 한 줄: CPU·코어·메모리 여유/전체·GPU·디스크 여유. <paramref name="shortNames"/>: 설정 창 한 줄에 들어가게 CPU·GPU 이름을 줄이고 스레드 수·전체 메모리를 뺌(전체는 툴팁).</summary>
        public static string Summary(PcSpec spec, bool shortNames = false)
        {
            spec = spec ?? new PcSpec();
            string cpu = string.IsNullOrWhiteSpace(spec.CpuName) ? null : shortNames ? ShortCpuName(spec.CpuName) : spec.CpuName.Trim();
            string gpuName = string.IsNullOrWhiteSpace(spec.GpuName) ? null : shortNames ? ShortGpuName(spec.GpuName) : spec.GpuName.Trim();
            var parts = new List<string>
            {
                (cpu ?? "CPU 모름") + (spec.LogicalCores > 0 && !shortNames ? " (" + spec.LogicalCores + "스레드)" : ""),
                shortNames
                    ? "메모리 여유 " + (spec.FreeMemory.HasValue ? Size(spec.FreeMemory.Value) : "?")
                    : "메모리 " + (spec.FreeMemory.HasValue ? Size(spec.FreeMemory.Value) : "?") + " 여유 / " + (spec.TotalMemory.HasValue ? Size(spec.TotalMemory.Value) : "?"),
                "GPU " + (gpuName == null ? "모름" : gpuName + (spec.GpuMemory.HasValue ? " " + Size(spec.GpuMemory.Value) : "")),
                "디스크 여유 " + (spec.DiskFree.HasValue ? Size(spec.DiskFree.Value) : "모름")
            };
            return "이 PC: " + string.Join(" · ", parts);
        }

        /// <summary>"AMD Ryzen 5 5600X 6-Core Processor" → "AMD Ryzen 5 5600X", "Intel(R) Core(TM) i7-8700 CPU @ 3.20GHz" → "Intel Core i7-8700".</summary>
        public static string ShortCpuName(string name)
        {
            string s = System.Text.RegularExpressions.Regex.Replace(name ?? "", @"\((R|TM)\)|®|™", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+(\d+-Core\s+)?Processor\b.*$|\s+CPU\s*@.*$|\s+with\s+Radeon.*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
            return s.Length > 0 ? s : (name ?? "").Trim();
        }

        /// <summary>"NVIDIA GeForce RTX 3070" → "RTX 3070".</summary>
        public static string ShortGpuName(string name)
        {
            string s = System.Text.RegularExpressions.Regex.Replace(name ?? "", @"^\s*NVIDIA\s+|\bGeForce\s+|\((R|TM)\)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            return s.Length > 0 ? s : (name ?? "").Trim();
        }

        public static string Size(long bytes)
        {
            return bytes >= GB ? (bytes / (double)GB).ToString("0.#", CultureInfo.InvariantCulture) + "GB" : Math.Max(0, bytes / MB) + "MB";
        }

        private static string Num(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }

        private static Fit Worse(Fit a, Fit b) { return (int)b > (int)a ? b : a; }

        private static string UseText(ModelUse use)
        {
            switch (use)
            {
                case ModelUse.Realtime: return "실시간 자막은 다른 처리와 함께 돌아도 밀리지 않아야 합니다";
                case ModelUse.Refine: return "실시간 보정은 5초 말 덩어리를 2초 안에(0.4 이하) 고쳐야 다음 말과 겹치지 않습니다";
                case ModelUse.Transcribe: return "녹음 길이 안에 자막이 끝나면 적합";
                default: return "녹음 길이 절반 안에 끝나면 적합";
            }
        }
    }

    /// <summary>
    /// [성능 측정]용 결정적 의사 음성(16 kHz). 기본 주파수가 흔들리는 고조파 + 모음 같은 공명 + 음절 포락선(초당 약 4음절, 사이사이 쉼) + 약한 잡음.
    /// 인식 결과는 의미가 없다 — 처리 속도(RTF)·메모리만 잰다. 무음이면 모델이 일을 덜 해 너무 빠르게 나오므로 말소리처럼 에너지가 있게 만든다.
    /// </summary>
    public static class BenchSignal
    {
        public const int Rate = 16000;

        public static float[] Make(double seconds)
        {
            int n = Math.Max(0, (int)(seconds * Rate));
            var x = new float[n];
            uint seed = 12345;
            double phase = 0;
            double[] formants = { 700, 1200, 2500 };
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / Rate;
                double f0 = 150 + 50 * Math.Sin(2 * Math.PI * 0.7 * t) + 20 * Math.Sin(2 * Math.PI * 3.1 * t);
                phase += 2 * Math.PI * f0 / Rate;
                // 음절: 0.25초 주기, 1.6초마다 0.3초 쉼
                double syl = Math.Max(0, Math.Sin(Math.PI * ((t * 4) % 1.0)));
                double pause = (t % 1.6) > 1.3 ? 0 : 1;
                double env = syl * pause;
                double v = 0;
                for (int h = 1; h <= 12; h++)
                {
                    double fh = f0 * h;
                    double gain = 0;
                    foreach (var f in formants)
                        gain += 1.0 / (1 + Math.Pow((fh - f) / 150, 2));
                    v += gain * Math.Sin(h * phase) / h;
                }
                seed = seed * 1664525 + 1013904223;
                double noise = ((seed >> 8) / 16777216.0 - 0.5) * 0.02;
                x[i] = (float)Math.Max(-1, Math.Min(1, 0.25 * env * v + noise));
            }
            return x;
        }
    }
}
