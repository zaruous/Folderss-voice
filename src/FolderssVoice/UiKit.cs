using System;
using System.Net.Http;
using FolderssVoice.Core;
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

        /// <summary>모든 버튼의 높이(메인 화면·설정 창 공통). 버튼마다 여백을 따로 주면 높이가 들쭉날쭉해진다 — 새 버튼도 이 값을 쓴다.</summary>
        public const double ButtonHeight = 28;

        /// <summary>한 줄 입력칸(TextBox·PasswordBox·ComboBox) 높이 — 버튼과 같은 줄에 놓여도 높이가 맞게.</summary>
        public const double FieldHeight = ButtonHeight;

        /// <summary>
        /// 콤보 안쪽 여백. Folderss 테마의 콤보 기본 여백(7,5)은 높이 <see cref="FieldHeight"/> 안에서 글자 아래를 자르므로 위아래를 줄인다.
        /// </summary>
        public static readonly Thickness ComboPadding = new Thickness(7, 2, 7, 2);

        /// <summary>모든 버튼의 안쪽 여백(좌우 10).</summary>
        public static readonly Thickness ButtonPadding = new Thickness(10, 0, 10, 0);

        /// <summary>작은 버튼(오른쪽 여백 4). <paramref name="id"/>가 있으면 AutomationId도.</summary>
        public static Button SmallButton(string text, string tip = null, string id = null)
        {
            var b = new Button { Content = text, Padding = ButtonPadding, Height = ButtonHeight, Margin = new Thickness(0, 0, 4, 0), ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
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
    /// Windows 프록시·인증 프록시는 본체와 같게 <see cref="ProxyHttp"/>로.
    /// </summary>
    internal static class SharedHttp
    {
        private static readonly Lazy<HttpClient> _downloads = new Lazy<HttpClient>(() =>
        {
            // 모델 내려받기: 수백 MB라 제한 시간은 두지 않고 취소로 멈춘다
            var http = ProxyHttp.Create(Timeout.InfiniteTimeSpan);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("FolderssVoice/1.0");
            return http;
        });

        private static readonly Lazy<HttpClient> _requests = new Lazy<HttpClient>(() =>
            ProxyHttp.Create(TimeSpan.FromSeconds(30)));     // 실시간 자막 말 조각 하나(최대 12초)에 충분

        public static HttpClient Downloads { get { return _downloads.Value; } }
        public static HttpClient Requests { get { return _requests.Value; } }
    }
}
