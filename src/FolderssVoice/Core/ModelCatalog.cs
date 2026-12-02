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

        /// <summary>화자 특징(3D-Speaker CAM++ zh-en, Apache-2.0). 시험한 세 모델 중 사람 수를 가장 잘 맞혔다(docs/design.md).</summary>
        public static readonly ModelFile Embedding = new ModelFile("speaker-campplus.onnx",
            "csukuangfj/speaker-embedding-models", "a8055d6daef723a6a4ecf4de233708575bf4994f", "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx",
            28281165, "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b");

        public static readonly AsrModel SenseVoice = new AsrModel
        {
            Key = "sensevoice",
            DisplayName = "SenseVoice (빠르고 정확, 228MB · 라이선스 확인 필요)",
            Kind = "sensevoice",
            Models = new[]
            {
                new ModelFile("sense-voice.int8.onnx", "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17", "2365baeacb507f821a0c8120fcee3d484dba7a07", "model.int8.onnx",
                    239233841, "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51")
            },
            Tokens = new ModelFile("sense-voice-tokens.txt", "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17", "2365baeacb507f821a0c8120fcee3d484dba7a07", "tokens.txt",
                315894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc")
        };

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

        /// <summary>
        /// 기본은 Whisper small(허용적 라이선스). SenseVoice는 시험에서 더 빠르고 정확했지만 모델 라이선스가
        /// FunASR 자체 약관(MODEL_LICENSE)이라 쓰기 전에 사용 조건을 확인해야 한다(docs/design.md).
        /// </summary>
        public static readonly AsrModel[] AsrModels = { WhisperSmall, SenseVoice };

        public const string ApiKeyName = "api";

        /// <summary>외부 인식 서버 선택 항목. 화자 분리 모델만 이 PC에 필요하다.</summary>
        public static AsrModel Api(string displayName, string url, string model, string apiKey)
        {
            return new AsrModel
            {
                Key = ApiKeyName,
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
