using System;
using System.IO;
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
    /// 녹음기 화면 시험. Folderss처럼 zip을 불러 Initialize → CreateView를 팝업 창에 담고 확인한다.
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
            plugin.Manager.SetSetting("monitor", "false");   // 시험이 실제 마이크를 열지 않게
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

        /// <summary>
        /// 녹음 폴더의 WAV가 오른쪽 목록에 보이고, 쓰는 도중 종료된 파일(헤더 길이 0)은 '복구'로 고쳐진다.
        /// 모니터링을 꺼서 시험이 실제 마이크를 열지 않게 한다.
        /// </summary>
        [UiFact]
        public async Task FileList_ShowsRecordings_AndRepairsBrokenOne()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            string folder = Path.Combine(plugin.Root, "recordings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            WriteWav(Path.Combine(folder, "ok.wav"), 8000, dataBytes: 16000, declared: 16000);
            WriteWav(Path.Combine(folder, "broken.wav"), 8000, dataBytes: 8000, declared: 0);
            File.SetLastWriteTime(Path.Combine(folder, "ok.wav"), DateTime.Now.AddMinutes(-1));
            plugin.Manager.SetSetting("monitor", "false");
            plugin.Manager.SetSetting("folder", folder);
            var window = ui.Run(() => plugin.OpenView());
            try
            {
                var list = await ui.WaitFor(() => Ui.ById<ListBox>(window, "FileList"), Wait, "파일 목록");
                await ui.WaitUntil(() => list.Items.Count == 2, Wait, "파일 두 개");
                ui.Run(() =>
                {
                    Assert.True(Ui.ById<Button>(window, "RecordButton").IsEnabled);
                    Assert.False(Ui.ById<Button>(window, "PauseButton").IsEnabled);
                    Assert.False(Ui.ById<Button>(window, "StopButton").IsEnabled);
                    Assert.Equal("(2)", Ui.ById<TextBlock>(window, "FileCount").Text);
                    Ui.Select(list, 0);   // 최근 것 = broken
                });
                var repair = Ui.ById<Button>(window, "RepairButton");
                await ui.WaitUntil(() => repair.Visibility == Visibility.Visible, Wait, "복구 버튼");
                ui.Run(() => Assert.False(Ui.ById<Button>(window, "PlayButton").IsEnabled));
                _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "file-list")));
                ui.Run(() => Ui.Click(repair));
                await ui.WaitUntil(() => repair.Visibility == Visibility.Collapsed, Wait, "복구 후 버튼 숨김");
                ui.Run(() => Assert.True(Ui.ById<Button>(window, "PlayButton").IsEnabled));
                Assert.Equal(8000u, BitConverter.ToUInt32(File.ReadAllBytes(Path.Combine(folder, "broken.wav")), 40));
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() => Ui.Close(window));
            }
        }

        private static void WriteWav(string path, int sampleRate, int dataBytes, int declared)
        {
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write("RIFF".ToCharArray());
                w.Write(36 + declared);
                w.Write("WAVEfmt ".ToCharArray());
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(sampleRate);
                w.Write(sampleRate * 2);
                w.Write((short)2);
                w.Write((short)16);
                w.Write("data".ToCharArray());
                w.Write(declared);
                w.Write(new byte[dataBytes]);
            }
        }

        /// <summary>Folderss는 실행할 때마다 CreateView를 다시 불러 창을 하나 더 띄운다 — 같은 요소를 돌려주면 두 번째 창에서 WPF 예외가 난다.</summary>
        [UiFact]
        public async Task OpenTwice_EachWindowGetsItsOwnView()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            plugin.Manager.SetSetting("monitor", "false");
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

        /// <summary>테마 7종으로 바꿔 가며 캡처한다. 테마 리소스 키에 묶은 색은 따라와야 한다(예: 상태 글자색 = SecondaryText).</summary>
        [UiFact]
        public async Task Themes_FollowResourceKeys()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            plugin.Manager.SetSetting("monitor", "false");   // 시험이 실제 마이크를 열지 않게
            var window = ui.Run(() => plugin.OpenView());
            try
            {
                var body = await ui.WaitFor(() => Ui.ById<TextBlock>(window, "StateText"), Wait, "상태 글");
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
