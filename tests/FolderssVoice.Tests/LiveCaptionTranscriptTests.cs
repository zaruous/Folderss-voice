using System;
using System.Linq;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    /// <summary>녹음 옆 .live.txt → 녹음 파일 탭의 자막 표(화자 하나, 저장하지 않음).</summary>
    public class LiveCaptionTranscriptTests
    {
        [Fact]
        public void FormatThenParse_RoundTrips_InRecordingOrder()
        {
            var lines = new[]
            {
                new LiveCaption { Time = DateTime.Now, RecordingSeconds = 65.37, Text = "둘째 줄" },
                new LiveCaption { Time = DateTime.Now, RecordingSeconds = 1.2, Text = "첫 줄" },
                new LiveCaption { Time = DateTime.Now, RecordingSeconds = null, Text = "녹음 전에 한 말" },        // 녹음 시각 없음 → 파일에 안 들어감
            };
            var parsed = LiveCaptionText.Parse("﻿" + LiveCaptionText.Format(lines) + "이상한 줄\r\n");
            Assert.Equal(2, parsed.Count);
            Assert.Equal("첫 줄", parsed[0].Text);
            Assert.Equal(1.2, parsed[0].Seconds, 1);
            Assert.Equal("둘째 줄", parsed[1].Text);
            Assert.Equal(65.3, parsed[1].Seconds, 1);       // 0.1초 단위로 저장
        }

        [Fact]
        public void ToTranscript_OneSpeaker_EndsAtNextLine_LastAtDuration()
        {
            var t = LiveCaptionText.ToTranscript(new[] { (1.0, "가"), (4.5, "나") }, duration: 7);
            Assert.Single(t.Speakers);
            Assert.Equal("실시간 자막", t.Speakers[0].Name);
            Assert.Equal(new[] { "가", "나" }, t.Lines.Select(l => l.Text));
            Assert.All(t.Lines, l => Assert.Equal("live", l.Speaker));
            Assert.Equal(4.5, t.Lines[0].End);
            Assert.Equal(7, t.Lines[1].End);
            Assert.Equal(14.5, LiveCaptionText.ToTranscript(new[] { (4.5, "나") }, duration: 100).Lines[0].End);   // 마지막 줄은 최대 +10초
        }
    }
}
