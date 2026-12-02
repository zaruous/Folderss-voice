using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderssVoice.Core
{
    public sealed class TranscriptSpeaker
    {
        /// <summary>파일 안에서만 쓰는 ID(S1, S2 …). 줄은 이름이 아니라 이 ID를 가리킨다.</summary>
        public string Id { get; set; }
        public string Name { get; set; }
    }

    public sealed class TranscriptLine
    {
        /// <summary>파일 시작부터의 초.</summary>
        public double Start { get; set; }
        public double End { get; set; }
        public string Speaker { get; set; }
        public string Text { get; set; }
        /// <summary>다른 화자와 겹쳐 말한 구간. 화자 잘라내기에서 기본으로 뺀다.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Overlap { get; set; }
    }

    /// <summary>
    /// 녹음 한 개의 자막: 화자 목록 + 줄. 녹음 파일 옆 사이드카(<c>녹음.wav.voice.json</c>)가 원본이고 SRT는 여기서 내보낸다.
    /// 줄이 화자 ID만 가리키므로 화자 이름은 한 곳만 바꾸면 모든 줄에 반영된다.
    /// </summary>
    public sealed class Transcript
    {
        public const string SidecarSuffix = ".voice.json";
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public int Version { get; set; } = 1;
        /// <summary>만든 엔진(표시용). 예: "whisper-small + pyannote-3.0".</summary>
        public string Engine { get; set; }
        public List<TranscriptSpeaker> Speakers { get; set; } = new List<TranscriptSpeaker>();
        public List<TranscriptLine> Lines { get; set; } = new List<TranscriptLine>();

        public static string SidecarPath(string wavPath) { return wavPath + SidecarSuffix; }

        public static Transcript Load(string path)
        {
            var t = JsonSerializer.Deserialize<Transcript>(File.ReadAllText(path, Encoding.UTF8), Json);
            if (t == null)
                throw new InvalidDataException("자막 파일이 비어 있습니다: " + path);
            t.Speakers = t.Speakers ?? new List<TranscriptSpeaker>();
            t.Lines = t.Lines ?? new List<TranscriptLine>();
            t.Normalize();
            return t;
        }

        /// <summary>임시 파일에 쓴 뒤 교체한다.</summary>
        public void Save(string path)
        {
            Normalize();
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json), new UTF8Encoding(false));
            File.Move(temp, path, true);
        }

        /// <summary>줄을 시각 순으로 놓고, 줄이 가리키는데 목록에 없는 화자를 채운다(손으로 고친 파일 대비).</summary>
        public void Normalize()
        {
            Speakers.RemoveAll(s => s == null || string.IsNullOrWhiteSpace(s.Id));
            Lines.RemoveAll(l => l == null);
            foreach (var line in Lines)
            {
                if (line.End < line.Start)
                    line.End = line.Start;
                line.Text = line.Text ?? "";
                if (!string.IsNullOrEmpty(line.Speaker) && FindSpeaker(line.Speaker) == null)
                    Speakers.Add(new TranscriptSpeaker { Id = line.Speaker, Name = line.Speaker });
            }
            Lines = Lines.OrderBy(l => l.Start).ThenBy(l => l.End).ToList();
        }

        public TranscriptSpeaker FindSpeaker(string id)
        {
            return Speakers.FirstOrDefault(s => s.Id == id);
        }

        public string SpeakerName(string id)
        {
            var s = FindSpeaker(id);
            return s == null ? "" : (string.IsNullOrWhiteSpace(s.Name) ? s.Id : s.Name);
        }

        public TranscriptSpeaker AddSpeaker(string name)
        {
            int n = 1;
            while (FindSpeaker("S" + n) != null)
                n++;
            var s = new TranscriptSpeaker { Id = "S" + n, Name = string.IsNullOrWhiteSpace(name) ? "화자 " + n : name.Trim() };
            Speakers.Add(s);
            return s;
        }

        /// <summary>
        /// 화자 이름을 바꾼다 — 그 화자의 모든 줄에 반영된다. 같은 이름의 다른 화자가 이미 있으면 그 화자를 돌려준다
        /// (호출자가 <see cref="MergeSpeakers"/>로 합칠지 묻는다). 없으면 null.
        /// </summary>
        public TranscriptSpeaker RenameSpeaker(string id, string name)
        {
            var s = FindSpeaker(id);
            if (s == null)
                throw new ArgumentException("없는 화자입니다: " + id);
            name = (name ?? "").Trim();
            if (name.Length == 0)
                throw new ArgumentException("이름을 입력하세요.");
            s.Name = name;
            return Speakers.FirstOrDefault(o => o != s && string.Equals(o.Name, name, StringComparison.CurrentCultureIgnoreCase));
        }

        /// <summary><paramref name="fromId"/>의 줄을 모두 <paramref name="intoId"/>로 옮기고 화자를 없앤다. 옮긴 줄 수.</summary>
        public int MergeSpeakers(string fromId, string intoId)
        {
            if (fromId == intoId || FindSpeaker(fromId) == null || FindSpeaker(intoId) == null)
                return 0;
            int moved = 0;
            foreach (var line in Lines.Where(l => l.Speaker == fromId))
            {
                line.Speaker = intoId;
                moved++;
            }
            Speakers.RemoveAll(s => s.Id == fromId);
            return moved;
        }

        /// <summary>줄이 하나도 없는 화자를 없앤다(줄의 화자를 고친 뒤 정리).</summary>
        public void RemoveUnusedSpeakers()
        {
            Speakers.RemoveAll(s => !Lines.Any(l => l.Speaker == s.Id));
        }

        public TimeSpan SpeakerDuration(string id)
        {
            return TimeSpan.FromSeconds(Lines.Where(l => l.Speaker == id).Sum(l => l.End - l.Start));
        }

        /// <summary>SRT로 내보낸다. 화자가 둘 이상이면 문장 앞에 "이름: "을 붙인다(SRT에는 화자 칸이 없음).</summary>
        public string ToSrt()
        {
            bool label = Lines.Select(l => l.Speaker).Where(s => !string.IsNullOrEmpty(s)).Distinct().Count() > 1;
            var sb = new StringBuilder();
            int n = 0;
            foreach (var line in Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text))
                    continue;
                sb.Append(++n).Append("\r\n");
                sb.Append(SrtTime(line.Start)).Append(" --> ").Append(SrtTime(Math.Max(line.End, line.Start + 0.001))).Append("\r\n");
                if (label && !string.IsNullOrEmpty(line.Speaker))
                    sb.Append(SpeakerName(line.Speaker)).Append(": ");
                sb.Append(line.Text.Trim()).Append("\r\n\r\n");
            }
            return sb.ToString();
        }

        public static string SrtTime(double seconds)
        {
            long ms = (long)Math.Round(Math.Max(0, seconds) * 1000);
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}", ms / 3600000, ms / 60000 % 60, ms / 1000 % 60, ms % 1000);
        }
    }

    /// <summary>화자 한 명의 구간만 이어 붙이기(A안). 시간 구간으로 자를 뿐 겹친 목소리를 분리하지는 않는다.</summary>
    public static class SpeakerCut
    {
        /// <summary>
        /// 그 화자의 줄을 잘라낼 구간으로 바꾼다: 앞뒤로 <paramref name="pad"/>초 여유(말 첫·끝 글자가 잘리지 않게),
        /// 가까운 구간은 합치고, 겹친 줄은 <paramref name="includeOverlap"/>일 때만 넣는다.
        /// 여유가 다른 화자의 줄을 침범하지 않게 이웃 줄 경계에서 멈춘다.
        /// </summary>
        public static List<(double Start, double End)> Ranges(Transcript t, string speakerId, double duration, bool includeOverlap = false, double pad = 0.15)
        {
            var result = new List<(double Start, double End)>();
            var others = t.Lines.Where(l => l.Speaker != speakerId).ToList();
            foreach (var line in t.Lines.Where(l => l.Speaker == speakerId && (includeOverlap || !l.Overlap)))
            {
                double start = Math.Max(0, line.Start - pad), end = Math.Min(duration, line.End + pad);
                foreach (var o in others)
                {
                    if (o.End <= line.Start && o.End > start) start = o.End;       // 앞 사람 말끝까지만
                    if (o.Start >= line.End && o.Start < end) end = o.Start;       // 뒷사람 말 시작 전까지만
                }
                if (end <= start)
                    continue;
                if (result.Count > 0 && start <= result[result.Count - 1].End)
                    result[result.Count - 1] = (result[result.Count - 1].Start, Math.Max(end, result[result.Count - 1].End));
                else
                    result.Add((start, end));
            }
            return result;
        }

        /// <summary>
        /// 원본 WAV에서 구간들만 읽어 이어 붙인 16-bit 모노 WAV를 쓴다. 구간 단위로 읽으므로 긴 녹음도 메모리에 통째로 올리지 않는다.
        /// 쓴 길이(초)를 돌려준다.
        /// </summary>
        public static double WriteFile(string sourcePath, string targetPath, IReadOnlyList<(double Start, double End)> ranges, double fade = 0.01, double gap = 0.2)
        {
            int rate = RecordingFiles.Inspect(sourcePath).SampleRate;
            string temp = targetPath + ".tmp";
            long samples = 0;
            try
            {
                using (var s = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    WavRecorder.WriteHeader(s, rate, 0);
                    var silence = new byte[(int)(gap * rate) * 2];
                    for (int i = 0; i < ranges.Count; i++)
                    {
                        var piece = WavAudio.ReadMono(sourcePath, ranges[i].Start, ranges[i].End, out _);
                        if (piece.Length == 0)
                            continue;
                        if (samples > 0)
                        {
                            s.Write(silence, 0, silence.Length);
                            samples += silence.Length / 2;
                        }
                        var faded = Concat(piece, rate, new[] { (0.0, (double)piece.Length / rate) }, fade, 0);
                        var bytes = new byte[faded.Length * 2];
                        for (int k = 0; k < faded.Length; k++)
                        {
                            float v = Math.Max(-1f, Math.Min(1f, faded[k]));
                            short x = (short)Math.Round(v * 32767f);
                            bytes[2 * k] = (byte)x;
                            bytes[2 * k + 1] = (byte)(x >> 8);
                        }
                        s.Write(bytes, 0, bytes.Length);
                        samples += faded.Length;
                    }
                    s.Position = 0;
                    WavRecorder.WriteHeader(s, rate, samples * 2);
                }
                File.Move(temp, targetPath, true);
            }
            catch
            {
                try { File.Delete(temp); } catch (IOException) { }
                throw;
            }
            return (double)samples / rate;
        }

        /// <summary>구간들을 이어 붙인다. 각 조각의 앞뒤를 <paramref name="fade"/>초 페이드해 이음매에서 튀는 소리를 없애고, 조각 사이에 <paramref name="gap"/>초 무음을 둔다.</summary>
        public static float[] Concat(float[] audio, int sampleRate, IReadOnlyList<(double Start, double End)> ranges, double fade = 0.01, double gap = 0.2)
        {
            int gapSamples = (int)(gap * sampleRate), fadeSamples = Math.Max(1, (int)(fade * sampleRate));
            var pieces = new List<(int From, int Count)>();
            long total = 0;
            foreach (var r in ranges)
            {
                int from = Math.Max(0, (int)Math.Round(r.Start * sampleRate));
                int to = Math.Min(audio.Length, (int)Math.Round(r.End * sampleRate));
                if (to <= from)
                    continue;
                pieces.Add((from, to - from));
                total += to - from;
            }
            total += (long)gapSamples * Math.Max(0, pieces.Count - 1);
            var output = new float[total];
            int pos = 0;
            for (int p = 0; p < pieces.Count; p++)
            {
                var (from, count) = pieces[p];
                Array.Copy(audio, from, output, pos, count);
                int f = Math.Min(fadeSamples, count / 2);
                for (int i = 0; i < f; i++)
                {
                    float g = (float)i / f;
                    output[pos + i] *= g;
                    output[pos + count - 1 - i] *= g;
                }
                pos += count + (p < pieces.Count - 1 ? gapSamples : 0);
            }
            return output;
        }
    }
}
