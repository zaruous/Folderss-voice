using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    /// <summary>[설치] 탭의 사양 판정·성능 측정 결과 저장(SpecCheck·BenchResult·BenchSignal).</summary>
    public class SpecCheckTests
    {
        private const long GB = SpecCheck.GB, MB = SpecCheck.MB;

        /// <summary>사용자 PC: Ryzen 5 5600X(12스레드), 32GB, RTX 3070 8GB.</summary>
        private static PcSpec ThisPc(long free = 20 * GB, long disk = 200 * GB)
        {
            return new PcSpec { CpuName = "AMD Ryzen 5 5600X 6-Core Processor", LogicalCores = 12, TotalMemory = 32 * GB, FreeMemory = free,
                GpuName = "NVIDIA GeForce RTX 3070", GpuMemory = 8 * GB, GpuVendorId = PcSpec.NvidiaVendor, DiskFree = disk };
        }

        [Fact]
        public void SpecOnly_GoodPc_AllGood()
        {
            foreach (var need in SpecCheck.All)
            {
                var v = SpecCheck.Judge(need, ThisPc(), null, 0);
                Assert.Equal(Fit.Good, v.Level);
                Assert.False(v.Measured);
                Assert.Contains("추정", v.Reason);
            }
        }

        [Fact]
        public void SpecOnly_FewCores_Caution_OneCore_Poor()
        {
            var pc = ThisPc();
            pc.LogicalCores = 2;
            Assert.Equal(Fit.Caution, SpecCheck.Judge(SpecCheck.Zipformer, pc, null, 0).Level);
            Assert.Equal(Fit.Good, SpecCheck.Judge(SpecCheck.Speakers, pc, null, 0).Level);     // 화자 나누기는 2개면 됨
            pc.LogicalCores = 6;
            Assert.Equal(Fit.Caution, SpecCheck.Judge(SpecCheck.WhisperLarge, pc, null, 0).Level);   // large-v3는 8개 권장
            pc.LogicalCores = 1;
            Assert.Equal(Fit.Poor, SpecCheck.Judge(SpecCheck.Zipformer, pc, null, 0).Level);
        }

        [Fact]
        public void SpecOnly_Memory_FreeLowIsCaution_TotalLowIsPoor()
        {
            Assert.Equal(Fit.Caution, SpecCheck.Judge(SpecCheck.WhisperLarge, ThisPc(free: 3 * GB), null, 0).Level);
            Assert.Equal(Fit.Good, SpecCheck.Judge(SpecCheck.WhisperSmall, ThisPc(free: 3 * GB), null, 0).Level);
            var small = ThisPc(free: 1 * GB);
            small.TotalMemory = 2 * GB;
            Assert.Equal(Fit.Poor, SpecCheck.Judge(SpecCheck.WhisperLarge, small, null, 0).Level);
        }

        [Fact]
        public void Unknown_WhenNothingRead()
        {
            var v = SpecCheck.Judge(SpecCheck.Zipformer, new PcSpec(), null, 0);
            Assert.Equal(Fit.Unknown, v.Level);
            Assert.Equal("모름", v.Short);
            Assert.Equal(Fit.Unknown, SpecCheck.Judge(SpecCheck.Zipformer, null, null, 0).Level);
            // 하나만 알면 그것으로
            Assert.Equal(Fit.Good, SpecCheck.Judge(SpecCheck.Zipformer, new PcSpec { LogicalCores = 8 }, null, 0).Level);
            Assert.Contains("메모리: 모름", SpecCheck.Judge(SpecCheck.Zipformer, new PcSpec { LogicalCores = 8 }, null, 0).Reason);
        }

        [Fact]
        public void Measured_OverridesSpec()
        {
            var weak = new PcSpec { LogicalCores = 1, TotalMemory = 512 * MB, FreeMemory = 256 * MB };
            var fast = new BenchResult { Rtf = 0.06, LoadMs = 1954, PeakMB = 228, When = new DateTime(2026, 12, 13, 19, 0, 0), Threads = 2 };
            var v = SpecCheck.Judge(SpecCheck.Zipformer, weak, fast, 0);
            Assert.Equal(Fit.Good, v.Level);
            Assert.True(v.Measured);
            Assert.Equal("적합 (측정)", v.Short);
            Assert.Contains("RTF 0.06", v.Reason);
            Assert.Contains("정확도", v.Reason);

            var slow = new BenchResult { Rtf = 2.5, When = DateTime.Now };
            Assert.Equal(Fit.Poor, SpecCheck.Judge(SpecCheck.Zipformer, ThisPc(), slow, 0).Level);
        }

        [Theory]
        [InlineData(ModelUse.Realtime, 0.5, Fit.Good)]
        [InlineData(ModelUse.Realtime, 0.7, Fit.Caution)]
        [InlineData(ModelUse.Realtime, 0.9, Fit.Poor)]
        [InlineData(ModelUse.Refine, 0.34, Fit.Good)]       // 이 PC Whisper small 측정 0.31~0.34
        [InlineData(ModelUse.Refine, 0.6, Fit.Caution)]
        [InlineData(ModelUse.Refine, 1.2, Fit.Poor)]
        [InlineData(ModelUse.Transcribe, 0.73, Fit.Good)]   // 이 PC Whisper large-v3 측정
        [InlineData(ModelUse.Transcribe, 1.5, Fit.Caution)]
        [InlineData(ModelUse.Transcribe, 2.5, Fit.Poor)]
        [InlineData(ModelUse.Speakers, 0.05, Fit.Good)]
        [InlineData(ModelUse.Speakers, 0.8, Fit.Caution)]
        [InlineData(ModelUse.Speakers, 1.1, Fit.Poor)]
        public void Measured_Thresholds(ModelUse use, double rtf, Fit expected)
        {
            var need = SpecCheck.All.First(n => n.Use == use);
            Assert.Equal(expected, SpecCheck.Judge(need, ThisPc(), new BenchResult { Rtf = rtf, When = DateTime.Now }, 0).Level);
        }

        [Fact]
        public void DiskShort_BlocksDownload_EvenWithGoodBench()
        {
            long need = ModelCatalog.WhisperLargeV3.Files.Sum(f => f.Size);
            var v = SpecCheck.Judge(SpecCheck.WhisperLarge, ThisPc(disk: need + 100 * MB), new BenchResult { Rtf = 0.1, When = DateTime.Now }, need);
            Assert.Equal(Fit.Poor, v.Level);
            Assert.True(v.BlockDownload);
            Assert.Equal("디스크 부족", v.Short);
            // 여유 200MB 넘게 있으면 막지 않는다. 이미 설치됐으면(받을 것 0) 디스크는 보지 않는다
            Assert.False(SpecCheck.Judge(SpecCheck.WhisperLarge, ThisPc(disk: need + 300 * MB), null, need).BlockDownload);
            Assert.False(SpecCheck.Judge(SpecCheck.WhisperLarge, ThisPc(disk: 10 * MB), null, 0).BlockDownload);
            // 디스크를 모르면 막지 않는다
            var pc = ThisPc();
            pc.DiskFree = null;
            Assert.False(SpecCheck.Judge(SpecCheck.WhisperLarge, pc, null, need).BlockDownload);
        }

        /// <summary>이 PC 실제 측정값(2026-12-13, docs/design.md)으로 모두 적합.</summary>
        [Fact]
        public void ThisPcMeasurements_AreAllGood()
        {
            var when = new DateTime(2026, 12, 13, 19, 0, 0);
            Assert.Equal(Fit.Good, SpecCheck.Judge(SpecCheck.Zipformer, ThisPc(), new BenchResult { Rtf = 0.0599, When = when }, 0).Level);
            Assert.Equal(Fit.Good, SpecCheck.Judge(SpecCheck.WhisperSmall, ThisPc(), new BenchResult { Rtf = 0.3402, When = when }, 0).Level);
            Assert.Equal(Fit.Good, SpecCheck.Judge(SpecCheck.WhisperLarge, ThisPc(), new BenchResult { Rtf = 0.729, When = when }, 0).Level);
            Assert.Equal(Fit.Good, SpecCheck.Judge(SpecCheck.Speakers, ThisPc(), new BenchResult { Rtf = 0.0454, When = when }, 0).Level);
        }

        [Fact]
        public void ServerGpu_NvidiaMemoryRule()
        {
            Assert.Equal(Fit.Good, SpecCheck.JudgeServerGpu(ThisPc()).Level);
            var pc = ThisPc();
            pc.GpuMemory = 5800L * MB;                                              // RTX 4050 6GB — DXGI가 약 5.8GB로 보고
            Assert.Equal(Fit.Good, SpecCheck.JudgeServerGpu(pc).Level);
            pc.GpuMemory = 4 * GB;
            Assert.Equal(Fit.Caution, SpecCheck.JudgeServerGpu(pc).Level);
            pc.GpuVendorId = 0x1002;
            pc.GpuName = "AMD Radeon";
            Assert.Equal(Fit.Poor, SpecCheck.JudgeServerGpu(pc).Level);
            Assert.Equal(Fit.Unknown, SpecCheck.JudgeServerGpu(new PcSpec()).Level);
        }

        [Fact]
        public void Summary_ShowsKnownAndUnknown()
        {
            string s = SpecCheck.Summary(ThisPc(free: 20 * GB, disk: 500 * GB));
            Assert.StartsWith("이 PC: AMD Ryzen 5 5600X", s);
            Assert.Contains("12스레드", s);
            Assert.Contains("메모리 20GB 여유 / 32GB", s);
            Assert.Contains("RTX 3070 8GB", s);
            Assert.Contains("디스크 여유 500GB", s);
            string unknown = SpecCheck.Summary(new PcSpec());
            Assert.Contains("CPU 모름", unknown);
            Assert.Contains("GPU 모름", unknown);
            Assert.Contains("디스크 여유 모름", unknown);
        }

        [Theory]
        [InlineData("AMD Ryzen 5 5600X 6-Core Processor", "AMD Ryzen 5 5600X")]
        [InlineData("Intel(R) Core(TM) i7-8700 CPU @ 3.20GHz", "Intel Core i7-8700")]
        [InlineData("13th Gen Intel(R) Core(TM) i7-13700", "13th Gen Intel Core i7-13700")]
        [InlineData("AMD Ryzen 7 5800H with Radeon Graphics", "AMD Ryzen 7 5800H")]
        public void ShortCpuName_DropsMarketingWords(string name, string expected)
        {
            Assert.Equal(expected, SpecCheck.ShortCpuName(name));
        }

        [Fact]
        public void Summary_ShortNames_FitsOneLine()
        {
            var pc = ThisPc(free: 20 * GB, disk: 500 * GB);
            pc.CpuName = "AMD Ryzen 5 5600X 6-Core Processor";
            pc.GpuName = "NVIDIA GeForce RTX 3070";
            string s = SpecCheck.Summary(pc, shortNames: true);
            Assert.StartsWith("이 PC: AMD Ryzen 5 5600X · ", s);
            Assert.Contains("메모리 여유 20GB · ", s);
            Assert.Contains("GPU RTX 3070 8GB", s);
            Assert.Contains("디스크 여유 500GB", s);
            Assert.Contains("6-Core Processor", SpecCheck.Summary(pc));     // 툴팁(전체 이름)
        }

        [Fact]
        public void BenchResult_FormatRoundTrip_InvariantCulture()
        {
            var before = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
                var r = new BenchResult { Rtf = 0.3067, LoadMs = 1740, PeakMB = 883, When = new DateTime(2026, 12, 13, 18, 30, 5), Threads = 4 };
                string text = r.Format();
                Assert.Equal("0.3067;1740;883;2026-12-13T18:30:05;4", text);
                var back = BenchResult.Parse(text);
                Assert.Equal(r.Rtf, back.Rtf, 6);
                Assert.Equal(r.LoadMs, back.LoadMs);
                Assert.Equal(r.PeakMB, back.PeakMB);
                Assert.Equal(r.When, back.When);
                Assert.Equal(4, back.Threads);
                // 스레드 없는 4칸도 읽는다
                Assert.Equal(0, BenchResult.Parse("0.5;1;2;2026-12-13T00:00:00").Threads);
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = before;
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("abc")]
        [InlineData("0.5;1;2")]
        [InlineData("-1;1;2;2026-12-13T00:00:00")]
        [InlineData("NaN;1;2;2026-12-13T00:00:00")]
        [InlineData("0.5;x;2;2026-12-13T00:00:00")]
        [InlineData("0.5;1;2;어제")]
        public void BenchResult_ParseBroken_IsNull(string text)
        {
            Assert.Null(BenchResult.Parse(text));
        }

        [Fact]
        public void BenchResult_FromWorkerJson()
        {
            var r = BenchResult.FromWorkerJson("{\"model\":\"whisper\",\"rtf\":0.729,\"loadMs\":9150,\"processMs\":7290,\"peakMB\":3430,\"audioSeconds\":10,\"threads\":8}",
                new DateTime(2026, 12, 13, 19, 1, 2, 345));
            Assert.Equal(0.729, r.Rtf, 6);
            Assert.Equal(9150, r.LoadMs);
            Assert.Equal(3430, r.PeakMB);
            Assert.Equal(8, r.Threads);
            Assert.Equal(new DateTime(2026, 12, 13, 19, 1, 2), r.When);
        }

        [Fact]
        public void BenchSignal_DeterministicSpeechLike()
        {
            var a = BenchSignal.Make(10);
            var b = BenchSignal.Make(10);
            Assert.Equal(160000, a.Length);
            Assert.Equal(a, b);
            Assert.All(a, v => Assert.InRange(v, -1f, 1f));
            double rms = Math.Sqrt(a.Average(v => (double)v * v));
            Assert.True(rms > 0.02, "무음이 아니어야 함: " + rms);
            // 쉼이 있다(1.3~1.6초 구간은 잡음뿐)
            double pause = Math.Sqrt(a.Skip((int)(1.35 * 16000)).Take(3200).Average(v => (double)v * v));
            Assert.True(pause < 0.02, "쉼 구간: " + pause);
        }

        [Fact]
        public void BenchKeys_AreStable()
        {
            Assert.Equal(new[] { "bench.ko-streaming", "bench.whisper-small", "bench.whisper-large-v3", "bench.speakers" }, SpecCheck.All.Select(SpecCheck.BenchKey).ToArray());
            Assert.Equal(ModelCatalog.WhisperLargeV3.Key, SpecCheck.WhisperLarge.Key);
            Assert.Equal(ModelCatalog.WhisperSmall.Key, SpecCheck.WhisperSmall.Key);
        }
    }

    /// <summary>모델 목록: SenseVoice 제거(2026-12-13)·Whisper large-v3 추가, 예전 저장값 대체.</summary>
    public class ModelListTests
    {
        [Fact]
        public void AsrModels_NoSenseVoice_HasLargeV3_DefaultFirst()
        {
            Assert.DoesNotContain(ModelCatalog.AsrModels, m => m.Key == "sensevoice" || m.Kind == "sensevoice");
            Assert.Same(ModelCatalog.WhisperSmall, ModelCatalog.AsrModels[0]);
            Assert.Contains(ModelCatalog.WhisperLargeV3, ModelCatalog.AsrModels);
            Assert.Equal("whisper", ModelCatalog.WhisperLargeV3.Kind);
            Assert.Equal(new[] { "whisper-large-v3-encoder.int8.onnx", "whisper-large-v3-decoder.int8.onnx", "whisper-large-v3-tokens.txt" },
                ModelCatalog.WhisperLargeV3.Files.Select(f => f.Name).ToArray());
            Assert.All(ModelCatalog.WhisperLargeV3.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
        }

        [Fact]
        public void SavedSenseVoice_FallsBackToWhisperSmall()
        {
            Assert.Same(ModelCatalog.WhisperSmall, ModelCatalog.FindAsr("sensevoice"));
            Assert.Equal("whisper-small", ModelCatalog.NormalizeRefineKey("sensevoice"));
            Assert.Equal("whisper-small", ModelCatalog.NormalizeRefineKey(null));
            Assert.Equal("whisper-small", ModelCatalog.NormalizeRefineKey("whisper-small"));
            Assert.Equal("whisper-small", ModelCatalog.NormalizeRefineKey("whisper-large-v3"));    // 보정 목록에는 large-v3가 없다
            Assert.Equal("none", ModelCatalog.NormalizeRefineKey("none"));
        }
    }

    /// <summary>이 PC 서버(Docker/Podman · Speaches): 명령 인수·상태 해석·등록 판단. 실제 docker는 돌리지 않는다.</summary>
    public class SpeachesServerTests
    {
        [Fact]
        public void RunArguments_LocalhostGpuVolume()
        {
            Assert.Equal(new[] { "run", "-d", "--name", "speaches", "--gpus", "all", "--restart", "unless-stopped", "-p", "127.0.0.1:8000:8000",
                "-v", "speaches-hf-cache:/home/ubuntu/.cache/huggingface/hub", "ghcr.io/speaches-ai/speaches:latest-cuda" }, SpeachesServer.RunArguments());
            Assert.Equal(new[] { "start", "speaches" }, SpeachesServer.StartArguments());
            Assert.Equal(new[] { "stop", "speaches" }, SpeachesServer.StopArguments());
            Assert.Equal(new[] { "ps", "-a", "--filter", "name=^speaches$", "--format", "{{.Names}}|{{.State}}" }, SpeachesServer.PsArguments());
        }

        [Fact]
        public void Podman_CdiGpuAndInfoFormat()
        {
            Assert.Equal(new[] { "run", "-d", "--name", "speaches", "--device", "nvidia.com/gpu=all", "--restart", "unless-stopped", "-p", "127.0.0.1:8000:8000",
                "-v", "speaches-hf-cache:/home/ubuntu/.cache/huggingface/hub", "ghcr.io/speaches-ai/speaches:latest-cuda" }, SpeachesServer.RunArguments(ContainerEngine.Podman));
            Assert.Equal(new[] { "info", "--format", "{{.Version.Version}}" }, SpeachesServer.InfoArguments(ContainerEngine.Podman));
            Assert.Equal(new[] { "info", "--format", "{{.ServerVersion}}" }, SpeachesServer.InfoArguments(ContainerEngine.Docker));
            Assert.Equal("--device", SpeachesServer.StartOrRunArguments(ContainerState.Missing, ContainerEngine.Podman)[4]);
            Assert.Equal("podman", SpeachesServer.Command(ContainerEngine.Podman));
            Assert.Equal("docker", SpeachesServer.Command(ContainerEngine.Docker));
        }

        [Fact]
        public void Precision_SeparateContainerPortAndComputeType()
        {
            // float16(기본)은 기존 컨테이너와 같음(환경 변수 없음, 8000)
            Assert.DoesNotContain(SpeachesServer.RunArguments(ContainerEngine.Docker, SpeachesPrecision.Float16), a => a.StartsWith("WHISPER__", StringComparison.Ordinal));
            Assert.Equal(new[] { "run", "-d", "--name", "speaches-int8-float16", "--gpus", "all", "--restart", "unless-stopped", "-p", "127.0.0.1:8001:8000",
                "-e", "WHISPER__COMPUTE_TYPE=int8_float16",
                "-v", "speaches-hf-cache:/home/ubuntu/.cache/huggingface/hub", "ghcr.io/speaches-ai/speaches:latest-cuda" }, SpeachesServer.RunArguments(ContainerEngine.Docker, SpeachesPrecision.Int8Float16));
            Assert.Equal(new[] { "run", "-d", "--name", "speaches-int8", "--device", "nvidia.com/gpu=all", "--restart", "unless-stopped", "-p", "127.0.0.1:8002:8000",
                "-e", "WHISPER__COMPUTE_TYPE=int8",
                "-v", "speaches-hf-cache:/home/ubuntu/.cache/huggingface/hub", "ghcr.io/speaches-ai/speaches:latest-cuda" }, SpeachesServer.RunArguments(ContainerEngine.Podman, SpeachesPrecision.Int8));
            Assert.Equal(new[] { "start", "speaches-int8" }, SpeachesServer.StartOrRunArguments(ContainerState.Stopped, ContainerEngine.Docker, SpeachesPrecision.Int8));
            Assert.Equal(new[] { "stop", "speaches-int8-float16" }, SpeachesServer.StopArguments(SpeachesPrecision.Int8Float16));
            Assert.Equal(new[] { "ps", "-a", "--filter", "name=^speaches-int8$", "--format", "{{.Names}}|{{.State}}" }, SpeachesServer.PsArguments(SpeachesPrecision.Int8));
            Assert.Equal("speaches-int8", SpeachesServer.LogsArguments(1, SpeachesPrecision.Int8)[3]);
            Assert.Equal("http://127.0.0.1:8001/v1", SpeachesServer.BaseUrlOf(SpeachesPrecision.Int8Float16));
            Assert.Equal("http://127.0.0.1:8002/v1/models", SpeachesServer.ModelsUrlOf(SpeachesPrecision.Int8));
            Assert.Equal(3, new[] { SpeachesPrecision.Float16, SpeachesPrecision.Int8Float16, SpeachesPrecision.Int8 }.Select(SpeachesServer.ServerNameOf).Distinct().Count());
            Assert.Equal(SpeachesServer.ServerName, SpeachesServer.ServerNameOf(SpeachesPrecision.Float16));
        }

        [Fact]
        public void Precision_ParsePsAndRegisteredMatchOwnContainer()
        {
            Assert.Equal(ContainerState.Running, SpeachesServer.ParsePs("speaches-int8|running", SpeachesPrecision.Int8));
            Assert.Equal(ContainerState.Missing, SpeachesServer.ParsePs("speaches-int8|running", SpeachesPrecision.Float16));
            Assert.Equal(ContainerState.Missing, SpeachesServer.ParsePs("speaches|running", SpeachesPrecision.Int8));
            var int8f16 = new[] { ("http://127.0.0.1:8001/v1", SpeachesServer.ModelId) };
            Assert.True(SpeachesServer.IsRegistered(int8f16, SpeachesPrecision.Int8Float16));
            Assert.False(SpeachesServer.IsRegistered(int8f16, SpeachesPrecision.Float16));
            Assert.False(SpeachesServer.IsRegistered(int8f16, SpeachesPrecision.Int8));
        }

        [Theory]
        [InlineData(null, ContainerEngine.Docker, null)]
        [InlineData("http://proxy.corp:8080/", ContainerEngine.Docker, "http://proxy.corp:8080")]
        [InlineData("http://127.0.0.1:3128", ContainerEngine.Docker, "http://host.docker.internal:3128")]   // 컨테이너 안 127.0.0.1은 컨테이너 자신
        [InlineData("http://localhost:3128", ContainerEngine.Podman, "http://host.containers.internal:3128")]
        [InlineData("http://user:secret@proxy.corp:8080", ContainerEngine.Docker, "http://proxy.corp:8080")]   // 자격 증명은 넘기지 않음(docker inspect로 보임)
        public void ContainerProxyUrl(string proxy, ContainerEngine engine, string expected)
        {
            Assert.Equal(expected, SpeachesServer.ContainerProxyUrl(proxy == null ? null : new Uri(proxy), engine));
        }

        [Fact]
        public void RunArguments_ProxyEnv()
        {
            var args = SpeachesServer.RunArguments(ContainerEngine.Docker, SpeachesPrecision.Int8, "http://proxy.corp:8080");
            Assert.Equal(new[] { "run", "-d", "--name", "speaches-int8", "--gpus", "all", "--restart", "unless-stopped", "-p", "127.0.0.1:8002:8000",
                "-e", "WHISPER__COMPUTE_TYPE=int8",
                "-e", "HTTP_PROXY=http://proxy.corp:8080", "-e", "HTTPS_PROXY=http://proxy.corp:8080", "-e", "NO_PROXY=localhost,127.0.0.1",
                "-v", "speaches-hf-cache:/home/ubuntu/.cache/huggingface/hub", "ghcr.io/speaches-ai/speaches:latest-cuda" }, args);
            Assert.DoesNotContain(SpeachesServer.RunArguments(ContainerEngine.Docker, SpeachesPrecision.Int8, null), a => a.Contains("PROXY"));
        }

        private static SetupPromptInput PromptInput(ContainerEngine? engine, string proxy = null)
        {
            return new SetupPromptInput
            {
                Engine = engine, EngineRunning = false, StateLine = "Docker: 엔진 꺼짐", LastError = "docker run 실패: pull access denied",
                GpuName = "NVIDIA GeForce RTX 4050 Laptop GPU", GpuMemory = 5800L * SpecCheck.MB,
                Precision = SpeachesPrecision.Int8Float16, SystemProxy = proxy == null ? null : new Uri(proxy)
            };
        }

        [Fact]
        public void SetupPrompt_HasExactAppCommandAndProxy()
        {
            string prompt = SpeachesServer.SetupPrompt(PromptInput(ContainerEngine.Docker, "http://127.0.0.1:3128"));
            // 앱이 실행할 명령과 같아야 한다(이름·포트·환경 변수를 LLM이 바꾸면 앱이 못 찾음)
            Assert.Contains("docker " + string.Join(" ", SpeachesServer.RunArguments(ContainerEngine.Docker, SpeachesPrecision.Int8Float16, "http://host.docker.internal:3128")), prompt);
            Assert.Contains("http://127.0.0.1:3128", prompt);                   // Windows 프록시 원래 주소
            Assert.Contains("Resources > Proxies", prompt);                   // 이미지 받기 프록시는 Docker Desktop 설정
            Assert.Contains("RTX 4050", prompt);
            Assert.Contains("pull access denied", prompt);                    // 마지막 오류
            Assert.Contains("prune", prompt);                                 // 지우는 명령 금지 규칙
            Assert.DoesNotContain("podman run", prompt);
        }

        [Fact]
        public void SetupPrompt_NoEngine_BothCommands_NoProxy()
        {
            string prompt = SpeachesServer.SetupPrompt(PromptInput(null));
            Assert.Contains("docker " + string.Join(" ", SpeachesServer.RunArguments(ContainerEngine.Docker, SpeachesPrecision.Int8Float16)), prompt);
            Assert.Contains("podman " + string.Join(" ", SpeachesServer.RunArguments(ContainerEngine.Podman, SpeachesPrecision.Int8Float16)), prompt);
            Assert.Contains("nvidia-ctk cdi generate", prompt);               // Podman GPU 준비
            Assert.Contains("직접 연결", prompt);
            Assert.DoesNotContain("HTTP_PROXY=", prompt);
        }

        [Theory]
        // docker 설치·실행, docker 설치, podman 설치·실행, podman 설치 → 고를 엔진(null: 둘 다 없음)
        [InlineData(true, true, true, true, ContainerEngine.Docker)]     // 둘 다 돌면 Docker
        [InlineData(true, false, true, true, ContainerEngine.Podman)]    // Docker 꺼짐, Podman 돎
        [InlineData(false, false, true, true, ContainerEngine.Podman)]   // Podman만
        [InlineData(false, false, true, false, ContainerEngine.Podman)]  // Podman만, machine 꺼짐
        [InlineData(true, false, true, false, ContainerEngine.Docker)]   // 둘 다 꺼짐 → Docker 안내
        [InlineData(true, false, false, false, ContainerEngine.Docker)]
        [InlineData(false, false, false, false, null)]
        public void ChooseEngine(bool dockerInstalled, bool dockerRunning, bool podmanInstalled, bool podmanRunning, ContainerEngine? expected)
        {
            Assert.Equal(expected, SpeachesServer.ChooseEngine(dockerInstalled, dockerRunning, podmanInstalled, podmanRunning));
        }

        [Fact]
        public void StartOrRun_DependsOnState()
        {
            Assert.Equal("run", SpeachesServer.StartOrRunArguments(ContainerState.Missing)[0]);
            Assert.Equal(new[] { "start", "speaches" }, SpeachesServer.StartOrRunArguments(ContainerState.Stopped));
            Assert.Equal(new[] { "start", "speaches" }, SpeachesServer.StartOrRunArguments(ContainerState.Starting));
            Assert.Null(SpeachesServer.StartOrRunArguments(ContainerState.Running));
        }

        [Fact]
        public void NoDeleteCommands()
        {
            foreach (var args in new[] { SpeachesServer.RunArguments(), SpeachesServer.RunArguments(ContainerEngine.Podman), SpeachesServer.InfoArguments(ContainerEngine.Podman), SpeachesServer.StartArguments(), SpeachesServer.StopArguments(), SpeachesServer.InfoArguments(), SpeachesServer.PsArguments(), SpeachesServer.LogsArguments(1) })
                Assert.DoesNotContain(args, a => a == "rm" || a == "rmi" || a == "--rm" || a == "prune");
        }

        [Theory]
        [InlineData("speaches|running\n", ContainerState.Running)]
        [InlineData("speaches|exited", ContainerState.Stopped)]
        [InlineData("speaches|created", ContainerState.Starting)]
        [InlineData("speaches|restarting", ContainerState.Starting)]
        [InlineData("", ContainerState.Missing)]
        [InlineData(null, ContainerState.Missing)]
        [InlineData("speaches-old|running", ContainerState.Missing)]
        public void ParsePs(string output, ContainerState expected)
        {
            Assert.Equal(expected, SpeachesServer.ParsePs(output));
        }

        [Fact]
        public void ModelsContain()
        {
            string json = "{\"data\":[{\"id\":\"Systran/faster-whisper-large-v3\",\"object\":\"model\"},{\"id\":\"other\"}],\"object\":\"list\"}";
            Assert.True(SpeachesServer.ModelsContain(json, SpeachesServer.ModelId));
            Assert.False(SpeachesServer.ModelsContain("{\"data\":[]}", SpeachesServer.ModelId));
            Assert.False(SpeachesServer.ModelsContain("<html>", SpeachesServer.ModelId));
            Assert.False(SpeachesServer.ModelsContain(null, SpeachesServer.ModelId));
        }

        [Fact]
        public void IsRegistered_SameUrlAndModel()
        {
            Assert.True(SpeachesServer.IsRegistered(new[] { ("http://127.0.0.1:8000/v1/", "Systran/faster-whisper-large-v3") }));
            Assert.True(SpeachesServer.IsRegistered(new[] { ("http://127.0.0.1:8000/v1/audio/transcriptions", " systran/faster-whisper-large-v3 ") }));
            Assert.False(SpeachesServer.IsRegistered(new[] { ("http://127.0.0.1:8000/v1", "whisper-1") }));
            Assert.False(SpeachesServer.IsRegistered(new[] { ("http://127.0.0.1:9000/v1", SpeachesServer.ModelId) }));
            Assert.False(SpeachesServer.IsRegistered(new[] { ("", SpeachesServer.ModelId) }));
            Assert.False(SpeachesServer.IsRegistered(null));
        }

        [Fact]
        public void LastLine_TrimsAndCuts()
        {
            Assert.Equal("b", SpeachesServer.LastLine("a\nb\n\n"));
            Assert.Equal("", SpeachesServer.LastLine(null));
            Assert.Equal(new string('x', 10) + "…", SpeachesServer.LastLine(new string('x', 20), 10));
        }
    }
}
