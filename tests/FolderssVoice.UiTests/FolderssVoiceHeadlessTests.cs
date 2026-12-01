using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FolderssVoice.UiTests.Headless;
using Xunit;
using Xunit.Abstractions;

namespace FolderssVoice.UiTests
{
    /// <summary>
    /// 플러그인 화면 시험(템플릿 예시). Folderss처럼 zip을 불러 Initialize → CreateView를 팝업 창에 담고 확인한다.
    /// 화면을 바꾸면 이 파일을 고치거나 새 시험 파일을 더한다. 캡처 경로는 시험 출력("캡처: …")에 나온다.
    /// </summary>
    public class FolderssVoiceHeadlessTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
        private readonly ITestOutputHelper _out;

        public FolderssVoiceHeadlessTests(ITestOutputHelper output)
        {
            _out = output;
        }

        /// <summary>
        /// 디버깅 진입점: Visual Studio 테스트 탐색기에서 이 시험을 [디버그]로 실행하면 플러그인 창이 화면에 뜨고, 창을 닫을 때까지 기다린다.
        /// 그동안 플러그인 코드에 건 중단점에 걸린다(Folderss에 등록·재시작하지 않아도 된다). 숨은 데스크톱에서는 열고 캡처만 하고 닫는다.
        /// </summary>
        [UiFact]
        public async Task OpenView()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            var window = ui.Run(() => plugin.OpenView());
            try
            {
                await ui.WaitUntil(() => window.IsLoaded, Wait, "플러그인 창 표시");
                _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "open-view")));
                if (HeadlessEnvironment.Debugging)
                    await ui.WaitUntil(() => !Ui.Windows().Contains(window), TimeSpan.FromHours(8), "디버깅 창 닫힘");
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() => Ui.Close(window));
            }
        }

        /// <summary>예시: AutomationId로 요소를 찾아 글을 본다. 화면을 바꾸면 이 시험을 새 화면에 맞게 고친다.</summary>
        [UiFact]
        public async Task View_ShowsPluginId()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            var window = ui.Run(() => plugin.OpenView());
            try
            {
                var body = await ui.WaitFor(() => Ui.ById<TextBlock>(window, "BodyText"), Wait, "본문");
                ui.Run(() =>
                {
                    Assert.False(string.IsNullOrEmpty(Ui.ById<TextBlock>(window, "TitleText").Text));
                    Assert.Contains("플러그인 ID: " + plugin.Id, body.Text);
                });
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() => Ui.Close(window));
            }
        }

        /// <summary>Folderss는 실행할 때마다 CreateView를 다시 불러 창을 하나 더 띄운다 — 같은 요소를 돌려주면 두 번째 창에서 WPF 예외가 난다.</summary>
        [UiFact]
        public async Task OpenTwice_EachWindowGetsItsOwnView()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            Window first = null, second = null;
            try
            {
                first = ui.Run(() => plugin.OpenView());
                second = ui.Run(() => plugin.OpenView());
                await ui.WaitUntil(() => first.IsLoaded && second.IsLoaded, Wait, "두 창 표시");
                ui.Run(() => Assert.NotSame(first.Content, second.Content));
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() => Ui.Close(first, second));
            }
        }

        /// <summary>테마 7종으로 바꿔 가며 캡처한다. 테마 리소스 키에 묶은 색은 따라와야 한다(예: 본문 글자색 = SecondaryText).</summary>
        [UiFact]
        public async Task Themes_FollowResourceKeys()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            var window = ui.Run(() => plugin.OpenView());
            try
            {
                var body = await ui.WaitFor(() => Ui.ById<TextBlock>(window, "BodyText"), Wait, "본문");
                foreach (var theme in UiThread.Themes)
                {
                    ui.Run(() =>
                    {
                        plugin.ApplyTheme(theme);
                        Assert.Equal(theme, plugin.Manager.GetAppSettings()["theme"]);
                        var expected = ((SolidColorBrush)Application.Current.FindResource("SecondaryText")).Color;
                        Assert.Equal(expected, ((SolidColorBrush)body.Foreground).Color);
                    });
                    _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "theme-" + theme)));
                }
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() =>
                {
                    plugin.ApplyTheme("Black");
                    Ui.Close(window);
                });
            }
        }
    }
}
