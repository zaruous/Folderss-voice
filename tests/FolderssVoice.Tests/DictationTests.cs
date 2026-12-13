using System.Collections.Generic;
using System.IO;
using System.Linq;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    public sealed class DictationProtocolTests
    {
        [Fact]
        public void Final_RoundTrip_KeepsKoreanReadable()
        {
            var line = new DictationMessage { Type = DictationMessage.Final, Text = "오늘 회의는 \"배포\" 일정부터" }.ToLine();
            Assert.DoesNotContain("\n", line);                  // 한 줄에 하나
            Assert.Contains("오늘 회의는", line);                  // 한글을 \uXXXX로 쓰지 않는다
            var m = DictationMessage.Parse(line);
            Assert.Equal(DictationMessage.Final, m.Type);
            Assert.Equal("오늘 회의는 \"배포\" 일정부터", m.Text);
            Assert.False(m.Fatal);
        }

        [Fact]
        public void Languages_RoundTrip()
        {
            var line = new DictationMessage
            {
                Type = DictationMessage.Languages,
                System = "en-US",
                Items = new List<DictationLanguage> { new DictationLanguage { Tag = "en-US", Name = "English (United States)" }, new DictationLanguage { Tag = "ko-KR", Name = "한국어" } }
            }.ToLine();
            var m = DictationMessage.Parse(line);
            Assert.Equal("en-US", m.System);
            Assert.Equal(new[] { "en-US", "ko-KR" }, m.Items.ConvertAll(l => l.Tag));
            Assert.Equal("한국어 (ko-KR)", m.Items[1].ToString());
        }

        [Fact]
        public void Error_RoundTrip()
        {
            var m = DictationMessage.Parse(DictationMessage.MakeError(DictationMessage.CodePrivacy, "온라인 음성 인식을 켜세요", true).ToLine());
            Assert.Equal(DictationMessage.Error, m.Type);
            Assert.Equal(DictationMessage.CodePrivacy, m.Code);
            Assert.True(m.Fatal);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("Unhandled exception. System.Exception")]   // 런타임이 쓴 다른 출력
        [InlineData("{ broken json")]
        [InlineData("{\"text\":\"type 없음\"}")]
        public void Parse_IgnoresNonMessages(string line)
        {
            Assert.Null(DictationMessage.Parse(line));
        }
    }

    public sealed class LiveRefineProtocolTests
    {
        [Fact]
        public void FinalAndRevise_CarryId()
        {
            var f = DictationMessage.Parse(new DictationMessage { Type = DictationMessage.Final, Id = 3, Text = "회의실 예약", Start = 1.5, End = 3.2 }.ToLine());
            Assert.Equal(3, f.Id);
            Assert.Equal(3.2, f.End);
            var r = DictationMessage.Parse("{\"type\":\"revise\",\"id\":3,\"text\":\"회의실 예약이\"}");
            Assert.Equal(DictationMessage.Revise, r.Type);
            Assert.Equal(3, r.Id);
            Assert.Equal("회의실 예약이", r.Text);
            Assert.DoesNotContain("\"id\"", new DictationMessage { Type = DictationMessage.Partial, Text = "회의" }.ToLine());   // 다른 메시지에는 없음
        }
    }

    public sealed class DictationTextTests
    {
        [Theory]
        [InlineData("", "")]
        [InlineData(null, "")]
        [InlineData("첫 문장", "\r\n")]
        [InlineData("첫 문장\r\n", "")]
        [InlineData("첫 문장\n", "")]
        public void Separator_NewLineBetweenResults(string existing, string expected)
        {
            Assert.Equal(expected, DictationText.Separator(existing));
        }

        private static List<DictationLanguage> Langs(params string[] tags)
        {
            return new List<DictationLanguage>(System.Array.ConvertAll(tags, t => new DictationLanguage { Tag = t }));
        }

        [Fact]
        public void ChooseLanguage_SavedThenKoreanThenSystemThenFirst()
        {
            Assert.Equal("ja-JP", DictationText.ChooseLanguage("ja-JP", Langs("en-US", "ja-JP", "ko-KR"), "en-US"));   // 저장값
            Assert.Equal("ko-KR", DictationText.ChooseLanguage("fr-FR", Langs("en-US", "ko-KR"), "en-US"));          // 저장값이 없어짐 → 한국어
            Assert.Equal("KO-kr", DictationText.ChooseLanguage(null, Langs("en-US", "KO-kr"), "en-US"));            // 대소문자 무시, 목록의 표기 그대로
            Assert.Equal("en-US", DictationText.ChooseLanguage(null, Langs("en-GB", "en-US"), "en-US"));             // 한국어 없음 → 시스템 음성 언어
            Assert.Equal("en-GB", DictationText.ChooseLanguage(null, Langs("en-GB"), "ko-KR"));                      // 없으면 첫째
            Assert.Null(DictationText.ChooseLanguage("ko-KR", Langs(), "ko-KR"));                                    // 설치된 언어 없음
            Assert.Null(DictationText.ChooseLanguage(null, null, null));
        }
    }
    public sealed class LocalDictationModelTests
    {
        /// <summary>이 PC 받아쓰기 모델: 인코더·디코더·조이너·토큰 순, 같은 모델 폴더의 다른 파일과 이름이 겹치지 않고, 커밋 고정·SHA-256이 있다.</summary>
        [Fact]
        public void KoreanStreaming_FilesAreDistinctAndPinned()
        {
            var files = ModelCatalog.KoreanStreaming;
            Assert.Equal(4, files.Length);
            Assert.Contains("encoder", files[0].Name);
            Assert.Contains("decoder", files[1].Name);
            Assert.Contains("joiner", files[2].Name);
            Assert.Contains("tokens", files[3].Name);
            Assert.Equal(files, ModelCatalog.KoreanStreamingAsr.Files);       // 자막 만들기도 같은 파일을 쓴다(따로 받지 않게)
            Assert.Contains(ModelCatalog.KoreanStreamingAsr, ModelCatalog.AsrModels);
            var others = ModelCatalog.AsrModels.Where(m => m != ModelCatalog.KoreanStreamingAsr).SelectMany(m => m.Files).Concat(new[] { ModelCatalog.Segmentation, ModelCatalog.Embedding }).Select(f => f.Name);
            Assert.Empty(files.Select(f => f.Name).Intersect(others));
            Assert.Equal(files.Length, files.Select(f => f.Name).Distinct().Count());
            foreach (var f in files)
            {
                Assert.Equal(40, f.Revision.Length);
                Assert.Matches("^[0-9a-f]{64}$", f.Sha256);
                Assert.True(f.Size > 0);
                Assert.StartsWith("https://huggingface.co/k2-fsa/", f.Url);
            }
        }

        [Fact]
        public void Missing_ListsAllUntilSizesMatch()
        {
            string folder = Path.Combine(Path.GetTempPath(), "fv-model-" + System.Guid.NewGuid().ToString("N"));
            try
            {
                Assert.Equal(4, ModelCatalog.Missing(folder, ModelCatalog.KoreanStreaming).Count);
                Directory.CreateDirectory(folder);
                var tokens = ModelCatalog.KoreanStreaming[3];
                File.WriteAllBytes(Path.Combine(folder, tokens.Name), new byte[tokens.Size]);
                Assert.DoesNotContain(tokens, ModelCatalog.Missing(folder, ModelCatalog.KoreanStreaming));
                File.WriteAllBytes(Path.Combine(folder, tokens.Name), new byte[10]);     // 받다 만 파일
                Assert.Contains(tokens, ModelCatalog.Missing(folder, ModelCatalog.KoreanStreaming));
            }
            finally
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
        }
    }
}
