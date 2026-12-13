using System;
using System.Collections.Generic;
using System.IO;
using FolderssVoice.Core;
using Xunit;

namespace FolderssVoice.Tests
{
    public class RecordingFileOpsTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fv-fileops-" + Guid.NewGuid().ToString("N"));

        public RecordingFileOpsTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        private string Wav(string name, float amp = 0.01f, double seconds = 3)
        {
            string p = Path.Combine(_dir, name + ".wav");
            var a = new float[(int)(16000 * seconds)];
            for (int i = 0; i < a.Length; i++)
                a[i] = (float)(amp * Math.Max(0, Math.Sin(Math.PI * i / 16000.0)) * Math.Sin(2 * Math.PI * 300 * i / 16000.0));
            WavAudio.WriteMono16(p, a, 16000);
            return p;
        }

        [Fact]
        public void Rename_MovesCompanions_AndRecycleTargetsListOnlyExisting()
        {
            string wav = Wav("a");
            File.WriteAllText(wav + ".voice.json", "{}");
            File.WriteAllText(wav + ".live.txt", "[00:00:00.5] 안녕");
            Assert.Equal(new List<string> { wav, wav + ".voice.json", wav + ".live.txt" }, RecordingFileOps.RecycleTargets(wav));

            Assert.Null(RecordingFileOps.Rename(_dir, wav, "회의", out string target));
            Assert.Equal(Path.Combine(_dir, "회의.wav"), target);
            Assert.True(File.Exists(target + ".voice.json"));
            Assert.True(File.Exists(target + ".live.txt"));
            Assert.False(File.Exists(wav));
            Assert.False(File.Exists(wav + ".live.txt"));
        }

        [Fact]
        public void Rename_SameName_NoChange_AndCompanionClash_ChangesNothing()
        {
            string wav = Wav("b");
            Assert.Null(RecordingFileOps.Rename(_dir, wav, "b", out string same));
            Assert.Equal(wav, same);

            File.WriteAllText(wav + ".live.txt", "x");
            File.WriteAllText(Path.Combine(_dir, "c.wav.live.txt"), "다른 녹음의 남은 파일");
            string problem = RecordingFileOps.Rename(_dir, wav, "c", out string target);
            Assert.Contains("이미 있습니다", problem);
            Assert.Equal(wav, target);
            Assert.True(File.Exists(wav));          // 검사에서 걸리면 아무것도 옮기지 않는다
        }

        [Fact]
        public void Normalize_QuietFile_BacksUpOriginal_ThenLouder_SameLength()
        {
            string wav = Wav("quiet", amp: 0.01f);
            var before = RecordingFileOps.MeasureLevel(wav);
            long bytes = new FileInfo(wav).Length;
            var recycled = new List<string>();
            double? gain = RecordingFileOps.Normalize(wav, recycled.Add);
            Assert.NotNull(gain);
            Assert.True(gain > 10, "gain " + gain);
            Assert.Single(recycled);
            Assert.EndsWith("quiet" + RecordingFileOps.BeforeNormalizeSuffix + ".wav", recycled[0]);
            Assert.True(File.Exists(recycled[0]));       // 휴지통은 호출하는 쪽 몫 — 여기선 복사본만 확인
            Assert.Equal(bytes, new FileInfo(wav).Length);
            Assert.InRange(RecordingFileOps.MeasureLevel(wav).SpeechDb - before.SpeechDb, gain.Value - 1, gain.Value + 1);
            // 이미 알맞으면 그대로
            Assert.Null(RecordingFileOps.Normalize(wav, recycled.Add));
            Assert.Single(recycled);
        }
    }
}
