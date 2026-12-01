using System;
using System.IO;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 16-bit PCM 모노 WAV 쓰기. 일시정지 중에 들어온 샘플은 버린다(파일 시간 = 실제로 녹음된 시간).
    /// 1초 분량을 쓸 때마다 헤더 길이를 갱신하고 디스크로 내보내, Folderss가 비정상 종료돼도 그때까지는 재생할 수 있게 한다.
    /// <see cref="Write"/>는 캡처 스레드, 나머지는 UI 스레드에서 불러도 된다(잠금).
    /// </summary>
    public sealed class WavRecorder : IDisposable
    {
        internal const int HeaderSize = 44;
        private readonly object _lock = new object();
        private readonly FileStream _stream;
        private readonly byte[] _scratch = new byte[8192];
        private long _sinceHeader;
        private bool _paused;
        private bool _disposed;

        public WavRecorder(string path, int sampleRate)
        {
            Path = path;
            SampleRate = sampleRate;
            _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            WriteHeader(_stream, sampleRate, 0);
            _stream.Flush(true);
        }

        public string Path { get; }
        public int SampleRate { get; }

        public long SamplesWritten { get; private set; }

        public TimeSpan Duration
        {
            get { lock (_lock) return TimeSpan.FromSeconds((double)SamplesWritten / SampleRate); }
        }

        public bool Paused
        {
            get { lock (_lock) return _paused; }
            set { lock (_lock) _paused = value; }
        }

        public void Write(float[] samples, int count)
        {
            lock (_lock)
            {
                if (_disposed || _paused)
                    return;
                int i = 0;
                while (i < count)
                {
                    int n = Math.Min(count - i, _scratch.Length / 2);
                    for (int k = 0; k < n; k++)
                    {
                        float v = samples[i + k];
                        if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                        short s = (short)Math.Round(v * 32767f);
                        _scratch[2 * k] = (byte)s;
                        _scratch[2 * k + 1] = (byte)(s >> 8);
                    }
                    _stream.Write(_scratch, 0, n * 2);
                    i += n;
                }
                SamplesWritten += count;
                _sinceHeader += count;
                if (_sinceHeader >= SampleRate)
                {
                    _sinceHeader = 0;
                    UpdateLengths();
                    _stream.Flush(true);
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                UpdateLengths();
                _stream.Dispose();
            }
        }

        private void UpdateLengths()
        {
            long end = _stream.Position;
            WriteLengths(_stream, SamplesWritten * 2);
            _stream.Position = end;
        }

        internal static void WriteHeader(Stream s, int sampleRate, long dataBytes)
        {
            var w = new BinaryWriter(s);
            w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
            w.Write((uint)(36 + dataBytes));
            w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E', (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
            w.Write(16);                 // fmt 크기
            w.Write((short)1);           // PCM
            w.Write((short)1);           // 모노
            w.Write(sampleRate);
            w.Write(sampleRate * 2);     // 초당 바이트
            w.Write((short)2);           // 블록 정렬
            w.Write((short)16);          // 비트
            w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
            w.Write((uint)dataBytes);
            w.Flush();
        }

        private static void WriteLengths(Stream s, long dataBytes)
        {
            var w = new BinaryWriter(s);
            s.Position = 4;
            w.Write((uint)(36 + dataBytes));
            s.Position = 40;
            w.Write((uint)dataBytes);
            w.Flush();
        }
    }
}
