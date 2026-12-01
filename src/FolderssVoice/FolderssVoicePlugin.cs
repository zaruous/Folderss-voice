using Folderss.Plugins;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FolderssVoice
{
    /// <summary>
    /// 플러그인 진입점. plugin.json의 "type"(네임스페이스.클래스)과 이름이 같아야 한다.
    /// public이고 인수 없는 public 생성자가 있어야 한다.
    /// </summary>
    public sealed class FolderssVoicePlugin : IFolderssPlugin
    {
        private IPluginManager _manager;

        /// <summary>처음 실행할 때 한 번 호출된다.</summary>
        public void Initialize(IPluginManager manager)
        {
            _manager = manager;

            // 설정 탭이 필요하면 여기서 등록하고 plugin.json의 "hasSettings"를 true로 바꾼다.
            // manager.AddSettingsPage(new MySettingsPage(manager));
        }

        /// <summary>
        /// ⋯ 메뉴 > 플러그인에서 실행할 때마다 호출된다. 돌려준 요소가 팝업 창의 내용이 된다.
        /// 매번 새 요소를 만들어야 한다 (이미 다른 창에 붙은 요소를 다시 돌려주면 WPF 예외).
        /// </summary>
        public FrameworkElement CreateView()
        {
            var root = new DockPanel { Margin = new Thickness(16) };

            var title = new TextBlock
            {
                Text = "녹음기",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12)
            };
            // 화면 시험(tests/FolderssVoice.UiTests)은 글 대신 AutomationId로 요소를 찾는다 — 문구를 바꿔도 시험이 깨지지 않는다.
            AutomationProperties.SetAutomationId(title, "TitleText");
            DockPanel.SetDock(title, Dock.Top);
            root.Children.Add(title);

            var body = new TextBlock
            {
                Text = "여기에 화면을 만드세요.\n플러그인 ID: " + _manager.PluginId,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(body, "BodyText");
            // 색은 고정값 대신 Folderss 테마 리소스 키에 연결한다 (테마를 바꾸면 함께 바뀜).
            body.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            root.Children.Add(body);

            return root;
        }
    }
}
