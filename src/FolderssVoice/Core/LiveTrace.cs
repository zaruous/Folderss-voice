using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 개발용 실시간 자막 추적 로그. 디버거가 붙었거나 환경 변수 <c>FOLDERSS_VOICE_TRACE=1</c>일 때만 켜진다
    /// (시험 호스트 화면 모드 <c>FOLDERSS_UI_INTERACTIVE=1</c>는 이 변수를 켠다). 꺼져 있으면 아무것도 하지 않는다.
    /// 파일: <c>&lt;플러그인 데이터&gt;\logs\live-trace-yyyyMMdd-HHmmss.log</c> — 실행할 때마다 새로, 줄마다 시각(밀리초)과 분류.
    /// 지켜보기: <c>Get-Content &lt;파일&gt; -Wait -Tail 30</c>.
    /// 소리 자체는 남기지 않는다(글·시간·개수만). 받아쓴 글은 남는다 — 개발용이라 사용자 화면에는 노출하지 않는다.
    /// </summary>
    public static class LiveTrace
    {
        public const string EnvVar = "FOLDERSS_VOICE_TRACE";
        private static readonly object Gate = new object();
        private static StreamWriter _writer;
        private static string _folder;

        public static bool Enabled
        {
            get { return Debugger.IsAttached || Environment.GetEnvironmentVariable(EnvVar) == "1"; }
        }

        /// <summary>지금 쓰는 파일(아직 안 열었으면 null).</summary>
        public static string FilePath { get; private set; }

        /// <summary>로그 폴더를 정한다(플러그인 데이터 폴더). 파일은 처음 쓸 때 연다.</summary>
        public static void Init(string dataDirectory)
        {
            if (!string.IsNullOrEmpty(dataDirectory))
                _folder = Path.Combine(dataDirectory, "logs");
        }

        /// <summary>한 줄 남긴다. 분류 예: engine, worker, queue, caption, revise, ui.</summary>
        public static void Write(string category, string text)
        {
            if (!Enabled || _folder == null)
                return;
            lock (Gate)
            {
                try
                {
                    if (_writer == null)
                    {
                        Directory.CreateDirectory(_folder);
                        FilePath = Path.Combine(_folder, "live-trace-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
                        _writer = new StreamWriter(new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
                    }
                    _writer.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [" + category + "] " + text);
                }
                catch (Exception)
                {
                    // 추적 로그 실패는 기능에 영향을 주지 않는다(개발용)
                }
            }
        }
    }
}
