using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    public class VoiceGateTests
    {
        private const float Floor = -55;

        [Fact]
        public void TurnsOn_AboveFloorPlusTen()
        {
            var g = new VoiceGate();
            Assert.False(g.Step(Floor + 9, Floor));
            Assert.True(g.Step(Floor + 11, Floor));
        }

        [Fact]
        public void StaysOn_BetweenOffAndOnThresholds()
        {
            var g = new VoiceGate();
            Assert.True(g.Step(Floor + 12, Floor));
            for (int i = 0; i < 30; i++)
                Assert.True(g.Step(Floor + 8, Floor));     // 7~10dB 사이 — 켜진 채
        }

        [Fact]
        public void ShortGap_KeepsGreen_ThenTurnsOffAfterHang()
        {
            var g = new VoiceGate();
            Assert.True(g.Step(-30, Floor));
            for (int i = 0; i < VoiceGate.HangFrames; i++)
                Assert.True(g.Step(Floor, Floor));          // 음절 사이 틈 — 유지
            Assert.False(g.Step(Floor, Floor));
        }

        [Fact]
        public void QuietBelowMinDb_NeverGreen()
        {
            var g = new VoiceGate();
            for (int i = 0; i < 10; i++)
                Assert.False(g.Step(-52, -70));             // 배경보다 크지만 -50dB 아래
        }

        [Fact]
        public void FlickeringInput_StaysOn()
        {
            var g = new VoiceGate();
            for (int i = 0; i < 40; i++)                     // 기준선 근처에서 오르내림 — 깜빡이지 않음
                Assert.True(g.Step(i % 2 == 0 ? Floor + 11 : Floor + 6, Floor));
        }
    }
}
