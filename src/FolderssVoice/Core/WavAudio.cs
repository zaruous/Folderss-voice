using System;
using System.IO;

namespace FolderssVoice.Core
{
    /// <summary>PCM WAV 전체를 모노 float로 읽기, 샘플레이트 바꾸기. 인식·화자 분리(16 kHz)와 화자 구간 잘라내기에 쓴다.</summary>
    public static class WavAudio
    {
        /// <summary>16/24/32-bit PCM 또는 32-bit float WAV를 모노(채널 평균)로 읽는다. 헤더 길이가 틀린 파일은 실제 길이까지 읽는다.</summary>
        public static float[] ReadMono(string path, out int sampleRate)
        {
            var info = RecordingFiles.Inspect(path);
            if (!info.Valid)
                throw new InvalidDataException("읽을 수 없는 WAV입니다: " + path);
            var kind = KindOf(info);
            sampleRate = info.SampleRate;
            return ReadRange(path, info, kind, 0, info.ActualDataBytes / info.BlockAlign);
        }

        /// <summary>구간(초)만 모노 float로 읽는다. 긴 녹음을 통째로 올리지 않고 필요한 곳만 읽을 때 쓴다.</summary>
        public static float[] ReadMono(string path, double startSeconds, double endSeconds, out int sampleRate)
        {
            var info = RecordingFiles.Inspect(path);
            if (!info.Valid)
                throw new InvalidDataException("읽을 수 없는 WAV입니다: " + path);
            sampleRate = info.SampleRate;
            long frames = info.ActualDataBytes / info.BlockAlign;
            long from = Math.Max(0, Math.Min(frames, (long)Math.Round(startSeconds * sampleRate)));
            long to = Math.Max(from, Math.Min(frames, (long)Math.Round(endSeconds * sampleRate)));
            return ReadRange(path, info, KindOf(info), from, to - from);
        }

        private static SampleKind KindOf(RecordingInfo info)
        {
            switch (info.BitsPerSample)
            {
                case 16: return SampleKind.Pcm16;
                case 24: return SampleKind.Pcm24;
                case 32: return info.IsFloat ? SampleKind.Float32 : SampleKind.Pcm32;
                default: throw new InvalidDataException("지원하지 않는 비트 수입니다: " + info.BitsPerSample);
            }
        }

        private static float[] ReadRange(string path, RecordingInfo info, SampleKind kind, long firstFrame, long frameCount)
        {
            var mono = new float[frameCount];
            int block = info.BlockAlign;
            var buffer = new byte[block * 65536];
            var piece = new float[65536];
            using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                s.Position = info.DataOffset + firstFrame * block;
                long done = 0;
                while (done < frameCount)
                {
                    int want = (int)Math.Min(buffer.Length, (frameCount - done) * block), got = 0;
                    while (got < want)
                    {
                        int n = s.Read(buffer, got, want - got);
                        if (n <= 0)
                            break;
                        got += n;
                    }
                    int frames = AudioMath.ToMonoFloat(buffer, got, kind, info.Channels, piece);
                    if (frames == 0)
                        break;
                    Array.Copy(piece, 0, mono, done, frames);
                    done += frames;
                }
            }
            return mono;
        }

        /// <summary>16-bit PCM 모노 WAV 바이트(서버로 보낼 때).</summary>
        public static byte[] ToWav16(float[] samples, int sampleRate)
        {
            using (var s = new MemoryStream(44 + samples.Length * 2))
            {
                WavRecorder.WriteHeader(s, sampleRate, (long)samples.Length * 2);
                var w = new BinaryWriter(s);
                foreach (float v in samples)
                    w.Write((short)Math.Round(Math.Max(-1f, Math.Min(1f, v)) * 32767f));
                w.Flush();
                return s.ToArray();
            }
        }

        /// <summary>16-bit PCM 모노 WAV로 쓴다(임시 파일에 쓴 뒤 교체).</summary>
        public static void WriteMono16(string path, float[] samples, int sampleRate)
        {
            string temp = path + ".tmp";
            using (var s = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                WavRecorder.WriteHeader(s, sampleRate, (long)samples.Length * 2);
                var buffer = new byte[Math.Min(samples.Length, 32768) * 2];
                for (int i = 0; i < samples.Length;)
                {
                    int n = Math.Min(samples.Length - i, buffer.Length / 2);
                    for (int k = 0; k < n; k++)
                    {
                        float v = samples[i + k];
                        if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                        short x = (short)Math.Round(v * 32767f);
                        buffer[2 * k] = (byte)x;
                        buffer[2 * k + 1] = (byte)(x >> 8);
                    }
                    s.Write(buffer, 0, n * 2);
                    i += n;
                }
            }
            File.Move(temp, path, true);
        }

        /// <summary>
        /// 샘플레이트 변환(Hann 창 sinc 보간). 내릴 때는 새 나이퀴스트 아래로 저역 통과한다.
        /// 녹음 후 처리용이라 속도보다 단순함을 택했다(48 kHz → 16 kHz 1시간에 수 초).
        /// </summary>
        public static float[] Resample(float[] input, int fromRate, int toRate)
        {
            if (fromRate == toRate)
                return input;
            double ratio = (double)toRate / fromRate;
            double cutoff = Math.Min(1.0, ratio) * 0.95;      // 입력 나이퀴스트 기준
            const int half = 16;                               // 한쪽 탭 수(차단 주파수 기준 주기)
            double span = half / cutoff;
            var output = new float[(int)Math.Floor(input.Length * ratio)];
            for (int i = 0; i < output.Length; i++)
            {
                double center = i / ratio;
                int lo = (int)Math.Ceiling(center - span), hi = (int)Math.Floor(center + span);
                double sum = 0, norm = 0;
                for (int k = lo; k <= hi; k++)
                {
                    double x = (k - center) * cutoff;
                    double sinc = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
                    double w = 0.5 + 0.5 * Math.Cos(Math.PI * (k - center) / span);
                    double c = sinc * w;
                    norm += c;
                    if (k >= 0 && k < input.Length)
                        sum += input[k] * c;
                }
                output[i] = (float)(sum / norm);
            }
            return output;
        }
    }
}
