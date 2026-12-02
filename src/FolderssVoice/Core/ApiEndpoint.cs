using System;

namespace FolderssVoice.Core
{
    /// <summary>외부 인식 서버(OpenAI 호환 /v1/audio/transcriptions) 주소 다루기.</summary>
    public static class ApiEndpoint
    {
        public const string Suffix = "/audio/transcriptions";

        /// <summary>
        /// 사용자가 적은 주소를 요청 주소로 바꾼다. "http://서버:11800/v1"처럼 기준 주소를 적으면 뒤에 /audio/transcriptions를 붙이고,
        /// 전체 주소를 적었으면 그대로 쓴다. http·https 절대 주소가 아니면 null과 <paramref name="problem"/>.
        /// </summary>
        public static string Normalize(string input, out string problem)
        {
            problem = null;
            string text = (input ?? "").Trim();
            if (text.Length == 0)
            {
                problem = "서버 주소를 입력하세요.";
                return null;
            }
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
            {
                problem = "서버 주소는 http:// 또는 https://로 시작해야 합니다. 예: http://서버:11800/v1";
                return null;
            }
            if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
            {
                problem = "서버 주소에 ?, #, 사용자 이름을 넣을 수 없습니다.";
                return null;
            }
            string path = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) ? path : path + Suffix;
        }

        /// <summary>화면에 보일 대상: 호스트[:포트].</summary>
        public static string HostOf(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : url;
        }
    }
}
