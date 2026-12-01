using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    public sealed class SpectrumAnalyzerTests
    {
        [Theory]
        [InlineData(48000, 1000.0)]
        [InlineData(44100, 220.0)]
        [InlineData(16000, 3150.0)]
        public void SinePeaksAtItsFrequency(int sampleRate, double hz)
        {
            var analyzer = new SpectrumAnalyzer(sampleRate);
            var frames = new List<float[]>();
            var samples = Sine(sampleRate, hz, 0.5f, sampleRate / 2);
            analyzer.Add(samples, samples.Length, frames.Add);

            Assert.NotEmpty(frames);
            var last = frames[frames.Count - 1];
            int peak = Array.IndexOf(last, last.Max());
            int expected = (int)Math.Round(hz / analyzer.BinHz);
            Assert.InRange(peak, expected - 1, expected + 1);
            // 진폭 0.5 → 약 -6 dBFS (Hann 창 빈 사이 손실 최대 약 1.5 dB)
            Assert.InRange(last[peak], -8f, -5.5f);
        }

        [Fact]
        public void HalfOverlap_FrameCount()
        {
            var analyzer = new SpectrumAnalyzer(48000, 2048);
            int frames = 0;
            var samples = new float[2048 * 3];
            analyzer.Add(samples, samples.Length, f => frames++);
            // 2048개마다 첫 프레임, 이후 1024개마다 하나: (6144 - 2048) / 1024 + 1
            Assert.Equal(5, frames);
        }

        [Fact]
        public void ChunkedInput_SameAsOneShot()
        {
            var samples = Sine(48000, 440, 0.3f, 10000);
            var a = new List<float[]>();
            var b = new List<float[]>();
            new SpectrumAnalyzer(48000).Add(samples, samples.Length, a.Add);
            var chunked = new SpectrumAnalyzer(48000);
            for (int i = 0; i < samples.Length; i += 480)
            {
                int n = Math.Min(480, samples.Length - i);
                chunked.Add(samples.Skip(i).Take(n).ToArray(), n, b.Add);
            }
            Assert.Equal(a.Count, b.Count);
            for (int i = 0; i < a.Count; i++)
                Assert.Equal(a[i], b[i]);
        }

        internal static float[] Sine(int sampleRate, double hz, float amplitude, int count)
        {
            var s = new float[count];
            for (int i = 0; i < count; i++)
                s[i] = amplitude * (float)Math.Sin(2 * Math.PI * hz * i / sampleRate);
            return s;
        }
    }

    public sealed class AudioMathTests
    {
        [Fact]
        public void StereoFloat_AveragesChannels()
        {
            var bytes = new List<byte>();
            foreach (var v in new[] { 1f, 0f, -0.5f, -0.5f })
                bytes.AddRange(BitConverter.GetBytes(v));
            var dst = new float[4];
            int n = AudioMath.ToMonoFloat(bytes.ToArray(), bytes.Count, SampleKind.Float32, 2, dst);
            Assert.Equal(2, n);
            Assert.Equal(0.5f, dst[0]);
            Assert.Equal(-0.5f, dst[1]);
        }

        [Fact]
        public void Pcm16And24_Scale()
        {
            var dst = new float[2];
            AudioMath.ToMonoFloat(new byte[] { 0x00, 0x40, 0x00, 0x80 }, 4, SampleKind.Pcm16, 1, dst);
            Assert.Equal(0.5f, dst[0]);
            Assert.Equal(-1f, dst[1]);
            AudioMath.ToMonoFloat(new byte[] { 0x00, 0x00, 0x40 }, 3, SampleKind.Pcm24, 1, dst);
            Assert.Equal(0.5f, dst[0], 5);
        }

        [Fact]
        public void PartialFrameIgnored()
        {
            var dst = new float[4];
            Assert.Equal(1, AudioMath.ToMonoFloat(new byte[6], 6, SampleKind.Float32, 1, dst));
        }

        [Fact]
        public void Gain_ClipsAndReportsPeak()
        {
            var s = new[] { 0.1f, -0.3f };
            float peak = AudioMath.ApplyGain(s, 2, 2f, out bool clipped);
            Assert.False(clipped);
            Assert.Equal(0.6f, peak, 5);

            s = new[] { 0.6f, -0.1f };
            peak = AudioMath.ApplyGain(s, 2, AudioMath.DbToGain(6), out clipped);
            Assert.True(clipped);
            Assert.Equal(1f, peak);
            Assert.Equal(1f, s[0]);
        }

        [Fact]
        public void Db()
        {
            Assert.Equal(0, AudioMath.ToDb(1), 6);
            Assert.Equal(-20, AudioMath.ToDb(0.1), 6);
            Assert.Equal(AudioMath.SilenceDb, AudioMath.ToDb(0));
            Assert.Equal(2f, AudioMath.DbToGain(20 * Math.Log10(2)), 5);
        }
    }

    public sealed class WavRecorderTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fv-tests-" + Guid.NewGuid().ToString("N"));

        public WavRecorderTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        [Fact]
        public void PausedSamplesAreNotWritten()
        {
            const int rate = 48000;
            string path = Path.Combine(_dir, "a.wav");
            using (var rec = new WavRecorder(path, rate))
            {
                Feed(rec, rate, 3.0);
                rec.Paused = true;
                Feed(rec, rate, 2.0);
                rec.Paused = false;
                Feed(rec, rate, 3.0);
                Assert.Equal(6.0, rec.Duration.TotalSeconds, 3);
            }
            var info = RecordingFiles.Inspect(path);
            Assert.True(info.Valid);
            Assert.False(info.NeedsRepair);
            Assert.Equal(rate, info.SampleRate);
            Assert.Equal(1, info.Channels);
            Assert.Equal(16, info.BitsPerSample);
            Assert.Equal(6.0, info.Duration.TotalSeconds, 3);
            Assert.Equal(44 + 6 * rate * 2, new FileInfo(path).Length);
        }

        [Fact]
        public void HeaderUpdatedEverySecond_WhileStillOpen()
        {
            const int rate = 8000;
            string path = Path.Combine(_dir, "b.wav");
            using (var rec = new WavRecorder(path, rate))
            {
                Feed(rec, rate, 2.5);
                // 아직 닫지 않음(= 비정상 종료 시점). 헤더는 마지막 1초 경계(2초)까지 반영돼 있어야 한다.
                var info = RecordingFiles.Inspect(path);
                Assert.True(info.Valid);
                Assert.Equal(2 * rate * 2, info.DeclaredDataBytes);
                // 아직 파일 버퍼에 있는 바이트는 다른 핸들에서 보이지 않는다 — 비정상 종료 시 잃는 양은 최대 1초 + 버퍼
                Assert.InRange(info.Duration.TotalSeconds, 2.0, 2.5);
                Assert.True(info.NeedsRepair);
            }
        }

        [Fact]
        public void SamplesClampedTo16Bit()
        {
            string path = Path.Combine(_dir, "c.wav");
            using (var rec = new WavRecorder(path, 8000))
                rec.Write(new[] { 2f, -2f, 0.5f }, 3);
            var b = File.ReadAllBytes(path);
            Assert.Equal(32767, BitConverter.ToInt16(b, 44));
            Assert.Equal(-32767, BitConverter.ToInt16(b, 46));
            Assert.Equal(16384, BitConverter.ToInt16(b, 48));
        }

        [Fact]
        public void WriteAfterDispose_Ignored()
        {
            string path = Path.Combine(_dir, "d.wav");
            var rec = new WavRecorder(path, 8000);
            rec.Write(new float[10], 10);
            rec.Dispose();
            rec.Write(new float[10], 10);
            Assert.Equal(44 + 20, new FileInfo(path).Length);
        }

        private static void Feed(WavRecorder rec, int rate, double seconds)
        {
            var buf = SpectrumAnalyzerTests.Sine(rate, 440, 0.2f, rate / 100);   // 10 ms 단위(캡처 콜백 크기 흉내)
            int total = (int)Math.Round(rate * seconds);
            for (int done = 0; done < total; done += buf.Length)
                rec.Write(buf, Math.Min(buf.Length, total - done));
        }
    }

    public sealed class RecordingFilesTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fv-tests-" + Guid.NewGuid().ToString("N"));

        public RecordingFilesTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        [Fact]
        public void Repair_CrashedFile_FixesLengths()
        {
            // 쓰는 도중 종료: 헤더 data 길이 0, 실제 오디오 1001바이트(마지막 샘플이 반쪽)
            string path = Path.Combine(_dir, "crash.wav");
            using (var s = File.Create(path))
            {
                WavRecorder.WriteHeader(s, 16000, 0);
                s.Write(new byte[1001], 0, 1001);
            }
            var before = RecordingFiles.Inspect(path);
            Assert.True(before.NeedsRepair);
            Assert.Equal(1000, before.ActualDataBytes);

            RecordingFiles.Repair(path);

            var after = RecordingFiles.Inspect(path);
            Assert.False(after.NeedsRepair);
            Assert.Equal(1000, after.DeclaredDataBytes);
            Assert.Equal(44 + 1000, new FileInfo(path).Length);
            var b = File.ReadAllBytes(path);
            Assert.Equal((uint)(44 + 1000 - 8), BitConverter.ToUInt32(b, 4));
        }

        [Fact]
        public void Repair_TruncatedFile_ShrinksDeclaredLength()
        {
            string path = Path.Combine(_dir, "cut.wav");
            using (var s = File.Create(path))
            {
                WavRecorder.WriteHeader(s, 16000, 4000);
                s.Write(new byte[600], 0, 600);
            }
            Assert.True(RecordingFiles.Inspect(path).NeedsRepair);
            RecordingFiles.Repair(path);
            var info = RecordingFiles.Inspect(path);
            Assert.False(info.NeedsRepair);
            Assert.Equal(600, info.DeclaredDataBytes);
        }

        [Fact]
        public void TrailingChunkAfterData_NotTreatedAsBroken()
        {
            string path = Path.Combine(_dir, "list.wav");
            using (var s = File.Create(path))
            {
                WavRecorder.WriteHeader(s, 16000, 200);
                s.Write(new byte[200], 0, 200);
                var w = new BinaryWriter(s);
                w.Write("LIST".ToCharArray());
                w.Write(4);
                w.Write("INFO".ToCharArray());
            }
            var info = RecordingFiles.Inspect(path);
            Assert.True(info.Valid);
            Assert.False(info.NeedsRepair);
            Assert.Equal(200, info.ActualDataBytes);
        }

        [Fact]
        public void NotWav_IsInvalid_AndNotRepairable()
        {
            string path = Path.Combine(_dir, "x.wav");
            File.WriteAllText(path, "hello");
            var info = RecordingFiles.Inspect(path);
            Assert.False(info.Valid);
            Assert.False(info.NeedsRepair);
            Assert.Throws<InvalidDataException>(() => RecordingFiles.Repair(path));
        }

        [Fact]
        public void NewPath_AddsSuffixOnCollision()
        {
            var now = new DateTime(2026, 12, 1, 10, 30, 12);
            string first = RecordingFiles.NewPath(_dir, now);
            Assert.Equal("녹음_20261201_103012.wav", Path.GetFileName(first));
            File.WriteAllBytes(first, new byte[0]);
            Assert.Equal("녹음_20261201_103012_2.wav", Path.GetFileName(RecordingFiles.NewPath(_dir, now)));
        }

        [Fact]
        public void List_NewestFirst_ExcludesCurrent()
        {
            string a = Path.Combine(_dir, "a.wav"), b = Path.Combine(_dir, "b.wav"), c = Path.Combine(_dir, "c.wav");
            foreach (var p in new[] { a, b, c })
                using (var s = File.Create(p)) WavRecorder.WriteHeader(s, 8000, 0);
            File.WriteAllText(Path.Combine(_dir, "note.txt"), "");
            File.SetLastWriteTime(a, new DateTime(2026, 1, 1));
            File.SetLastWriteTime(b, new DateTime(2026, 3, 1));
            File.SetLastWriteTime(c, new DateTime(2026, 2, 1));
            var names = RecordingFiles.List(_dir, exclude: c).Select(i => i.Name).ToList();
            Assert.Equal(new[] { "b", "a" }, names);
            Assert.Empty(RecordingFiles.List(Path.Combine(_dir, "missing")));
        }

        [Theory]
        [InlineData("회의", null)]
        [InlineData("", "이름을 입력하세요.")]
        [InlineData("a/b", "파일 이름에 쓸 수 없는 문자가 있습니다: \\ / : * ? \" < > |")]
        [InlineData("a?b", "파일 이름에 쓸 수 없는 문자가 있습니다: \\ / : * ? \" < > |")]
        public void ValidateNewName(string name, string expected)
        {
            Assert.Equal(expected, RecordingFiles.ValidateNewName(_dir, Path.Combine(_dir, "x.wav"), name));
        }

        [Fact]
        public void ValidateNewName_Exists_ButSameFileIsFine()
        {
            string x = Path.Combine(_dir, "x.wav");
            File.WriteAllBytes(Path.Combine(_dir, "y.wav"), new byte[0]);
            File.WriteAllBytes(x, new byte[0]);
            Assert.Equal("같은 이름의 파일이 이미 있습니다.", RecordingFiles.ValidateNewName(_dir, x, "y"));
            Assert.Null(RecordingFiles.ValidateNewName(_dir, x, "x"));
        }
    }
}
