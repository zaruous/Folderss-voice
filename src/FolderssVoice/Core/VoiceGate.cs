namespace FolderssVoice.Core
{
    /// <summary>
    /// 녹음기 "소리 크기" 줄의 말소리(초록) 판정. 한 칸(FFT 프레임, 약 24ms)이 들어올 때 한 번만 정하고 그 칸의 색은 바꾸지 않는다.
    /// 예전에는 화면을 그릴 때마다 10초 전체의 배경 기준을 다시 계산해 지나간 칸까지 다시 칠했고, 칸마다 따로 판정해
    /// 음절 사이 짧은 틈·기준선 근처에서 초록이 깜빡였다(2026-12-13 사용자 지적).
    /// 켜기: 배경보다 <see cref="OnAboveFloorDb"/> 크고 <see cref="MinDb"/>를 넘음. 끄기: 배경보다 <see cref="OffAboveFloorDb"/> 아래로
    /// 내려가거나 <see cref="MinDb"/> 아래 — 그 뒤에도 <see cref="HangFrames"/>칸(약 0.2초)은 초록을 유지한다.
    /// </summary>
    public sealed class VoiceGate
    {
        public const float MinDb = -50;
        public const float OnAboveFloorDb = 10;
        public const float OffAboveFloorDb = 7;
        public const int HangFrames = 8;

        private bool _on;
        private int _hang;

        /// <summary>새 칸의 RMS(dB)와 그때의 배경 크기(dB)로 이 칸이 말소리인지 정한다.</summary>
        public bool Step(float rmsDb, float floorDb)
        {
            bool loud = _on
                ? rmsDb > MinDb && rmsDb > floorDb + OffAboveFloorDb
                : rmsDb > MinDb && rmsDb > floorDb + OnAboveFloorDb;
            if (loud)
            {
                _on = true;
                _hang = HangFrames;
                return true;
            }
            _on = false;
            if (_hang > 0)
            {
                _hang--;
                return true;
            }
            return false;
        }

        public void Reset()
        {
            _on = false;
            _hang = 0;
        }
    }
}
