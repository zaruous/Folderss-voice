using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
                {
                    var settings = ui.Run(() => DebugSettingsWindow(plugin, window));    // Folderss 설정 창 대신: 녹음기 설정 탭 + [저장]
                    await ui.WaitUntil(() => !Ui.Windows().Contains(window), TimeSpan.FromHours(8), "디버깅 창 닫힘");
                    ui.Run(() => Ui.Close(settings));
                }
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

        /// <summary>
        /// 자막(사이드카)이 있는 녹음을 고르면 화자·줄이 보이고, 화자 이름을 바꾸면 그 화자의 모든 줄에 반영되어 저장된다.
        /// [잘라내기]는 그 화자 구간만 이어 붙인 새 WAV를 만든다. 인식 모델·작업 프로세스 없이 도는 부분만 본다.
        /// </summary>
        [UiFact]
        public async Task Transcript_RenameSpeaker_UpdatesLines_AndCutCreatesFile()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            string folder = Path.Combine(plugin.Root, "recordings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string wav = Path.Combine(folder, "meeting.wav"), sidecar = wav + ".voice.json";
            WriteWav(wav, 8000, dataBytes: 8000 * 2 * 6, declared: 8000 * 2 * 6);      // 6초
            File.WriteAllText(sidecar, "{\"version\":1,\"speakers\":[{\"id\":\"S1\",\"name\":\"화자 1\"},{\"id\":\"S2\",\"name\":\"화자 2\"}],"
                + "\"lines\":[{\"start\":0.5,\"end\":2.0,\"speaker\":\"S1\",\"text\":\"안녕하세요\"},{\"start\":2.5,\"end\":4.0,\"speaker\":\"S2\",\"text\":\"네\"},"
                + "{\"start\":4.5,\"end\":5.5,\"speaker\":\"S1\",\"text\":\"시작하죠\"}]}");
            plugin.Manager.SetSetting("monitor", "false");
            plugin.Manager.SetSetting("folder", folder);
            var window = ui.Run(() => plugin.OpenView());
            try
            {
                var files = await ui.WaitFor(() => Ui.ById<ListBox>(window, "FileList"), Wait, "파일 목록");
                await ui.WaitUntil(() => files.Items.Count == 1, Wait, "녹음 한 개");
                ui.Run(() => Ui.Select(files, 0));
                var lines = Ui.ById<ListBox>(window, "TranscriptList");
                await ui.WaitUntil(() => lines.Items.Count == 3, Wait, "자막 세 줄");
                var name = await ui.WaitFor(() => Ui.ById<TextBox>(window, "SpeakerName_S1"), Wait, "화자 1 이름 칸");
                ui.Run(() =>
                {
                    Assert.True(Ui.ById<Button>(window, "SrtButton").IsEnabled);
                    Ui.Focus(name);
                    name.Text = "김과장";
                    Ui.Press(name, Key.Enter);
                });
                await ui.WaitUntil(() => File.ReadAllText(sidecar).Contains("김과장"), Wait, "이름이 사이드카에 저장됨");
                await ui.WaitUntil(() => lines.Items.Count == 3 && Ui.FindAll<ComboBox>(lines).Count >= 3, Wait, "줄 다시 그림");
                ui.Run(() =>
                {
                    var shown = Ui.FindAll<ComboBox>(lines).Select(c => (string)((ComboBoxItem)c.SelectedItem).Content).ToList();
                    Assert.Equal(new[] { "김과장", "화자 2", "김과장" }, shown.Take(3));
                });
                _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "transcript")));

                ui.Run(() => Ui.Click(Ui.ById<Button>(window, "SpeakerCut_S1")));
                string cut = Path.Combine(folder, "meeting_김과장.wav");
                await ui.WaitUntil(() => File.Exists(cut) && files.Items.Count == 2, Wait, "잘라낸 파일");
                // 0.35~2.15초 + 무음 0.2초 + 4.35~5.65초 = 3.3초 (앞뒤 여유 0.15초씩)
                Assert.Equal(44 + (long)(3.3 * 8000) * 2, new FileInfo(cut).Length);
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() => Ui.Close(window));
            }
        }

        /// <summary>
        /// 설정 탭의 글은 모두 테마 색(PrimaryText·SecondaryText)이어야 한다. Folderss 설정 창은 탭 내용에 글자색을 물려주지 않아서,
        /// 연결하지 않은 글은 기본 검정으로 나와 어두운 테마에서 보이지 않는다(Black 테마에서 실제로 났던 문제).
        /// 글자색을 물려주지 않는 창(Foreground 지정 없음)에 담아 본다.
        /// </summary>
        [UiFact]
        public async Task SettingsPage_AllTextUsesThemeColors()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            Assert.Single(plugin.Manager.SettingsPages);
            Window window = null;
            try
            {
                window = ui.Run(() =>
                {
                    var w = new Window { Width = 640, Height = 520, Content = plugin.Manager.SettingsPages[0].CreateView(), Title = "설정 탭 시험", ShowActivated = false };
                    w.SetResourceReference(Control.BackgroundProperty, "PanelBackground");
                    w.Show();
                    return w;
                });
                await ui.WaitUntil(() => window.IsLoaded, Wait, "설정 탭 표시");
                foreach (var theme in new[] { "Black", "Light" })
                {
                    ui.Run(() =>
                    {
                        plugin.ApplyTheme(theme);
                        var allowed = new[] { "PrimaryText", "SecondaryText" }.Select(k => ((SolidColorBrush)Application.Current.FindResource(k)).Color).ToList();
                        var texts = Ui.FindAll<TextBlock>(window, t => !string.IsNullOrWhiteSpace(t.Text));
                        Assert.True(texts.Count >= 8, "설정 탭의 글 수: " + texts.Count);
                        foreach (var t in texts)
                            Assert.True(allowed.Contains(((SolidColorBrush)t.Foreground).Color), theme + " 테마에서 테마 색이 아닌 글: " + t.Text);
                        // 실시간 자막 문맥 개수: 기본 0(넣지 않음)
                        Assert.Equal(0, Ui.ById<ComboBox>(window, "LiveCaptionContext").SelectedIndex);
                        foreach (var c in new Control[] { Ui.ById<PasswordBox>(window, "ApiKey"), Ui.ById<CheckBox>(window, "ApiAllowed"), Ui.ById<TextBox>(window, "ApiUrl"), Ui.ById<ComboBox>(window, "LiveCaptionContext") })
                            Assert.Equal(allowed[0], ((SolidColorBrush)c.Foreground).Color);
                    });
                    _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "settings-" + theme)));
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

        /// <summary>
        /// 직접 써 볼 때(화면 모드): 녹음기 설정 탭을 녹음기 창 옆에 띄운다. [저장]은 Folderss 설정 창의 저장처럼 IPluginSettingsPage.Save를 부르고,
        /// 녹음기 화면은 약 2초 안에 새 설정을 읽는다. 저장한 뒤 다시 열면 저장한 값으로 시작한다(Folderss처럼 매번 새 화면).
        /// </summary>
        private static Window DebugSettingsWindow(PluginUnderTest plugin, Window owner)
        {
            var page = plugin.Manager.SettingsPages[0];
            var w = new Window { Width = 620, Height = Math.Max(600, owner.ActualHeight), Title = "녹음기 설정 (시험 호스트)", ShowActivated = false,
                Left = owner.Left + owner.ActualWidth + 8, Top = owner.Top, WindowStartupLocation = WindowStartupLocation.Manual };
            w.SetResourceReference(Control.BackgroundProperty, "PanelBackground");
            var root = new DockPanel();
            var bar = new DockPanel { Margin = new Thickness(16, 8, 16, 12) };
            var save = new Button { Content = "저장", Padding = new Thickness(16, 3, 16, 3) };
            var result = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
            result.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            save.Click += (o, e) =>
            {
                try
                {
                    page.Save();
                    result.Text = "저장함 " + DateTime.Now.ToString("HH:mm:ss");
                }
                catch (Exception ex)
                {
                    result.Text = "저장 실패: " + ex.Message;
                }
            };
            DockPanel.SetDock(save, Dock.Left);
            bar.Children.Add(save);
            bar.Children.Add(result);
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(new ScrollViewer { Content = page.CreateView(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            w.Content = root;
            w.Show();
            return w;
        }

        /// <summary>녹음기 설정 탭을 시험 창에 띄운다(Folderss 설정 창 대신).</summary>
        private static Window SettingsWindow(PluginUnderTest plugin)
        {
            var w = new Window { Width = 640, Height = 720, Content = new ScrollViewer { Content = plugin.Manager.SettingsPages[0].CreateView() }, Title = "녹음기 설정 시험", ShowActivated = false };
            w.SetResourceReference(Control.BackgroundProperty, "PanelBackground");
            w.Show();
            return w;
        }

        /// <summary>
        /// 실시간 자막 스위치(서버 엔진): 외부 인식 서버가 없거나 전송을 허용하지 않으면 비활성(이유는 툴팁), 저장해 둔 "켜짐"도 지운다.
        /// 서버를 넣고 허용하면 켤 수 있지만 저절로 켜지지는 않는다. 모니터링을 꺼 두어 실제로는 아무것도 보내지 않는다.
        /// </summary>
        [UiFact]
        public async Task LiveCaption_Toggle_EnabledOnlyWithAllowedServer()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            var m = plugin.Manager;
            m.SetSetting("monitor", "false");
            m.SetSetting("liveCaption.engine", "server");
            Window window = null;
            try
            {
                // 1) 서버 없음 + 예전에 켜 둔 값 → 비활성, 꺼짐, 저장값도 false
                m.SetSetting("api.url", null);
                m.SetSetting("api.allowed", null);
                m.SetSetting("liveCaption", "true");
                window = ui.Run(() => plugin.OpenView());
                var toggle = await ui.WaitFor(() => Ui.ById<CheckBox>(window, "LiveCaptionToggle"), Wait, "실시간 자막 스위치");
                ui.Run(() =>
                {
                    Assert.False(toggle.IsEnabled);
                    Assert.NotEqual(true, toggle.IsChecked);
                    Assert.Contains("서버", toggle.ToolTip as string);
                    Assert.NotNull(Ui.ById<ScrollViewer>(window, "LiveCaptionList"));
                    Assert.False(Ui.ById<Button>(window, "LiveCaptionCopy").IsEnabled);
                });
                Assert.Equal("false", m.GetSetting("liveCaption"));
                ui.Run(() => Ui.Close(window));

                // 2) 주소는 있지만 허용 안 함 → 비활성
                m.SetSetting("api.url", "http://127.0.0.1:9/v1");
                m.SetSetting("api.allowed", "false");
                window = ui.Run(() => plugin.OpenView());
                toggle = await ui.WaitFor(() => Ui.ById<CheckBox>(window, "LiveCaptionToggle"), Wait, "스위치");
                ui.Run(() =>
                {
                    Assert.False(toggle.IsEnabled);
                    Assert.Contains("허용", toggle.ToolTip as string);
                });
                ui.Run(() => Ui.Close(window));

                // 3) 허용 → 켤 수 있지만 꺼진 채로 열린다. 켜면 저장되고 상태 줄에 보내는 곳을 알린다
                m.SetSetting("api.allowed", "true");
                window = ui.Run(() => plugin.OpenView());
                toggle = await ui.WaitFor(() => Ui.ById<CheckBox>(window, "LiveCaptionToggle"), Wait, "스위치");
                ui.Run(() =>
                {
                    Assert.True(toggle.IsEnabled);
                    Assert.NotEqual(true, toggle.IsChecked);
                    Ui.ClickToggle(toggle);
                });
                await ui.WaitUntil(() => m.GetSetting("liveCaption") == "true", Wait, "켜짐 저장");
                ui.Run(() =>
                {
                    Assert.Contains("127.0.0.1:9", Ui.ById<TextBlock>(window, "StatusText").Text);
                    // 모니터링이 꺼져 있으므로 보내지 않는다
                    Assert.Contains("멈춤", Ui.ById<TextBlock>(window, "LiveCaptionState").Text);
                });
                _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "live-caption")));
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() => Ui.Close(window));
                m.SetSetting("liveCaption", null);
                m.SetSetting("liveCaption.engine", null);
                m.SetSetting("api.url", null);
                m.SetSetting("api.allowed", null);
            }
        }

        /// <summary>
        /// 실시간 자막 기본 엔진은 이 PC(허용 불필요). 화면에는 스위치만 있고 엔진·보정·[모델 받기]·[테스트]는 설정 탭에 있다.
        /// 모델이 없으면 스위치가 꺼진 채(툴팁에 설정 안내) 설정 탭에 [모델 받기]가 보이고(누르지는 않음 — 실제로 내려받음),
        /// 저장해 둔 "켜짐"은 지우지 않는다(허용 문제가 아니므로). 모델 파일이 생기면 스위치를 켤 수 있다.
        /// 모델은 크기만 맞춘 빈 파일로 흉내 낸다(시작 전 확인은 크기만 봄). 모니터링을 꺼 두어 작업 프로세스는 띄우지 않는다.
        /// </summary>
        [UiFact]
        public async Task LiveCaption_LocalEngine_NeedsModel_ThenEnabled()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            var m = plugin.Manager;
            m.SetSetting("monitor", "false");
            m.SetSetting("liveCaption.engine", null);
            m.SetSetting("liveCaption", "true");
            m.SetSetting("api.url", null);
            m.SetSetting("api.allowed", null);
            m.SetSetting("dictation.windowsAllowed", null);
            string models = Path.Combine(m.DataDirectory, "models");
            Window window = null;
            try
            {
                window = ui.Run(() => plugin.OpenView());
                var toggle = await ui.WaitFor(() => Ui.ById<CheckBox>(window, "LiveCaptionToggle"), Wait, "실시간 자막 스위치");
                ui.Run(() =>
                {
                    Assert.Null(Ui.ById<ComboBox>(window, "LiveCaptionEngine"));             // 화면에는 스위치만
                    Assert.Null(Ui.ById<Button>(window, "LiveCaptionDownloadModel"));
                    Assert.False(toggle.IsEnabled);
                    Assert.Contains("설정", toggle.ToolTip as string);
                    Assert.Contains("모델", toggle.ToolTip as string);
                });
                Assert.Equal("true", m.GetSetting("liveCaption"));
                ui.Run(() => Ui.Close(window));

                window = ui.Run(() => SettingsWindow(plugin));
                await ui.WaitUntil(() => window.IsLoaded, Wait, "설정 탭 표시");
                ui.Run(() =>
                {
                    var engine = Ui.ById<ComboBox>(window, "LiveCaptionEngine");
                    Assert.StartsWith("이 PC", engine.SelectedItem.ToString());
                    Assert.Contains("Whisper", Ui.ById<ComboBox>(window, "LiveCaptionRefine").SelectedItem.ToString());   // 기본 보정
                    Assert.True(Ui.ById<Button>(window, "LiveCaptionDownloadModel").IsVisible);
                    Assert.True(Ui.ById<Button>(window, "LiveCaptionTest").IsVisible);
                    Assert.Contains("ko-streaming", Ui.ById<TextBlock>(window, "LiveCaptionModelState").Text);
                });
                ui.Run(() => Ui.Close(window));

                Directory.CreateDirectory(models);
                foreach (var name in new[] { ("ko-streaming-encoder.int8.onnx", 126968852L), ("ko-streaming-decoder.onnx", 11309084L), ("ko-streaming-joiner.int8.onnx", 2581421L), ("ko-streaming-tokens.txt", 60246L) })
                    using (var f = File.Create(Path.Combine(models, name.Item1)))
                        f.SetLength(name.Item2);
                window = ui.Run(() => plugin.OpenView());
                toggle = await ui.WaitFor(() => Ui.ById<CheckBox>(window, "LiveCaptionToggle"), Wait, "스위치");
                ui.Run(() =>
                {
                    Assert.True(toggle.IsEnabled);
                    Assert.True(toggle.IsChecked == true);          // 저장해 둔 켜짐이 살아난다
                    Assert.Contains("멈춤", Ui.ById<TextBlock>(window, "LiveCaptionState").Text);     // 모니터링이 꺼져 있어 듣지 않는다
                    Assert.DoesNotContain("+ 보정", toggle.ToolTip as string);                          // Whisper 모델이 없어 보정 없이 받아씀
                });
                _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "live-caption-local")));
                ui.Run(() => Ui.Close(window));

                // 설정 탭: 스트리밍 모델은 있고 보정(Whisper) 모델만 없음 → [모델 받기]가 Whisper 파일을 안내. 보정 없음을 고르면 준비됨
                window = ui.Run(() => SettingsWindow(plugin));
                await ui.WaitUntil(() => window.IsLoaded, Wait, "설정 탭 표시");
                ui.Run(() =>
                {
                    var state = Ui.ById<TextBlock>(window, "LiveCaptionModelState");
                    Assert.Contains("whisper-small", state.Text);
                    Assert.DoesNotContain("ko-streaming", state.Text);
                    var refine = Ui.ById<ComboBox>(window, "LiveCaptionRefine");
                    refine.SelectedIndex = 0;       // 보정 없음
                    Assert.Contains("준비됨", state.Text);
                    Assert.False(Ui.ById<Button>(window, "LiveCaptionDownloadModel").IsVisible);
                });
                Assert.Empty(ui.TakeErrors());
            }
            finally
            {
                ui.Run(() => Ui.Close(window));
                m.SetSetting("liveCaption", null);
                if (Directory.Exists(models))
                    foreach (var f in Directory.GetFiles(models, "ko-streaming-*"))
                        File.Delete(f);
            }
        }

        /// <summary>
        /// 화면 틀: 음성 관리자로 열리고, 받아쓰기로 바꾸면 음성 관리자는 접힌다. 받아쓰기 탭은 Win+H 버튼과 글 칸뿐이다
        /// (플러그인 받아쓰기 엔진은 음성 관리자 실시간 자막으로 옮김).
        /// </summary>
        [UiFact]
        public async Task Shell_SwitchesToDictation_WinHOnly()
        {
            var ui = UiThread.Instance;
            var plugin = PluginUnderTest.Load(ui);
            var m = plugin.Manager;
            m.SetSetting("monitor", "false");
            m.SetSetting("api.url", null);
            m.SetSetting("api.allowed", null);
            m.SetSetting("dictation.windowsAllowed", null);
            var window = ui.Run(() => plugin.OpenView());
            try
            {
                var dictTab = await ui.WaitFor(() => Ui.ById<RadioButton>(window, "ShellDictationTab"), Wait, "받아쓰기 탭");
                ui.Run(() =>
                {
                    Assert.True(Ui.ById<RadioButton>(window, "ShellRecorderTab").IsChecked == true);
                    Assert.True(Ui.ById<Button>(window, "RecordButton").IsVisible);
                    Ui.ClickToggle(dictTab);
                });
                var voice = await ui.WaitFor(() => Ui.ById<Button>(window, "DictationVoiceTyping"), Wait, "Win+H 버튼");
                await ui.WaitUntil(() => voice.IsVisible, Wait, "받아쓰기 화면 표시");
                ui.Run(() =>
                {
                    Assert.False(Ui.ById<Button>(window, "RecordButton").IsVisible);
                    Assert.Null(Ui.ById<Button>(window, "DictationStart"));
                    Assert.Null(Ui.ById<ComboBox>(window, "DictationEngine"));
                    Assert.Contains("실시간 자막", Ui.ById<TextBlock>(window, "DictationStatus").Text);
                    Assert.True(Ui.ById<TextBox>(window, "DictationText").AcceptsReturn);
                    // Win+H는 Windows 기능을 켜기만 하므로 플러그인 허용 설정과 무관하게 쓸 수 있다(누르지는 않음 — 실제 키가 나감)
                    Assert.True(Ui.ById<Button>(window, "DictationVoiceTyping").IsEnabled);
                });
                _out.WriteLine("캡처: " + ui.Run(() => Ui.Snap(window, plugin.ShotFolder, "dictation")));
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
