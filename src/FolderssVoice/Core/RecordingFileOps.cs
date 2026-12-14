using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 녹음 파일 작업: 동반 파일(자막 사이드카·그 백업·SRT·실시간 자막)과 함께 이름 바꾸기, 휴지통 대상 모으기, 볼륨 재기·맞추기.
    /// 화면(<c>RecorderView</c>)은 결과만 보여 준다 — 예전에는 뷰 안에서 파일을 직접 다뤘다(agy 코드 구조 리뷰).
    /// 휴지통으로 보내기는 Windows 셸(Platform)이라 호출하는 쪽이 넘긴다.
    /// </summary>
    public static class RecordingFileOps
    {
        /// <summary>볼륨 맞추기 원본을 휴지통에 남길 때 붙이는 이름.</summary>
        public const string BeforeNormalizeSuffix = " (볼륨 맞추기 전)";

        /// <summary>녹음과 함께 움직여야 하는 파일: (지금 경로, 새 녹음 경로일 때의 경로 — <paramref name="newWavPath"/>가 null이면 null).</summary>
        public static IEnumerable<(string From, string To)> Companions(string wavPath, string newWavPath = null)
        {
            string sidecar = Transcript.SidecarPath(wavPath), newSidecar = newWavPath == null ? null : Transcript.SidecarPath(newWavPath);
            yield return (sidecar, newSidecar);
            yield return (sidecar + ".bak", newSidecar == null ? null : newSidecar + ".bak");
            yield return (Path.ChangeExtension(wavPath, ".srt"), newWavPath == null ? null : Path.ChangeExtension(newWavPath, ".srt"));
            yield return (wavPath + LiveCaptionText.Suffix, newWavPath == null ? null : newWavPath + LiveCaptionText.Suffix);
        }

        /// <summary>휴지통으로 보낼 파일: 녹음 + 실제로 있는 동반 파일.</summary>
        public static List<string> RecycleTargets(string wavPath)
        {
            return new[] { wavPath }.Concat(Companions(wavPath).Select(c => c.From).Where(File.Exists)).ToList();
        }

        /// <summary>
        /// 녹음과 동반 파일 이름을 함께 바꾼다. 문제가 있으면 그 설명을 돌려주고 아무것도 바꾸지 않는다(검사 단계).
        /// 이름이 같으면 <paramref name="target"/> = 지금 경로, null을 돌려준다. 옮기는 도중 실패는 예외.
        /// </summary>
        public static string Rename(string folder, string wavPath, string newName, out string target)
        {
            target = wavPath;
            string problem = RecordingFiles.ValidateNewName(folder, wavPath, newName);
            if (problem != null)
                return problem;
            string to = Path.Combine(Path.GetDirectoryName(wavPath), newName.Trim() + RecordingFiles.Extension);
            if (string.Equals(to, wavPath, StringComparison.Ordinal))
                return null;
            foreach (var c in Companions(wavPath, to))
                if (File.Exists(c.From) && File.Exists(c.To))
                    return "같은 이름의 자막 파일이 이미 있습니다: " + Path.GetFileName(c.To);
            File.Move(wavPath, to);
            target = to;
            foreach (var c in Companions(wavPath, to))
                if (File.Exists(c.From))
                    File.Move(c.From, c.To);
            return null;
        }

        /// <summary>녹음 크기를 잰다(파일 전체를 읽음 — 백그라운드에서 부른다).</summary>
        public static FileLevel MeasureLevel(string wavPath, CancellationToken token = default)
        {
            int rate;
            var samples = WavAudio.ReadMono(wavPath, out rate);
            token.ThrowIfCancellationRequested();
            return AudioLevel.Measure(samples, rate);
        }

        /// <summary>
        /// 볼륨 맞추기: 말소리를 <see cref="AudioLevel.FileTargetDb"/>로. 1 dB 미만이면 바꾸지 않고 null.
        /// 바꾸기 전 원본을 <c>이름 (볼륨 맞추기 전).wav</c>로 복사해 <paramref name="recycle"/>에 넘기고(휴지통), 같은 이름에 16-bit로 다시 쓴다.
        /// 길이는 그대로라 자막 시각이 맞다. 돌려주는 값은 적용한 게인(dB).
        /// </summary>
        public static double? Normalize(string wavPath, Action<string> recycle)
        {
            int rate;
            var samples = WavAudio.ReadMono(wavPath, out rate);
            double gain = AudioLevel.FileGainDb(AudioLevel.Measure(samples, rate));
            if (Math.Abs(gain) < 1)
                return null;
            string backup = Path.Combine(Path.GetDirectoryName(wavPath), Path.GetFileNameWithoutExtension(wavPath) + BeforeNormalizeSuffix + Path.GetExtension(wavPath));
            File.Copy(wavPath, backup, true);
            recycle(backup);
            AudioLevel.ApplyWithLimit(samples, gain);
            WavAudio.WriteMono16(wavPath, samples, rate);
            return gain;
        }
    }
}
