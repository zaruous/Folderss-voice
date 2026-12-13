using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FolderssVoice.Core
{
    /// <summary>내려받는 모델 파일 하나. 주소는 저장소의 특정 커밋에 고정하고, 받은 파일은 크기와 SHA-256이 맞을 때만 쓴다.</summary>
    public sealed class ModelFile
    {
        public ModelFile(string name, string repo, string revision, string remotePath, long size, string sha256)
        {
            Name = name; Repo = repo; Revision = revision; RemotePath = remotePath; Size = size; Sha256 = sha256;
        }

        /// <summary>모델 폴더 안의 파일 이름.</summary>
        public string Name { get; }
        public string Repo { get; }
        public string Revision { get; }
        public string RemotePath { get; }
        public long Size { get; }
        public string Sha256 { get; }
        public string Url { get { return "https://" + ModelCatalog.Host + "/" + Repo + "/resolve/" + Revision + "/" + RemotePath; } }
    }

    /// <summary>인식 모델 한 벌(화면의 선택지).</summary>
    public sealed class AsrModel
    {
        public string Key { get; set; }
        public string DisplayName { get; set; }
        /// <summary>작업 프로세스 --asr 값.</summary>
        public string Kind { get; set; }
        /// <summary>--asr-model 에 넘길 파일(순서대로 ; 로 잇는다).</summary>
        public ModelFile[] Models { get; set; }
        public ModelFile Tokens { get; set; }
        /// <summary>이 PC에 있어야 하는 파일. 외부 서버(Kind "api")는 없다.</summary>
        public IEnumerable<ModelFile> Files { get { return Tokens == null ? Models : Models.Concat(new[] { Tokens }); } }
        /// <summary>외부 서버일 때: 요청 주소, 보낼 모델 이름, API 키.</summary>
        public string ApiUrl { get; set; }
        public string ApiModel { get; set; }
        public string ApiKey { get; set; }
        public bool IsApi { get { return Kind == "api"; } }
        public override string ToString() { return DisplayName; }
    }

    /// <summary>
    /// 자막 만들기에 필요한 모델 목록과 내려받기. 모두 이 PC에서만 돌고 음성을 밖으로 보내지 않는다.
    /// 내려받기는 사용자가 [모델 받기]를 누를 때만 한다(자동으로 받지 않음).
    /// </summary>
    public static class ModelCatalog
    {
        public const string Host = "huggingface.co";

        /// <summary>화자 구간 나누기(pyannote segmentation 3.0, MIT).</summary>
        public static readonly ModelFile Segmentation = new ModelFile("segmentation.onnx",
            "csukuangfj/sherpa-onnx-pyannote-segmentation-3-0", "9403a6902bb58e3d5ae8c7e77c3422de279db2e0", "model.onnx",
            5992913, "220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079");

        /// <summary>
        /// 화자 특징(3D-Speaker ERes2NetV2, Apache-2.0). 2026-12-13 줄 단위 묶기로 바꾸며 CAM++ zh-en에서 교체 —
        /// 다섯 모델(CAM++·WeSpeaker ResNet34/152·ERes2NetV2·TitaNet) 중 시험 대화·드라마 두 편을 모두 맞힌 문턱값 폭이 가장 넓었다(docs/design.md "줄 단위 화자 묶기").
        /// </summary>
        public static readonly ModelFile Embedding = new ModelFile("speaker-eres2netv2.onnx",
            "csukuangfj/speaker-embedding-models", "7829dca2f727a909e19d85983779c16db91a8f98", "3dspeaker_speech_eres2netv2_sv_zh-cn_16k-common.onnx",
            71441527, "eda0bf86422a9725a3523d5a1d3d75dedf340664e0ba65cfc1c7b2a78b6cf0b5");

        public static readonly AsrModel WhisperSmall = new AsrModel
        {
            Key = "whisper-small",
            DisplayName = "Whisper small (기본, 357MB)",
            Kind = "whisper",
            Models = new[]
            {
                new ModelFile("whisper-small-encoder.int8.onnx", "csukuangfj/sherpa-onnx-whisper-small", "8f3c18b358db4d1f2fc1eae49d75cd20989e4309", "small-encoder.int8.onnx",
                    112442483, "4cbe7b22fa9026b843b60a68640c747de05bafb1a11b57edc0e66c232d9f33a9"),
                new ModelFile("whisper-small-decoder.int8.onnx", "csukuangfj/sherpa-onnx-whisper-small", "8f3c18b358db4d1f2fc1eae49d75cd20989e4309", "small-decoder.int8.onnx",
                    262226114, "acad50b5c782696e91b55914cc5ab4f756f1532f76e22aa6fc615f39fb69a8ee")
            },
            Tokens = new ModelFile("whisper-small-tokens.txt", "csukuangfj/sherpa-onnx-whisper-small", "8f3c18b358db4d1f2fc1eae49d75cd20989e4309", "small-tokens.txt",
                816730, "b34b360dbb493e781e479794586d661700670d65564001f23024971d1f2fa126")
        };

        private const string WhisperLargeRepo = "csukuangfj/sherpa-onnx-whisper-large-v3";
        private const string WhisperLargeRevision = "2a6507094dd6020d939d78e3f1834a1d06267fca";

        /// <summary>
        /// Whisper large-v3 int8(MIT) — 이 PC CPU로 도는 가장 정확한 모델. 1.7GB이고 CPU라 느려 [자막 만들기]에만 두고 실시간 보정 목록에는 넣지 않는다.
        /// GPU로 빠르게 돌리려면 [설치] 탭의 "이 PC 서버 (Docker · GPU)"(Speaches, faster-whisper large-v3)를 쓴다. 토큰 파일은 Whisper small과 내용이 같다(SHA-256 같음).
        /// </summary>
        public static readonly AsrModel WhisperLargeV3 = new AsrModel
        {
            Key = "whisper-large-v3",
            DisplayName = "Whisper large-v3 (정확, 1.7GB · CPU라 느림)",
            Kind = "whisper",
            Models = new[]
            {
                new ModelFile("whisper-large-v3-encoder.int8.onnx", WhisperLargeRepo, WhisperLargeRevision, "large-v3-encoder.int8.onnx",
                    766671985, "d531cf17248acc43e8c09b472a0877055e770877857a5332fc1304b36534ec85"),
                new ModelFile("whisper-large-v3-decoder.int8.onnx", WhisperLargeRepo, WhisperLargeRevision, "large-v3-decoder.int8.onnx",
                    1008265203, "ebc6bfd88e162a46cb3edee8a7e727e1dcbc65cabecb19e2573695e4d495e1af")
            },
            Tokens = new ModelFile("whisper-large-v3-tokens.txt", WhisperLargeRepo, WhisperLargeRevision, "large-v3-tokens.txt",
                816730, "b34b360dbb493e781e479794586d661700670d65564001f23024971d1f2fa126")
        };

        private const string KoreanStreamingRepo = "k2-fsa/sherpa-onnx-streaming-zipformer-korean-2024-06-16";
        private const string KoreanStreamingRevision = "84fd200583460a3adb7f68b8dd6a740359a775ff";

        /// <summary>
        /// 받아쓰기 탭 "이 PC" 엔진: 한국어 스트리밍 Zipformer 트랜스듀서(KsponSpeech 학습, Apache-2.0, 약 142MB).
        /// 말하는 중에 글이 나오는 진짜 스트리밍 모델이다. 인코더·조이너는 int8, 디코더는 작아서 원본(int8은 정확도가 떨어지기 쉬움).
        /// 순서: 인코더, 디코더, 조이너, 토큰.
        /// </summary>
        public static readonly ModelFile[] KoreanStreaming =
        {
            new ModelFile("ko-streaming-encoder.int8.onnx", KoreanStreamingRepo, KoreanStreamingRevision, "encoder-epoch-99-avg-1.int8.onnx",
                126968852, "8d0b1aa24fbedd4e3948564ab7facd151b8ce9b0c48fc987c541de2de3af5697"),
            new ModelFile("ko-streaming-decoder.onnx", KoreanStreamingRepo, KoreanStreamingRevision, "decoder-epoch-99-avg-1.onnx",
                11309084, "b29cfb4575141e50a30a22b2c4579934f3d4f45b83c9c8c08c3aef5a3fa7abfc"),
            new ModelFile("ko-streaming-joiner.int8.onnx", KoreanStreamingRepo, KoreanStreamingRevision, "joiner-epoch-99-avg-1.int8.onnx",
                2581421, "128b80a66a1f718488af8560f9d15895109b99ff3e573f0a0130e03774ef1ced"),
            new ModelFile("ko-streaming-tokens.txt", KoreanStreamingRepo, KoreanStreamingRevision, "tokens.txt",
                60246, "016bdf0965029263b7ad01b742366ee542ef0bef38261510e8176ff6f2e9e668")
        };

        /// <summary>
        /// 자막 만들기에서도 한국어 스트리밍 모델을 쓸 수 있게(받아쓰기 탭과 같은 파일). 작업 프로세스가 줄마다 스트림 하나로 끝까지 넣고 결과를 읽는다.
        /// 한국어 전용이고 문장부호를 붙인다. 필드 초기화 순서 때문에 <see cref="KoreanStreaming"/> 뒤에 둔다.
        /// </summary>
        public static readonly AsrModel KoreanStreamingAsr = new AsrModel
        {
            Key = "ko-streaming",
            DisplayName = "한국어 스트리밍 Zipformer (한국어 전용, 142MB)",
            Kind = "zipformer-ko",
            Models = new[] { KoreanStreaming[0], KoreanStreaming[1], KoreanStreaming[2] },
            Tokens = KoreanStreaming[3]
        };

        /// <summary>
        /// 기본은 Whisper small(맨 앞 — 저장된 선택이 목록에 없으면 이것). SenseVoice는 2026-12-13 사용자 요청으로 뺐다
        /// (안 쓰고 모델 라이선스가 FunASR 자체 약관이라 "라이선스 확인 필요" 표시가 거슬림 — 저장값 sensevoice는 기본 모델로 읽힌다).
        /// </summary>
        public static readonly AsrModel[] AsrModels = { WhisperSmall, WhisperLargeV3, KoreanStreamingAsr };

        /// <summary>실시간 보정 모델 키(설정 liveCaption.refine): none 또는 whisper-small. 그 밖의 값(예전 sensevoice 포함)·빈 값은 whisper-small.</summary>
        public const string RefineNone = "none";

        public static string NormalizeRefineKey(string raw)
        {
            string r = (raw ?? "").Trim();
            return r == RefineNone ? RefineNone : WhisperSmall.Key;
        }

        public const string ApiKeyName = "api";

        /// <summary>외부 인식 서버 선택 항목. 화자 분리 모델만 이 PC에 필요하다.</summary>
        public static AsrModel Api(string id, string displayName, string url, string model, string apiKey)
        {
            return new AsrModel
            {
                Key = ApiKeyName + ":" + id,
                DisplayName = "서버: " + displayName + " (녹음 전송)",
                Kind = "api",
                Models = new ModelFile[0],
                ApiUrl = url,
                ApiModel = string.IsNullOrWhiteSpace(model) ? "whisper-1" : model.Trim(),
                ApiKey = apiKey
            };
        }

        public static AsrModel FindAsr(string key)
        {
            return AsrModels.FirstOrDefault(m => m.Key == key) ?? WhisperSmall;
        }

        /// <summary>자막 만들기 한 번에 필요한 파일 전부.</summary>
        public static List<ModelFile> Required(AsrModel asr)
        {
            return new[] { Segmentation, Embedding }.Concat(asr.Files).ToList();
        }

        /// <summary>폴더에 없거나 크기가 다른 파일(빠른 확인 — SHA-256은 받을 때 확인한다).</summary>
        public static List<ModelFile> Missing(string folder, IEnumerable<ModelFile> files)
        {
            return files.Where(f =>
            {
                var info = new FileInfo(Path.Combine(folder, f.Name));
                return !info.Exists || info.Length != f.Size;
            }).ToList();
        }

        public static string Sha256Of(string path)
        {
            using (var sha = SHA256.Create())
            using (var s = File.OpenRead(path))
                return Convert.ToHexString(sha.ComputeHash(s)).ToLowerInvariant();
        }

        /// <summary>
        /// 파일들을 받아 폴더에 둔다. 임시 이름으로 받고 크기·SHA-256이 맞을 때만 제 이름으로 바꾼다(틀리면 지우고 예외).
        /// <paramref name="progress"/>: (받은 바이트, 전체 바이트, 지금 받는 파일 이름).
        /// </summary>
        public static async Task DownloadAsync(HttpClient http, string folder, IReadOnlyList<ModelFile> files, Action<long, long, string> progress, CancellationToken cancel)
        {
            Directory.CreateDirectory(folder);
            long total = files.Sum(f => f.Size), done = 0;
            var buffer = new byte[1 << 16];
            foreach (var file in files)
            {
                string target = Path.Combine(folder, file.Name), temp = target + ".part";
                try
                {
                    using (var response = await http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        using (var input = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false))
                        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            long got = 0;
                            int n;
                            while ((n = await input.ReadAsync(buffer, 0, buffer.Length, cancel).ConfigureAwait(false)) > 0)
                            {
                                got += n;
                                if (got > file.Size)
                                    throw new InvalidDataException(file.Name + ": 받은 크기가 예상보다 큽니다.");
                                await output.WriteAsync(buffer, 0, n, cancel).ConfigureAwait(false);
                                progress?.Invoke(done + got, total, file.Name);
                            }
                        }
                    }
                    Verify(temp, file);
                    File.Move(temp, target, true);
                    done += file.Size;
                }
                catch
                {
                    try { File.Delete(temp); } catch (IOException) { }
                    throw;
                }
            }
        }

        /// <summary>크기와 SHA-256이 목록과 같은지. 다르면 예외.</summary>
        public static void Verify(string path, ModelFile file)
        {
            long length = new FileInfo(path).Length;
            if (length != file.Size)
                throw new InvalidDataException(file.Name + ": 크기가 다릅니다(" + length + " / " + file.Size + ").");
            if (!string.Equals(Sha256Of(path), file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(file.Name + ": SHA-256이 다릅니다. 파일이 바뀌었거나 손상됐습니다.");
        }
    }
}
