using System.Collections.Generic;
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
}
