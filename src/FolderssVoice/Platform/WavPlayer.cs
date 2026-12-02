using System;
using NAudio.Wave;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// WAV 재생(기본 출력 장치, waveOut). 위치·길이는 UI가 타이머로 읽는다.
    /// <see cref="Ended"/>는 만든 스레드(UI)의 동기화 컨텍스트로 온다.
    /// </summary>
    public sealed class WavPlayer : IDisposable
    {
        private readonly WaveFileReader _reader;
        private readonly WaveOutEvent _output;
        private bool _disposed;

        public WavPlayer(string path)
        {
            Path = path;
            _reader = new WaveFileReader(path);
            _output = new WaveOutEvent();
            try
            {
                _output.Init(_reader);
            }
            catch
            {
                _output.Dispose();
                _reader.Dispose();
                throw;
            }
            _output.PlaybackStopped += OnStopped;
        }

        public string Path { get; }
        public TimeSpan Length { get { return _reader.TotalTime; } }
        public bool Playing { get { return _output.PlaybackState == PlaybackState.Playing; } }

        public TimeSpan Position
        {
            get { return _reader.CurrentTime; }
            set
            {
                if (value < TimeSpan.Zero) value = TimeSpan.Zero;
                if (value > Length) value = Length;
                _reader.CurrentTime = value;
            }
        }

        /// <summary>끝까지 재생했거나 출력 장치 오류로 멈춤. 오류면 예외, 아니면 null.</summary>
        public event Action<Exception> Ended;

        public void Play()
        {
            if (_reader.Position >= _reader.Length)
                _reader.Position = 0;
            _output.Play();
        }

        public void Pause() { _output.Pause(); }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _output.PlaybackStopped -= OnStopped;
            _output.Dispose();
            _reader.Dispose();
        }

        private void OnStopped(object sender, StoppedEventArgs e)
        {
            if (!_disposed)
                Ended?.Invoke(e.Exception);
        }
    }
}
