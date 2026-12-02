using System;
using System.IO;
using System.Linq;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    public sealed class TranscriptTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fv-tests-" + Guid.NewGuid().ToString("N"));
        public TranscriptTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        private static Transcript Sample()
        {
            var t = new Transcript { Engine = "test" };
            t.Speakers.Add(new TranscriptSpeaker { Id = "S1", Name = "화자 1" });
            t.Speakers.Add(new TranscriptSpeaker { Id = "S2", Name = "화자 2" });
            t.Speakers.Add(new TranscriptSpeaker { Id = "S3", Name = "화자 3" });
            t.Lines.Add(new TranscriptLine { Start = 0.5, End = 3.0, Speaker = "S1", Text = "안녕하세요" });
            t.Lines.Add(new TranscriptLine { Start = 3.4, End = 6.0, Speaker = "S2", Text = "네, 화자 1 님" });
            t.Lines.Add(new TranscriptLine { Start = 6.2, End = 8.0, Speaker = "S1", Text = "시작하겠습니다", Overlap = true });
            t.Lines.Add(new TranscriptLine { Start = 9.0, End = 12.0, Speaker = "S3", Text = "좋습니다" });
            return t;
        }

        [Fact]
        public void SaveLoad_RoundTrip_AndStableBytes()
        {
            string path = Path.Combine(_dir, "a.wav.voice.json");
            Sample().Save(path);
            var bytes = File.ReadAllBytes(path);
            var loaded = Transcript.Load(path);
            Assert.Equal(3, loaded.Speakers.Count);
            Assert.Equal(4, loaded.Lines.Count);
            Assert.True(loaded.Lines[2].Overlap);
            Assert.Equal("네, 화자 1 님", loaded.Lines[1].Text);
            loaded.Save(path);
            Assert.Equal(bytes, File.ReadAllBytes(path));          // 읽고 그대로 저장하면 바이트가 같다
            Assert.Contains("안녕하세요", File.ReadAllText(path));   // 한글을 \uXXXX로 쓰지 않는다(사람이 읽을 수 있게)
            Assert.Equal("x.wav.voice.json", Path.GetFileName(Transcript.SidecarPath("x.wav")));
        }

        [Fact]
        public void RenameSpeaker_AppliesToAllLines_NotToText()
        {
            var t = Sample();
            Assert.Null(t.RenameSpeaker("S1", " 김과장 "));
            Assert.Equal(new[] { "김과장", "화자 2", "김과장", "화자 3" }, t.Lines.Select(l => t.SpeakerName(l.Speaker)));
            Assert.Equal("네, 화자 1 님", t.Lines[1].Text);         // 대사 글 속 이름은 건드리지 않는다
            Assert.Throws<ArgumentException>(() => t.RenameSpeaker("S1", "  "));
            Assert.Throws<ArgumentException>(() => t.RenameSpeaker("S9", "x"));
        }

        [Fact]
        public void RenameToExistingName_ReportsDuplicate_ThenMerge()
        {
            var t = Sample();
            t.RenameSpeaker("S1", "김과장");
            var same = t.RenameSpeaker("S3", "김과장");
            Assert.Equal("S1", same.Id);
            Assert.Equal(1, t.MergeSpeakers("S3", "S1"));
            Assert.Equal(new[] { "S1", "S2" }, t.Speakers.Select(s => s.Id));
            Assert.Equal(3, t.Lines.Count(l => l.Speaker == "S1"));
            Assert.Equal(0, t.MergeSpeakers("S1", "S1"));
        }

        [Fact]
        public void AddSpeaker_UsesFreeId_AndUnusedRemoved()
        {
            var t = Sample();
            var s = t.AddSpeaker(null);
            Assert.Equal("S4", s.Id);
            Assert.Equal("화자 4", s.Name);
            t.Lines[3].Speaker = "S4";
            t.RemoveUnusedSpeakers();
            Assert.Equal(new[] { "S1", "S2", "S4" }, t.Speakers.Select(x => x.Id));
        }

        [Fact]
        public void Load_FixesHandEditedFile()
        {
            string path = Path.Combine(_dir, "b.json");
            File.WriteAllText(path, "{\"lines\":[{\"start\":5,\"end\":4,\"speaker\":\"X\",\"text\":null},{\"start\":1,\"end\":2,\"speaker\":\"X\",\"text\":\"a\"}]}");
            var t = Transcript.Load(path);
            Assert.Equal("X", t.Speakers.Single().Id);
            Assert.Equal(1, t.Lines[0].Start);
            Assert.Equal("", t.Lines[1].Text);
            Assert.Equal(5, t.Lines[1].End);
        }

        [Fact]
        public void Srt_LabelsSpeakers_SkipsEmpty()
        {
            var t = Sample();
            t.RenameSpeaker("S2", "이대리");
            t.Lines[3].Text = " ";
            string srt = t.ToSrt();
            Assert.StartsWith("1\r\n00:00:00,500 --> 00:00:03,000\r\n화자 1: 안녕하세요\r\n\r\n2\r\n00:00:03,400 --> 00:00:06,000\r\n이대리: 네, 화자 1 님\r\n\r\n3\r\n", srt);
            Assert.DoesNotContain("4\r\n", srt);
            Assert.Equal("01:02:03,004", Transcript.SrtTime(3723.0041));

            var one = new Transcript();
            one.Lines.Add(new TranscriptLine { Start = 0, End = 1, Speaker = "S1", Text = "혼자" });
            one.Normalize();
            Assert.Contains("\r\n혼자\r\n", one.ToSrt());              // 화자가 하나면 이름을 붙이지 않는다
        }
    }

    public sealed class SpeakerCutTests
    {
        private static Transcript Talk()
        {
            var t = new Transcript();
            t.Lines.Add(new TranscriptLine { Start = 1.0, End = 2.0, Speaker = "S1", Text = "a" });
            t.Lines.Add(new TranscriptLine { Start = 2.05, End = 3.0, Speaker = "S2", Text = "b" });
            t.Lines.Add(new TranscriptLine { Start = 3.5, End = 4.0, Speaker = "S1", Text = "c", Overlap = true });
            t.Lines.Add(new TranscriptLine { Start = 6.0, End = 7.0, Speaker = "S1", Text = "d" });
            t.Lines.Add(new TranscriptLine { Start = 7.1, End = 7.9, Speaker = "S1", Text = "e" });
            t.Normalize();
            return t;
        }

        [Fact]
        public void Ranges_PadWithoutEnteringOtherSpeaker_MergeClose_SkipOverlap()
        {
            var r = SpeakerCut.Ranges(Talk(), "S1", duration: 7.95);
            Assert.Equal(2, r.Count);
            Assert.Equal(0.85, r[0].Start, 6);
            Assert.Equal(2.05, r[0].End, 6);        // 여유 0.15초가 2.15가 아니라 다음 화자 시작(2.05)에서 멈춘다
            Assert.Equal(5.85, r[1].Start, 6);
            Assert.Equal(7.95, r[1].End, 6);        // 6~7과 7.1~7.9는 여유가 닿아 한 구간, 끝은 파일 길이에서 멈춘다
        }

        [Fact]
        public void Ranges_IncludeOverlapWhenAsked()
        {
            var r = SpeakerCut.Ranges(Talk(), "S1", 10, includeOverlap: true);
            Assert.Equal(3, r.Count);
            Assert.Equal(3.35, r[1].Start, 6);
            Assert.Equal(4.15, r[1].End, 6);
            Assert.Empty(SpeakerCut.Ranges(Talk(), "S9", 10));
        }

        [Fact]
        public void Concat_LengthGapAndFades()
        {
            const int rate = 1000;
            var audio = Enumerable.Repeat(1f, 10 * rate).ToArray();
            var cut = SpeakerCut.Concat(audio, rate, new[] { (1.0, 2.0), (6.0, 7.5) }, fade: 0.01, gap: 0.2);
            Assert.Equal(1000 + 200 + 1500, cut.Length);
            Assert.Equal(0f, cut[0]);                    // 조각 시작은 0에서 올라온다
            Assert.Equal(1f, cut[500]);
            Assert.Equal(0f, cut[999]);                  // 조각 끝은 0으로 내려간다
            Assert.All(cut.Skip(1000).Take(200), v => Assert.Equal(0f, v));   // 조각 사이 무음
            Assert.Equal(0f, cut[1200]);
            Assert.Equal(1f, cut[2000]);
            Assert.Empty(SpeakerCut.Concat(audio, rate, new (double, double)[0]));
        }

        [Fact]
        public void Concat_ClampsToAudio()
        {
            var cut = SpeakerCut.Concat(new float[1000], 1000, new[] { (0.5, 3.0) }, gap: 0);
            Assert.Equal(500, cut.Length);
        }
    }

    public sealed class SpeakerCutFileTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fv-tests-" + Guid.NewGuid().ToString("N"));
        public SpeakerCutFileTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        [Fact]
        public void WriteFile_MatchesInMemoryConcat()
        {
            // 0~1초 100 Hz, 1~2초 무음, 2~3초 900 Hz → 화자 구간 (0.2~0.8), (2.1~2.9)
            const int rate = 8000;
            var audio = SpectrumAnalyzerTests.Sine(rate, 100, 0.5f, rate).Concat(new float[rate]).Concat(SpectrumAnalyzerTests.Sine(rate, 900, 0.5f, rate)).ToArray();
            string src = Path.Combine(_dir, "src.wav"), dst = Path.Combine(_dir, "cut.wav");
            WavAudio.WriteMono16(src, audio, rate);
            var ranges = new[] { (0.2, 0.8), (2.1, 2.9) };

            double seconds = SpeakerCut.WriteFile(src, dst, ranges);

            var expected = SpeakerCut.Concat(audio, rate, ranges);
            var actual = WavAudio.ReadMono(dst, out int outRate);
            Assert.Equal(rate, outRate);
            Assert.Equal(expected.Length, actual.Length);
            Assert.Equal(0.6 + 0.2 + 0.8, seconds, 3);
            for (int i = 0; i < expected.Length; i += 13)
                Assert.InRange(Math.Abs(expected[i] - actual[i]), 0, 2e-4);
            Assert.False(RecordingFiles.Inspect(dst).NeedsRepair);
            Assert.False(File.Exists(dst + ".tmp"));
        }

        [Fact]
        public void ReadMonoRange_ClampsAndMatchesWholeRead()
        {
            string src = Path.Combine(_dir, "r.wav");
            var audio = SpectrumAnalyzerTests.Sine(8000, 250, 0.4f, 8000);
            WavAudio.WriteMono16(src, audio, 8000);
            var whole = WavAudio.ReadMono(src, out _);
            var part = WavAudio.ReadMono(src, 0.25, 0.5, out _);
            Assert.Equal(2000, part.Length);
            Assert.Equal(whole.Skip(2000).Take(2000), part);
            Assert.Equal(4000, WavAudio.ReadMono(src, 0.5, 99, out _).Length);
            Assert.Empty(WavAudio.ReadMono(src, 5, 6, out _));
        }
    }

    public sealed class WavAudioTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fv-tests-" + Guid.NewGuid().ToString("N"));
        public WavAudioTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        [Fact]
        public void WriteThenRead_SameSamples()
        {
            string path = Path.Combine(_dir, "a.wav");
            var x = SpectrumAnalyzerTests.Sine(16000, 440, 0.5f, 16000);
            WavAudio.WriteMono16(path, x, 16000);
            var y = WavAudio.ReadMono(path, out int rate);
            Assert.Equal(16000, rate);
            Assert.Equal(x.Length, y.Length);
            for (int i = 0; i < x.Length; i += 97)
                Assert.InRange(Math.Abs(x[i] - y[i]), 0, 1e-4);     // 16-bit 반올림 오차 안
            Assert.False(RecordingFiles.Inspect(path).NeedsRepair);
        }

        [Fact]
        public void ReadMono_RecorderOutput_IncludingUnfinishedFile()
        {
            string path = Path.Combine(_dir, "b.wav");
            using (var rec = new WavRecorder(path, 8000))
                rec.Write(SpectrumAnalyzerTests.Sine(8000, 300, 0.3f, 4000), 4000);
            Assert.Equal(4000, WavAudio.ReadMono(path, out _).Length);
            Assert.Throws<InvalidDataException>(() => WavAudio.ReadMono(Path.Combine(_dir, "none.wav"), out _));
        }

        [Theory]
        [InlineData(48000, 16000, 1000)]
        [InlineData(44100, 16000, 3000)]
        [InlineData(8000, 16000, 1000)]
        public void Resample_KeepsToneFrequencyAndLevel(int from, int to, double hz)
        {
            var y = WavAudio.Resample(SpectrumAnalyzerTests.Sine(from, hz, 0.5f, from), from, to);
            Assert.InRange(y.Length, to - 1, to);
            var analyzer = new SpectrumAnalyzer(to);
            float[] last = null;
            analyzer.Add(y, y.Length, f => last = f);
            int peak = Array.IndexOf(last, last.Max());
            Assert.InRange(peak, (int)Math.Round(hz / analyzer.BinHz) - 1, (int)Math.Round(hz / analyzer.BinHz) + 1);
            Assert.InRange(last[peak], -8f, -5.5f);
        }

        [Fact]
        public void Resample_Down_RemovesToneAboveNewNyquist()
        {
            // 12 kHz는 16 kHz로 내리면 표현할 수 없다 — 걸러지지 않으면 4 kHz로 접혀 들린다
            var y = WavAudio.Resample(SpectrumAnalyzerTests.Sine(48000, 12000, 0.5f, 48000), 48000, 16000);
            double rms = Math.Sqrt(y.Skip(200).Take(15000).Sum(v => (double)v * v) / 15000);
            Assert.True(AudioMath.ToDb(rms) < -50, "남은 크기 " + AudioMath.ToDb(rms).ToString("0.0") + " dB");
        }
    }

    public sealed class ModelCatalogTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fv-tests-" + Guid.NewGuid().ToString("N"));
        public ModelCatalogTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        [Fact]
        public void Catalog_IsConsistent()
        {
            var all = ModelCatalog.AsrModels.SelectMany(ModelCatalog.Required).Distinct().ToList();
            Assert.Equal(all.Count, all.Select(f => f.Name).Distinct().Count());
            foreach (var f in all)
            {
                Assert.Equal(64, f.Sha256.Length);
                Assert.Equal(40, f.Revision.Length);                       // 브랜치가 아니라 커밋에 고정
                Assert.StartsWith("https://huggingface.co/", f.Url);
                Assert.True(f.Size > 0);
            }
            Assert.Same(ModelCatalog.WhisperSmall, ModelCatalog.FindAsr("없는 키"));
        }

        [Fact]
        public void Missing_And_Verify()
        {
            var file = new ModelFile("m.bin", "r", new string('0', 40), "m.bin", 5, "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"); // "hello"
            Assert.Single(ModelCatalog.Missing(_dir, new[] { file }));
            string path = Path.Combine(_dir, "m.bin");
            File.WriteAllText(path, "hello");
            Assert.Empty(ModelCatalog.Missing(_dir, new[] { file }));
            ModelCatalog.Verify(path, file);
            File.WriteAllText(path, "hellp");
            Assert.Throws<InvalidDataException>(() => ModelCatalog.Verify(path, file));       // 크기는 같고 내용이 다름
            File.WriteAllText(path, "hello!");
            Assert.Single(ModelCatalog.Missing(_dir, new[] { file }));
            Assert.Throws<InvalidDataException>(() => ModelCatalog.Verify(path, file));
        }
    }
}
