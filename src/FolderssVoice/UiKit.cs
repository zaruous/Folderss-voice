using System;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FolderssVoice
{
    /// <summary>
    /// 화면 코드가 함께 쓰는 작은 도우미. 예전에는 화면 파일마다 같은 것이 따로 있었다(agy 코드 구조 리뷰 — 중복).
    /// 글자색은 테마 키(PrimaryText·SecondaryText)에 연결한다 — 플러그인 화면이 담기는 곳이 글자색을 물려주지 않을 수 있다.
    /// </summary>
    internal static class UiKit
    {
        /// <summary>UI 시험·접근성 도구가 찾는 이름(AutomationId)을 붙이고 그 요소를 돌려준다.</summary>
        public static T Id<T>(T element, string automationId) where T : DependencyObject
        {
            AutomationProperties.SetAutomationId(element, automationId);
            return element;
        }

        /// <summary>작은 버튼(오른쪽 여백 4). <paramref name="id"/>가 있으면 AutomationId도.</summary>
        public static Button SmallButton(string text, string tip = null, string id = null)
        {
            var b = new Button { Content = text, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 4, 0), ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
            if (id != null)
                AutomationProperties.SetAutomationId(b, id);
            return b;
        }

        /// <summary>컨트롤 앞의 이름표(흐린 글자, 가운데 맞춤).</summary>
        public static TextBlock FieldLabel(string text)
        {
            var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            return t;
        }
    }

    /// <summary>
    /// 함께 쓰는 HttpClient(소켓을 아끼려고 프로세스에 하나씩). 예전에는 화면마다 따로 만들었다.
    /// </summary>
    internal static class SharedHttp
    {
        private static readonly Lazy<HttpClient> _downloads = new Lazy<HttpClient>(() =>
        {
            // 모델 내려받기: 수백 MB라 제한 시간은 두지 않고 취소로 멈춘다
            var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("FolderssVoice/1.0");
            return http;
        });

        private static readonly Lazy<HttpClient> _requests = new Lazy<HttpClient>(() =>
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) });     // 실시간 자막 말 조각 하나(최대 12초)에 충분

        public static HttpClient Downloads { get { return _downloads.Value; } }
        public static HttpClient Requests { get { return _requests.Value; } }
    }
}
