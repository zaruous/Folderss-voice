using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace FolderssVoice.Core
{
    /// <summary>
    /// "이 PC 서버 (Docker/Podman · GPU)": Speaches(faster-whisper, OpenAI 호환) 컨테이너로 Whisper large-v3를 GPU에서 돌린다.
    /// 여기는 docker·podman 명령 인수·상태 해석·등록 여부 판단만(단위 시험). 실행은 Platform/DockerCli, 화면은 설정 > 녹음기 > [설치].
    /// 컨테이너·이미지를 지우는 명령은 일부러 두지 않는다(실수로 받은 모델·설정을 지우지 않게).
    /// 계산 형식(<see cref="SpeachesPrecision"/>)마다 컨테이너·포트를 따로 둔다(형식은 컨테이너를 만들 때 정해지고, 바꾸려면 지워야 하므로).
    /// 모델 캐시 볼륨·이미지는 같이 쓴다. 이름 없는 상수·인수 기본값은 float16(기존 컨테이너).
    /// </summary>
    public static class SpeachesServer
    {
        public const string ContainerName = "speaches";
        public const string Image = "ghcr.io/speaches-ai/speaches:latest-cuda";
        public const string Volume = "speaches-hf-cache";
        public const int Port = 8000;
        /// <summary>127.0.0.1에만 연다(다른 PC에서 접속 못 하게).</summary>
        public const string BaseUrl = "http://127.0.0.1:8000/v1";
        public const string ModelId = "Systran/faster-whisper-large-v3";
        public const string ServerName = "이 PC Whisper large-v3";
        /// <summary>확인 대화상자에 보이는 받을 크기(대략).</summary>
        public const string DownloadSizeText = "이미지 약 8.6GB + 모델 약 3GB";

        public static string ModelsUrl { get { return BaseUrl + "/models"; } }
        public static string ModelUrl { get { return BaseUrl + "/models/" + ModelId; } }

        public static readonly SpeachesPrecision[] Precisions = { SpeachesPrecision.Float16, SpeachesPrecision.Int8Float16, SpeachesPrecision.Int8 };

        /// <summary>Speaches WHISPER__COMPUTE_TYPE 값. float16은 null(설정 안 함 = 모델 저장 형식 float16, 기존 컨테이너와 같게).</summary>
        public static string ComputeTypeOf(SpeachesPrecision p)
        {
            return p == SpeachesPrecision.Int8Float16 ? "int8_float16" : p == SpeachesPrecision.Int8 ? "int8" : null;
        }
        public static string ContainerNameOf(SpeachesPrecision p)
        {
            return p == SpeachesPrecision.Int8Float16 ? ContainerName + "-int8-float16" : p == SpeachesPrecision.Int8 ? ContainerName + "-int8" : ContainerName;
        }
        public static int PortOf(SpeachesPrecision p)
        {
            return p == SpeachesPrecision.Int8Float16 ? Port + 1 : p == SpeachesPrecision.Int8 ? Port + 2 : Port;
        }
        public static string BaseUrlOf(SpeachesPrecision p) { return "http://127.0.0.1:" + PortOf(p).ToString(System.Globalization.CultureInfo.InvariantCulture) + "/v1"; }
        public static string ModelsUrlOf(SpeachesPrecision p) { return BaseUrlOf(p) + "/models"; }
        public static string ModelUrlOf(SpeachesPrecision p) { return BaseUrlOf(p) + "/models/" + ModelId; }
        /// <summary>외부 서버 목록에 들어갈 이름. float16은 기존 이름 그대로.</summary>
        public static string ServerNameOf(SpeachesPrecision p) { return p == SpeachesPrecision.Float16 ? ServerName : ServerName + " (" + ComputeTypeOf(p) + ")"; }
        /// <summary>선택 칸 글(메모리는 faster-whisper 공개 벤치마크 기준 추정).</summary>
        public static string PrecisionLabel(SpeachesPrecision p)
        {
            return p == SpeachesPrecision.Int8Float16 ? "int8_float16 — GPU 메모리 약 3GB(추정), 정확도 조금 낮을 수 있음"
                : p == SpeachesPrecision.Int8 ? "int8 — GPU 메모리 약 3GB(추정), 정확도 조금 낮을 수 있음"
                : "float16 (기본) — GPU 메모리 약 4.5GB(추정)";
        }

        /// <summary>실행 파일 이름(PATH에서 찾음).</summary>
        public static string Command(ContainerEngine engine) { return engine == ContainerEngine.Podman ? "podman" : "docker"; }
        /// <summary>화면에 보일 이름.</summary>
        public static string DisplayName(ContainerEngine engine) { return engine == ContainerEngine.Podman ? "Podman" : "Docker"; }

        /// <summary>
        /// 쓸 엔진: 엔진이 도는 쪽(Docker 먼저), 둘 다 꺼져 있으면 설치된 쪽(Docker 먼저), 둘 다 없으면 null.
        /// </summary>
        public static ContainerEngine? ChooseEngine(bool dockerInstalled, bool dockerRunning, bool podmanInstalled, bool podmanRunning)
        {
            if (dockerInstalled && dockerRunning) return ContainerEngine.Docker;
            if (podmanInstalled && podmanRunning) return ContainerEngine.Podman;
            if (dockerInstalled) return ContainerEngine.Docker;
            if (podmanInstalled) return ContainerEngine.Podman;
            return null;
        }

        /// <summary>
        /// 컨테이너가 없을 때 만들고 시작: GPU 전체, 다시 시작 정책, 127.0.0.1:8000, 모델 캐시 볼륨.
        /// GPU: Docker는 --gpus all, Podman은 CDI 장치(nvidia.com/gpu=all — podman machine 안에 CDI 명세가 있어야 함).
        /// </summary>
        /// <param name="proxyUrl">컨테이너 안에서 Hugging Face로 모델을 받을 때 쓸 프록시(<see cref="ContainerProxyUrl"/>). null이면 직접 연결.</param>
        public static string[] RunArguments(ContainerEngine engine = ContainerEngine.Docker, SpeachesPrecision precision = SpeachesPrecision.Float16, string proxyUrl = null)
        {
            string[] gpu = engine == ContainerEngine.Podman ? new[] { "--device", "nvidia.com/gpu=all" } : new[] { "--gpus", "all" };
            string compute = ComputeTypeOf(precision);
            // 컨테이너 안 포트는 늘 8000, 바깥(127.0.0.1) 포트만 형식마다 다르다
            return new[] { "run", "-d", "--name", ContainerNameOf(precision) }.Concat(gpu).Concat(new[]
            {
                "--restart", "unless-stopped",
                "-p", "127.0.0.1:" + PortOf(precision) + ":" + Port
            }).Concat(compute == null ? new string[0] : new[] { "-e", "WHISPER__COMPUTE_TYPE=" + compute })
            .Concat(proxyUrl == null ? new string[0] : new[] { "-e", "HTTP_PROXY=" + proxyUrl, "-e", "HTTPS_PROXY=" + proxyUrl, "-e", "NO_PROXY=localhost,127.0.0.1" }).Concat(new[]
            {
                "-v", Volume + ":/home/ubuntu/.cache/huggingface/hub",
                Image
            }).ToArray();
        }

        /// <summary>
        /// Windows 프록시 주소 → 컨테이너에 넣을 주소. 컨테이너 안의 127.0.0.1은 컨테이너 자신이라 이 PC를 가리키는 이름으로 바꾸고,
        /// 주소에 든 자격 증명은 넘기지 않는다(환경 변수는 docker inspect로 보임). null이면 null.
        /// </summary>
        public static string ContainerProxyUrl(Uri proxy, ContainerEngine engine)
        {
            if (proxy == null)
                return null;
            string host = proxy.IsLoopback ? (engine == ContainerEngine.Podman ? "host.containers.internal" : "host.docker.internal") : proxy.Host;
            return new UriBuilder(proxy.Scheme, host, proxy.Port).Uri.GetLeftPart(UriPartial.Authority);
        }

        public static string[] StartArguments(SpeachesPrecision precision = SpeachesPrecision.Float16) { return new[] { "start", ContainerNameOf(precision) }; }
        public static string[] StopArguments(SpeachesPrecision precision = SpeachesPrecision.Float16) { return new[] { "stop", ContainerNameOf(precision) }; }
        /// <summary>엔진이 도는지(실패하면 Docker Desktop이 꺼져 있거나 podman machine이 멈춰 있음).</summary>
        public static string[] InfoArguments(ContainerEngine engine = ContainerEngine.Docker)
        {
            return new[] { "info", "--format", engine == ContainerEngine.Podman ? "{{.Version.Version}}" : "{{.ServerVersion}}" };
        }
        /// <summary>컨테이너 상태: 한 줄 "이름|상태"(없으면 빈 출력).</summary>
        public static string[] PsArguments(SpeachesPrecision precision = SpeachesPrecision.Float16) { return new[] { "ps", "-a", "--filter", "name=^" + ContainerNameOf(precision) + "$", "--format", "{{.Names}}|{{.State}}" }; }
        public static string[] LogsArguments(int lines, SpeachesPrecision precision = SpeachesPrecision.Float16) { return new[] { "logs", "--tail", lines.ToString(System.Globalization.CultureInfo.InvariantCulture), ContainerNameOf(precision) }; }

        /// <summary>[설치·시작]이 할 명령: 컨테이너가 없으면 run, 있으면(멈춤) start, 이미 실행 중이면 null.</summary>
        public static string[] StartOrRunArguments(ContainerState state, ContainerEngine engine = ContainerEngine.Docker, SpeachesPrecision precision = SpeachesPrecision.Float16)
        {
            switch (state)
            {
                case ContainerState.Missing: return RunArguments(engine, precision);
                case ContainerState.Running: return null;
                default: return StartArguments(precision);
            }
        }

        /// <summary><see cref="PsArguments"/> 출력 → 상태.</summary>
        public static ContainerState ParsePs(string output, SpeachesPrecision precision = SpeachesPrecision.Float16)
        {
            string name = ContainerNameOf(precision);
            foreach (var line in (output ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                var p = line.Split('|');
                if (p.Length >= 2 && p[0] == name)
                {
                    string s = p[1].Trim().ToLowerInvariant();
                    return s == "running" ? ContainerState.Running
                        : s == "restarting" || s == "created" ? ContainerState.Starting
                        : ContainerState.Stopped;
                }
            }
            return ContainerState.Missing;
        }

        /// <summary>GET /v1/models 응답(JSON)에 그 모델이 있는가. 형식이 틀리면 false.</summary>
        public static bool ModelsContain(string json, string modelId)
        {
            if (string.IsNullOrWhiteSpace(json))
                return false;
            try
            {
                using (var doc = JsonDocument.Parse(json))
                {
                    if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                        return false;
                    return data.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var id)
                        && id.ValueKind == JsonValueKind.String && string.Equals(id.GetString(), modelId, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>외부 서버 목록에 이 서버(같은 주소·모델)가 이미 있는가. 주소는 <see cref="ApiEndpoint.Normalize"/>로 맞춰 비교한다.</summary>
        public static bool IsRegistered(IEnumerable<(string Url, string Model)> servers, SpeachesPrecision precision = SpeachesPrecision.Float16)
        {
            string mine = ApiEndpoint.Normalize(BaseUrlOf(precision), out _);
            return (servers ?? Enumerable.Empty<(string, string)>()).Any(s =>
            {
                string url = ApiEndpoint.Normalize(s.Url, out _);
                return url != null && string.Equals(url, mine, StringComparison.OrdinalIgnoreCase)
                    && string.Equals((s.Model ?? "").Trim(), ModelId, StringComparison.OrdinalIgnoreCase);
            });
        }

        /// <summary>로그 출력의 마지막 비어 있지 않은 줄(진행 표시용, 너무 길면 자름).</summary>
        public static string LastLine(string output, int max = 160)
        {
            string last = (output ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
            return last.Length > max ? last.Substring(0, max) + "…" : last;
        }
    }

    public enum ContainerState { Missing, Stopped, Starting, Running }

    public enum ContainerEngine { Docker, Podman }

    /// <summary>Speaches 계산 형식(컨테이너마다 하나).</summary>
    public enum SpeachesPrecision { Float16, Int8Float16, Int8 }
}
