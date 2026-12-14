using System;
using NAudio.CoreAudioApi;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// 마이크 장치의 Windows 입력 볼륨(소리 설정 &gt; 입력 &gt; 볼륨과 같은 값 — 다른 앱에도 적용된다).
    /// 장치 앞단에서 키우므로 녹음 게인(디지털)보다 먼저 쓴다. <see cref="Changed"/>는 Windows 알림 스레드에서 온다.
    /// </summary>
    public sealed class MicVolume : IDisposable
    {
        private readonly MMDevice _device;
        private readonly AudioEndpointVolume _volume;
        private bool _disposed;

        public MicVolume(string deviceId)
        {
            using (var enumerator = new MMDeviceEnumerator())
                _device = string.IsNullOrEmpty(deviceId)
                    ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
                    : enumerator.GetDevice(deviceId);
            _volume = _device.AudioEndpointVolume;
            MinDb = _volume.VolumeRange.MinDecibels;
            MaxDb = _volume.VolumeRange.MaxDecibels;
            _volume.OnVolumeNotification += OnNotify;
        }

        public float MinDb { get; }
        public float MaxDb { get; }

        /// <summary>0~1(Windows 화면의 0~100%).</summary>
        public float Scalar
        {
            get { return _volume.MasterVolumeLevelScalar; }
            set { _volume.MasterVolumeLevelScalar = Math.Max(0f, Math.Min(1f, value)); }
        }

        /// <summary>장치 볼륨(dB, <see cref="MinDb"/>~<see cref="MaxDb"/>).</summary>
        public float Db
        {
            get { return _volume.MasterVolumeLevel; }
            set { _volume.MasterVolumeLevel = Math.Max(MinDb, Math.Min(MaxDb, value)); }
        }

        /// <summary>볼륨이 바뀜(이 앱·Windows 설정·다른 앱 어디서든). 알림 스레드.</summary>
        public event Action Changed;

        private void OnNotify(AudioVolumeNotificationData data)
        {
            try { Changed?.Invoke(); }
            catch (Exception) { }       // 알림 스레드에서 새면 프로세스가 죽는다 — 화면 갱신 실패는 무시
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _volume.OnVolumeNotification -= OnNotify; } catch (Exception) { }
            _device.Dispose();
        }
    }
}
