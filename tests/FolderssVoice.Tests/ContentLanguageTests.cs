using System;
using System.Collections.Generic;
using System.Linq;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    /// <summary>콘텐츠 언어 설정(설정 > 녹음기 > [언어]) 읽기와 엔진별 표기 변환.</summary>
    public class ContentLanguageTests
    {
        [Theory]
        [InlineData(null, "ko")]
        [InlineData("", "ko")]
        [InlineData("  ", "ko")]
        [InlineData("fr", "ko")]        // 목록 밖 값은 기본(한국어)
        [InlineData("EN", "en")]
        [InlineData(" ja ", "ja")]
        [InlineData("zh", "zh")]
        [InlineData("auto", "auto")]
        public void Normalize_DefaultsToKorean(string raw, string expected)
        {
            Assert.Equal(expected, ContentLanguage.Normalize(raw));
        }

        [Fact]
        public void Get_ReadsSettingKey_AndSurvivesErrors()
        {
            var settings = new Dictionary<string, string> { [ContentLanguage.SettingKey] = "en" };
            Assert.Equal("en", ContentLanguage.Get(k => settings.TryGetValue(k, out var v) ? v : null));
            Assert.Equal("ko", ContentLanguage.Get(k => null));
            Assert.Equal("ko", ContentLanguage.Get(null));
            Assert.Equal("ko", ContentLanguage.Get(k => throw new InvalidOperationException()));
            Assert.Equal("content.language", ContentLanguage.SettingKey);
        }

        [Fact]
        public void Choices_KoreanFirst_AndLabels()
        {
            Assert.Equal(new[] { "ko", "en", "ja", "zh", "auto" }, ContentLanguage.Choices.Select(c => c.Code));
            Assert.Equal("한국어", ContentLanguage.Label("ko"));
            Assert.Equal("영어", ContentLanguage.Label("en"));
            Assert.Equal("자동 감지", ContentLanguage.Label("auto"));
            Assert.Equal("한국어", ContentLanguage.Label(null));
        }

        [Fact]
        public void AutoDetect_ConvertsPerEngine()
        {
            // 서버(OpenAI 호환)·Whisper: 빈 값 = 언어를 빼고 감지
            Assert.Equal("", ContentLanguage.ForServer("auto"));
            Assert.Equal("", ContentLanguage.ForWhisper("auto"));
            foreach (var code in new[] { "ko", "en", "ja", "zh" })
            {
                Assert.Equal(code, ContentLanguage.ForServer(code));
                Assert.Equal(code, ContentLanguage.ForWhisper(code));
            }
            // 값이 없으면 예전처럼 한국어, 목록 밖 코드(작업 프로세스에 직접 준 --lang)는 그대로
            Assert.Equal("ko", ContentLanguage.ForWhisper(null));
            Assert.Equal("ko", ContentLanguage.ForServer(""));
            Assert.Equal("fr", ContentLanguage.ForWhisper("fr"));
        }

        [Fact]
        public void IsKoreanArgument_EmptyIsKorean_UnknownIsNot()
        {
            Assert.True(ContentLanguage.IsKoreanArgument(null));
            Assert.True(ContentLanguage.IsKoreanArgument(" KO "));
            Assert.False(ContentLanguage.IsKoreanArgument("en"));
            Assert.False(ContentLanguage.IsKoreanArgument("auto"));
            Assert.False(ContentLanguage.IsKoreanArgument("fr"));
        }

        [Fact]
        public void IsKorean_OnlyForKorean()
        {
            Assert.True(ContentLanguage.IsKorean("ko"));
            Assert.True(ContentLanguage.IsKorean(null));
            Assert.False(ContentLanguage.IsKorean("en"));
            Assert.False(ContentLanguage.IsKorean("auto"));
        }
    }
}
