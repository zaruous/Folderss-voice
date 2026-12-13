using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace FolderssVoice.Core
{
    /// <summary>
    /// "이 PC 서버 (Docker · GPU)": Speaches(faster-whisper, OpenAI 호환) 컨테이너로 Whisper large-v3를 GPU에서 돌린다.
    /// 여기는 docker 명령 인수·상태 해석·등록 여부 판단만(단위 시험). 실행은 Platform/DockerCli, 화면은 설정 > 녹음기 > [설치].
    /// 컨테이너·이미지를 지우는 명령은 일부러 두지 않는다(실수로 받은 모델·설정을 지우지 않게).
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

        /// <summary>컨테이너가 없을 때 만들고 시작: GPU 전체, 다시 시작 정책, 127.0.0.1:8000, 모델 캐시 볼륨.</summary>
        public static string[] RunArguments()
        {
            return new[]
            {
                "run", "-d", "--name", ContainerName, "--gpus", "all", "--restart", "unless-stopped",
                "-p", "127.0.0.1:" + Port + ":" + Port,
                "-v", Volume + ":/home/ubuntu/.cache/huggingface/hub",
                Image
            };
        }

        public static string[] StartArguments() { return new[] { "start", ContainerName }; }
        public static string[] StopArguments() { return new[] { "stop", ContainerName }; }
        /// <summary>엔진이 도는지(실패하면 Docker Desktop이 꺼져 있음).</summary>
        public static string[] InfoArguments() { return new[] { "info", "--format", "{{.ServerVersion}}" }; }
        /// <summary>컨테이너 상태: 한 줄 "이름|상태"(없으면 빈 출력).</summary>
        public static string[] PsArguments() { return new[] { "ps", "-a", "--filter", "name=^" + ContainerName + "$", "--format", "{{.Names}}|{{.State}}" }; }
        public static string[] LogsArguments(int lines) { return new[] { "logs", "--tail", lines.ToString(System.Globalization.CultureInfo.InvariantCulture), ContainerName }; }

        /// <summary>[설치·시작]이 할 명령: 컨테이너가 없으면 run, 있으면(멈춤) start, 이미 실행 중이면 null.</summary>
        public static string[] StartOrRunArguments(ContainerState state)
        {
            switch (state)
            {
                case ContainerState.Missing: return RunArguments();
                case ContainerState.Running: return null;
                default: return StartArguments();
            }
        }

        /// <summary><see cref="PsArguments"/> 출력 → 상태.</summary>
        public static ContainerState ParsePs(string output)
        {
            foreach (var line in (output ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                var p = line.Split('|');
                if (p.Length >= 2 && p[0] == ContainerName)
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
        public static bool IsRegistered(IEnumerable<(string Url, string Model)> servers)
        {
            string mine = ApiEndpoint.Normalize(BaseUrl, out _);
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
}
