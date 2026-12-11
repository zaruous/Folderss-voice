using System;
using System.Collections.Generic;
using FolderssVoice.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FolderssVoice.Platform
{
    public sealed class CaptureDevice
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool IsDefault { get; set; }
        public override string ToString() { return IsDefault ? Name + " (기본)" : Name; }
    }

    /// <summary>
    /// WASAPI 공유 모드 마이크 캡처. 장치 기본 형식으로 받아 모노 float로 바꿔 <see cref="Samples"/>로 넘긴다.
    /// 장치 입력 볼륨(Windows 전역 설정)은 건드리지 않는다.
    /// <see cref="Samples"/>·<see cref="Faulted"/>는 캡처 스레드에서 온다 — 여기서 처리되지 않은 예외는 Folderss를 종료시키므로 이 클래스가 모두 잡는다.
    /// </summary>
    public sealed class MicCapture : IDisposable
    {
        private static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        private static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");

        private readonly MMDevice _device;
        private readonly WasapiCapture _capture;
        private readonly SampleKind _kind;
        private readonly int _channels;
        private float[] _mono = new float[4800];
        private bool _disposed;

        public MicCapture(string deviceId)
        {
            using (var enumerator = new MMDeviceEnumerator())
                _device = string.IsNullOrEmpty(deviceId)
                    ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
                    : enumerator.GetDevice(deviceId);
            DeviceName = _device.FriendlyName;
            _capture = new WasapiCapture(_device);
            var format = _capture.WaveFormat;
            _kind = KindOf(format);
            _channels = format.Channels;
            SampleRate = format.SampleRate;
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += OnStopped;
        }

        public string DeviceName { get; }
        public int SampleRate { get; }

        /// <summary>장치 음소거 플래그(Windows 소리 설정). 읽지 못하면 false.</summary>
        public bool DeviceMuted
        {
            get
            {
                try { return _device.AudioEndpointVolume.Mute; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>모노 float 샘플(캡처 스레드). 배열은 다음 콜백에서 재사용되니 보관하려면 복사한다.</summary>
        public event Action<float[], int> Samples;

        /// <summary>처리기 예외 또는 장치 오류로 캡처가 멈춤(캡처 스레드 또는 UI 스레드).</summary>
        public event Action<Exception> Faulted;

        public void Start()
        {
            _capture.StartRecording();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _capture.DataAvailable -= OnData;
            _capture.RecordingStopped -= OnStopped;
            try { _capture.StopRecording(); } catch (Exception) { }
            _capture.Dispose();
            _device.Dispose();
        }

        private void OnData(object sender, WaveInEventArgs e)
        {
            try
            {
                int frames = e.BytesRecorded / (AudioMath.BytesPerSample(_kind) * _channels);
                if (_mono.Length < frames)
                    _mono = new float[frames];
                int n = AudioMath.ToMonoFloat(e.Buffer, e.BytesRecorded, _kind, _channels, _mono);
                Samples?.Invoke(_mono, n);
            }
            catch (Exception ex)
            {
                RaiseFaulted(ex);
            }
        }

        private void OnStopped(object sender, StoppedEventArgs e)
        {
            if (e.Exception != null && !_disposed)
                RaiseFaulted(e.Exception);
        }

        private void RaiseFaulted(Exception ex)
        {
            try { Faulted?.Invoke(ex); }
            catch (Exception) { /* 처리기 오류로 Folderss를 종료시키지 않는다 */ }
        }

        private static SampleKind KindOf(WaveFormat format)
        {
            bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
            bool isPcm = format.Encoding == WaveFormatEncoding.Pcm;
            if (format is WaveFormatExtensible ext)
            {
                isFloat = ext.SubFormat == SubtypeFloat;
                isPcm = ext.SubFormat == SubtypePcm;
            }
            if (isFloat && format.BitsPerSample == 32)
                return SampleKind.Float32;
            if (isPcm)
            {
                switch (format.BitsPerSample)
                {
                    case 16: return SampleKind.Pcm16;
                    case 24: return SampleKind.Pcm24;
                    case 32: return SampleKind.Pcm32;
                }
            }
            throw new NotSupportedException("지원하지 않는 장치 형식입니다: " + format);
        }

        /// <summary>사용 가능한(활성) 녹음 장치. 기본 장치가 맨 앞.</summary>
        public static List<CaptureDevice> ListDevices()
        {
            var list = new List<CaptureDevice>();
            using (var enumerator = new MMDeviceEnumerator())
            {
                string defaultId = null;
                if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
                    using (var d = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
                        defaultId = d.ID;
                foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    using (d)
                        list.Add(new CaptureDevice { Id = d.ID, Name = d.FriendlyName, IsDefault = d.ID == defaultId });
                }
            }
            list.Sort((a, b) => a.IsDefault == b.IsDefault ? string.Compare(a.Name, b.Name, StringComparison.CurrentCulture) : (a.IsDefault ? -1 : 1));
            return list;
        }
    }
}
