using System;
using System.Linq;

namespace FolderssVoice.Core
{
    /// <summary>
    /// 콘텐츠 언어: 영상·회의에서 말하는 언어(설정 > 녹음기 > [언어] 탭). 받아쓰기(실시간 자막·자막 만들기)가 이 값을 쓴다.
    /// 설정에는 짧은 코드(<see cref="Korean"/> 등)로 저장하고, 값이 없거나 모르는 값이면 한국어로 본다.
    /// 엔진마다 '자동 감지' 표기가 달라 <see cref="ForServer"/>·<see cref="ForWhisper"/>·<see cref="ForSenseVoice"/>로 바꿔 넘긴다.
    /// </summary>
    public static class ContentLanguage
    {
        /// <summary>설정 키(평평한 문자열 사전). 나중에 들어올 "번역 대상 언어"는 별도 키로 둔다.</summary>
        public const string SettingKey = "content.language";

        public const string Korean = "ko", English = "en", Japanese = "ja", Chinese = "zh", Auto = "auto";

        public const string Default = Korean;

        /// <summary>설정 창 콤보에 보일 순서와 이름.</summary>
        public static readonly (string Code, string Label)[] Choices =
        {
            (Korean, "한국어 (기본)"),
            (English, "영어"),
            (Japanese, "일본어"),
            (Chinese, "중국어"),
            (Auto, "자동 감지"),
        };

        /// <summary>저장된 값 → 아는 코드(대소문자·앞뒤 공백 무시). 비었거나 모르는 값이면 한국어.</summary>
        public static string Normalize(string raw)
        {
            string v = (raw ?? "").Trim().ToLowerInvariant();
            return Choices.Any(c => c.Code == v) ? v : Default;
        }

        /// <summary>설정 읽기 함수로 값을 읽는다. 읽다가 예외가 나면 한국어.</summary>
        public static string Get(Func<string, string> getSetting)
        {
            try { return Normalize(getSetting?.Invoke(SettingKey)); }
            catch (Exception) { return Default; }
        }

        /// <summary>표시 이름(예: "영어"). 기본 표시 "(기본)"은 뺀다.</summary>
        public static string Label(string code)
        {
            string c = Normalize(code);
            return Choices.First(x => x.Code == c).Label.Replace(" (기본)", "");
        }

        /// <summary>한국어 전용 모델(스트리밍 Zipformer)을 쓸 수 있는 언어인가.</summary>
        public static bool IsKorean(string code) { return Normalize(code) == Korean; }

        // 아래 변환은 작업 프로세스의 --lang에도 쓴다. 목록 밖 코드(예: 시험에서 넘긴 fr)는 그대로 둔다 — 빈 값만 한국어로 본다.

        /// <summary>OpenAI 호환 서버의 language 값: 자동 감지면 빈 문자열(폼에서 빼서 서버가 감지).</summary>
        public static string ForServer(string code) { string c = Code(code); return c == Auto ? "" : c; }

        /// <summary>sherpa-onnx Whisper의 Language: 빈 문자열이면 소리에서 언어를 감지한다("auto"는 받지 않는다).</summary>
        public static string ForWhisper(string code) { string c = Code(code); return c == Auto ? "" : c; }

        /// <summary>sherpa-onnx SenseVoice의 Language: auto·zh·en·ja·ko·yue를 받는다(빈 값도 auto).</summary>
        public static string ForSenseVoice(string code) { return Code(code); }

        private static string Code(string raw)
        {
            string v = (raw ?? "").Trim().ToLowerInvariant();
            return v.Length == 0 ? Default : v;
        }
    }
}
