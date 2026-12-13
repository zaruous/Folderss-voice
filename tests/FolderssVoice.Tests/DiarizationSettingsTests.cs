using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    /// <summary>화자 분리 설정(설정 > 녹음기 > [화자 분리]) 읽기·범위 제한과 작업 프로세스 인수.</summary>
    public class DiarizationSettingsTests
    {
        [Theory]
        [InlineData(null, 0.6f)]
        [InlineData("", 0.6f)]
        [InlineData("abc", 0.6f)]
        [InlineData("NaN", 0.6f)]
        [InlineData("0.5", 0.5f)]
        [InlineData(" 0.40 ", 0.4f)]
        [InlineData("0.1", 0.3f)]       // 범위 밖은 끝값
        [InlineData("2", 0.9f)]
        [InlineData("0.52", 0.5f)]      // 0.05 간격에 맞춤
        [InlineData("0.58", 0.6f)]
        public void ParseThreshold_DefaultsAndClamps(string raw, float expected)
        {
            Assert.Equal(expected, DiarizationSettings.ParseThreshold(raw), 3);
        }

        [Fact]
        public void Threshold_ReadsKey_AndSurvivesErrors()
        {
            var settings = new Dictionary<string, string> { [DiarizationSettings.ThresholdKey] = "0.45" };
            Assert.Equal(0.45f, DiarizationSettings.Threshold(k => settings.TryGetValue(k, out var v) ? v : null), 3);
            Assert.Equal(DiarizationSettings.DefaultThreshold, DiarizationSettings.Threshold(k => throw new InvalidOperationException()));
            Assert.Equal(DiarizationSettings.DefaultThreshold, DiarizationSettings.Threshold(null));
        }

        [Fact]
        public void Format_IsInvariant_EvenUnderCommaCulture()
        {
            var before = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
                Assert.Equal("0.65", DiarizationSettings.Format(0.65f));
                Assert.Equal(0.35f, DiarizationSettings.ParseThreshold("0.35"), 3);
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = before;
            }
        }

        [Theory]
        [InlineData(null, 0)]
        [InlineData("x", 0)]
        [InlineData("-1", 0)]
        [InlineData("9", 0)]
        [InlineData("2", 2)]
        [InlineData("8", 8)]
        public void ParseSpeakerCount_AutoWhenInvalid(string raw, int expected)
        {
            Assert.Equal(expected, DiarizationSettings.ParseSpeakerCount(raw));
        }

        [Fact]
        public void SpeakerCountKey_IsSharedWithMakeTab()
        {
            Assert.Equal("speakerCount", DiarizationSettings.SpeakerCountKey);
        }

        [Fact]
        public void WorkerArguments_IncludeSpeakersAndThreshold()
        {
            var args = DiarizationSettings.WorkerArguments(0, 0.5f).ToList();
            Assert.Equal(new[] { "--speakers", "0", "--threshold", "0.50" }, args);
            Assert.Equal(new[] { "--speakers", "2", "--threshold", "0.90" }, DiarizationSettings.WorkerArguments(2, 5f));
            Assert.Equal("0.60", DiarizationSettings.WorkerArguments(0, float.NaN).Last());
        }

        /// <summary>앱 쪽 기본값과 작업 프로세스(Worker Program.cs)의 DefaultThreshold가 어긋나지 않게.</summary>
        [Fact]
        public void DefaultThreshold_MatchesWorker()
        {
            string dir = AppContext.BaseDirectory;
            string program = null;
            while (dir != null && program == null)
            {
                string candidate = Path.Combine(dir, "src", "FolderssVoice.Worker", "Program.cs");
                if (File.Exists(candidate))
                    program = candidate;
                dir = Path.GetDirectoryName(dir);
            }
            Assert.True(program != null, "Worker Program.cs를 찾지 못했습니다.");
            var m = Regex.Match(File.ReadAllText(program), @"DefaultThreshold\s*=\s*([0-9.]+)f");
            Assert.True(m.Success, "Worker의 DefaultThreshold 상수를 찾지 못했습니다.");
            Assert.Equal(DiarizationSettings.DefaultThreshold, float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        }
    }
}
