using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderssVoice.Core
{
    /// <summary>Windows 음성 인식 언어 하나(예: ko-KR, "한국어").</summary>
    public sealed class DictationLanguage
    {
        public string Tag { get; set; }
        public string Name { get; set; }
        public override string ToString() { return string.IsNullOrEmpty(Name) || Name == Tag ? Tag : Name + " (" + Tag + ")"; }
    }

    /// <summary>
    /// 받아쓰기 작업 프로세스(FolderssVoice.Dictation.exe) ↔ 플러그인 메시지. 표준 출력 한 줄에 JSON 하나.
    /// 작업 프로세스 → 플러그인: languages(설치된 음성 인식 언어), ready, partial(말하는 중 추측), final(확정 글),
    /// state(다시 시작 중 등 안내), error(code: privacy·language·microphone·other, fatal이면 멈춤).
    /// 플러그인 → 작업 프로세스: 표준 입력에 "stop" 한 줄(또는 입력 닫기).
    /// </summary>
    public sealed class DictationMessage
    {
        public const string Languages = "languages", Ready = "ready", Partial = "partial", Final = "final", State = "state", Error = "error";
        /// <summary>이 PC 엔진 2단계: 앞서 낸 final(같은 <see cref="Id"/>)의 글을 더 정확한 모델의 글로 바꾼다.</summary>
        public const string Revise = "revise";
        public const string CodePrivacy = "privacy", CodeLanguage = "language", CodeMicrophone = "microphone", CodeOther = "other";

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public string Type { get; set; }
        public string Text { get; set; }
        public string Code { get; set; }
        public bool Fatal { get; set; }
        /// <summary>languages: 받아쓰기(자유 문장)를 지원하는 설치된 언어.</summary>
        public List<DictationLanguage> Items { get; set; }
        /// <summary>languages: Windows 설정의 음성 언어.</summary>
        public string System { get; set; }
        /// <summary>final(이 PC 엔진): 말 덩어리 시작·끝, 입력 소리 기준 초. 시작은 글이 처음 나온 때라 실제 말 시작보다 조금 늦다. 다른 엔진은 없음.</summary>
        public double? Start { get; set; }
        public double? End { get; set; }
        /// <summary>final·revise(이 PC 엔진): 말 덩어리 번호(1부터). revise는 같은 번호의 final 글을 바꾼다.</summary>
        public int? Id { get; set; }

        public string ToLine()
        {
            return JsonSerializer.Serialize(this, Json);
        }

        /// <summary>한 줄을 읽는다. JSON이 아니거나 type이 없으면 null(작업 프로세스가 쓴 다른 출력은 무시).</summary>
        public static DictationMessage Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart()[0] != '{')
                return null;
            try
            {
                var m = JsonSerializer.Deserialize<DictationMessage>(line, Json);
                return m == null || string.IsNullOrEmpty(m.Type) ? null : m;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static DictationMessage MakeError(string code, string text, bool fatal)
        {
            return new DictationMessage { Type = Error, Code = code, Text = text, Fatal = fatal };
        }
    }

    /// <summary>받아쓰기 글 다루기(엔진과 무관).</summary>
    public static class DictationText
    {
        /// <summary>확정된 글 한 덩어리를 이어 붙일 때 앞에 넣을 구분: 앞 글이 있고 줄바꿈으로 끝나지 않으면 줄바꿈.</summary>
        public static string Separator(string existing)
        {
            return string.IsNullOrEmpty(existing) || existing.EndsWith("\n", StringComparison.Ordinal) ? "" : "\r\n";
        }

        /// <summary>
        /// 쓸 언어를 고른다: 저장해 둔 값이 설치돼 있으면 그것, 아니면 한국어(ko-KR), 아니면 Windows 음성 언어, 아니면 첫째.
        /// 설치된 언어가 없으면 null. 대소문자는 구분하지 않는다.
        /// </summary>
        public static string ChooseLanguage(string saved, IEnumerable<DictationLanguage> available, string system)
        {
            var tags = (available ?? Enumerable.Empty<DictationLanguage>()).Where(l => !string.IsNullOrEmpty(l?.Tag)).Select(l => l.Tag).ToList();
            foreach (var want in new[] { saved, "ko-KR", system })
            {
                var hit = tags.FirstOrDefault(t => string.Equals(t, want, StringComparison.OrdinalIgnoreCase));
                if (hit != null)
                    return hit;
            }
            return tags.FirstOrDefault();
        }
    }
}
