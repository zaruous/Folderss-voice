using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FolderssVoice.Core
{
    /// <summary>녹음 폴더의 WAV 한 개 정보.</summary>
    public sealed class RecordingInfo
    {
        public string Path { get; set; }
        public string Name { get { return System.IO.Path.GetFileNameWithoutExtension(Path); } }
        public long SizeBytes { get; set; }
        public DateTime Modified { get; set; }
        /// <summary>읽을 수 있는 PCM WAV인가. 아니면 나머지 값은 의미 없음.</summary>
        public bool Valid { get; set; }
        public int SampleRate { get; set; }
        public int Channels { get; set; }
        public int BitsPerSample { get; set; }
        /// <summary>IEEE float 샘플인가(format 3).</summary>
        public bool IsFloat { get; set; }
        /// <summary>한 프레임(모든 채널)의 바이트 수.</summary>
        public int BlockAlign { get { return Channels * BitsPerSample / 8; } }
        public long DataOffset { get; set; }
        /// <summary>헤더에 적힌 data 길이.</summary>
        public long DeclaredDataBytes { get; set; }
        /// <summary>파일에 실제로 있는 data 길이(블록 정렬에 맞춰 내림).</summary>
        public long ActualDataBytes { get; set; }
        /// <summary>헤더 길이가 실제와 다르다 — 쓰는 도중 종료된 파일. <see cref="RecordingFiles.Repair"/>로 고친다.</summary>
        public bool NeedsRepair { get { return Valid && DeclaredDataBytes != ActualDataBytes; } }

        public TimeSpan Duration
        {
            get
            {
                int block = Channels * BitsPerSample / 8;
                if (!Valid || SampleRate <= 0 || block <= 0)
                    return TimeSpan.Zero;
                return TimeSpan.FromSeconds((double)ActualDataBytes / block / SampleRate);
            }
        }
    }

    /// <summary>녹음 파일 이름 짓기·목록·헤더 검사·복구.</summary>
    public static class RecordingFiles
    {
        public const string Extension = ".wav";

        public static string DefaultFolder()
        {
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Folderss Recordings");
        }

        /// <summary>녹음_yyyyMMdd_HHmmss.wav. 같은 이름이 있으면 _2, _3 …을 붙인다(같은 초에 두 창에서 녹음해도 겹치지 않게).</summary>
        public static string NewPath(string folder, DateTime now)
        {
            string stem = "녹음_" + now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string path = System.IO.Path.Combine(folder, stem + Extension);
            for (int n = 2; File.Exists(path); n++)
                path = System.IO.Path.Combine(folder, stem + "_" + n + Extension);
            return path;
        }

        /// <summary>폴더의 .wav를 최근 것부터. <paramref name="exclude"/>(지금 쓰는 파일)는 뺀다.</summary>
        public static List<RecordingInfo> List(string folder, string exclude = null)
        {
            if (!Directory.Exists(folder))
                return new List<RecordingInfo>();
            return Directory.EnumerateFiles(folder, "*" + Extension)
                .Where(p => exclude == null || !string.Equals(p, exclude, StringComparison.OrdinalIgnoreCase))
                .Select(Inspect)
                .OrderByDescending(i => i.Modified)
                .ToList();
        }

        /// <summary>헤더를 읽는다. 읽지 못하면 Valid=false(예외를 던지지 않음 — 다른 프로그램이 잠근 파일 등).</summary>
        public static RecordingInfo Inspect(string path)
        {
            var info = new RecordingInfo { Path = path };
            try
            {
                var fi = new FileInfo(path);
                info.SizeBytes = fi.Length;
                info.Modified = fi.LastWriteTime;
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    ReadHeader(s, info);
            }
            catch (IOException) { info.Valid = false; }
            catch (UnauthorizedAccessException) { info.Valid = false; }
            return info;
        }

        private static void ReadHeader(Stream s, RecordingInfo info)
        {
            var r = new BinaryReader(s, Encoding.ASCII);
            if (s.Length < 12 || Tag(r) != "RIFF")
                return;
            r.ReadUInt32();
            if (Tag(r) != "WAVE")
                return;
            bool haveFmt = false;
            while (s.Position + 8 <= s.Length)
            {
                string id = Tag(r);
                long size = r.ReadUInt32();
                long body = s.Position;
                if (id == "fmt ")
                {
                    if (size < 16)
                        return;
                    short format = r.ReadInt16();
                    info.Channels = r.ReadInt16();
                    info.SampleRate = r.ReadInt32();
                    r.ReadInt32();
                    r.ReadInt16();
                    info.BitsPerSample = r.ReadInt16();
                    // 1 = PCM, 3 = IEEE float, 0xFFFE = Extensible(PCM으로 가정). 그 밖(압축)은 목록에만 보이고 재생·복구하지 않는다.
                    info.IsFloat = format == 3;
                    haveFmt = format == 1 || format == 3 || format == unchecked((short)0xFFFE);
                }
                else if (id == "data")
                {
                    if (!haveFmt || info.Channels <= 0 || info.BitsPerSample <= 0)
                        return;
                    int block = info.Channels * info.BitsPerSample / 8;
                    info.DataOffset = body;
                    info.DeclaredDataBytes = size;
                    long available = s.Length - body;
                    // 쓰다 멈춘 파일은 헤더 값이 0이거나 실제보다 작다(뒤에 오디오가 더 있음). 헤더 값이 더 크면 파일이 잘린 것.
                    // 다른 프로그램이 만든 WAV는 data 뒤에 LIST 같은 청크가 올 수 있다 — 그때는 헤더 값이 맞다.
                    long actual = available;
                    if (size > 0 && size < available && IsChunkAt(s, body + size + (size & 1)))
                        actual = size;
                    info.ActualDataBytes = actual - actual % block;
                    info.Valid = true;
                    return;
                }
                s.Position = body + size + (size & 1);
            }
        }

        /// <summary>그 위치에 청크 머리(영문·숫자·공백 4글자 + 길이)가 있는가.</summary>
        private static bool IsChunkAt(Stream s, long position)
        {
            if (position + 8 > s.Length)
                return false;
            s.Position = position;
            for (int i = 0; i < 4; i++)
            {
                int c = s.ReadByte();
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == ' ';
                if (!ok)
                    return false;
            }
            return true;
        }

        private static string Tag(BinaryReader r)
        {
            return new string(r.ReadChars(4));
        }

        /// <summary>헤더의 RIFF·data 길이를 실제 파일 길이에 맞춘다. data가 마지막 청크인 파일(이 플러그인이 만든 파일)만 대상.</summary>
        public static void Repair(string path)
        {
            var info = Inspect(path);
            if (!info.Valid)
                throw new InvalidDataException("WAV 헤더를 읽을 수 없습니다: " + path);
            if (!info.NeedsRepair)
                return;
            using (var s = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                long end = info.DataOffset + info.ActualDataBytes;
                if (s.Length > end)
                    s.SetLength(end);   // 블록 중간에서 끊긴 꼬리 바이트 제거
                var w = new BinaryWriter(s);
                s.Position = 4;
                w.Write((uint)(s.Length - 8));
                s.Position = info.DataOffset - 4;
                w.Write((uint)info.ActualDataBytes);
                w.Flush();
            }
        }

        /// <summary>새 이름(확장자 없이)이 쓸 수 있는지. 문제가 있으면 사용자에게 보일 문구, 없으면 null.</summary>
        public static string ValidateNewName(string folder, string currentPath, string newName)
        {
            newName = (newName ?? "").Trim();
            if (newName.Length == 0)
                return "이름을 입력하세요.";
            if (newName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || newName.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                return "파일 이름에 쓸 수 없는 문자가 있습니다: \\ / : * ? \" < > |";
            string target = System.IO.Path.Combine(folder, newName + Extension);
            if (!string.Equals(target, currentPath, StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                return "같은 이름의 파일이 이미 있습니다.";
            return null;
        }
    }
}
