using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Folderss.Plugins;

namespace FolderssVoice.UiTests.Headless
{
    /// <summary>
    /// 시험할 플러그인(프로세스에 하나 — Folderss처럼 한 번 로드). zip을 풀어 Folderss와 같은 <see cref="PluginLoadContext"/>로 부르고
    /// <see cref="IFolderssPlugin.Initialize"/>에 시험용 <see cref="TestPluginManager"/>를 준다. 플러그인 형식은 다른 로드 컨텍스트에 있으므로
    /// 시험은 WPF 기본 형식·이름·AutomationId로만 화면을 찾는다(내부 형식을 직접 쓰지 않음 — Folderss 안과 같은 조건).
    /// </summary>
    internal sealed class PluginUnderTest
    {
        private static PluginUnderTest _instance;
        private static readonly object Gate = new object();

        private PluginUnderTest(UiThread ui)
        {
            Root = Path.Combine(HeadlessEnvironment.WorkFolder, "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            PluginDirectory = Path.Combine(Root, "plugin");
            ZipFile.ExtractToDirectory(HeadlessEnvironment.PluginZip, PluginDirectory);
            using (var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(PluginDirectory, "plugin.json"))))
            {
                Id = manifest.RootElement.GetProperty("id").GetString();
                Title = manifest.RootElement.GetProperty("name").GetString();
                var assemblyPath = Path.Combine(PluginDirectory, manifest.RootElement.GetProperty("assembly").GetString());
                Context = new PluginLoadContext(Id, assemblyPath);
                Assembly = Context.LoadFromAssemblyPath(assemblyPath);
                var type = Assembly.GetType(manifest.RootElement.GetProperty("type").GetString(), true);
                // 화면 모드(직접 써 볼 때)는 설정을 실행 사이에 이어 쓴다(외부 서버·장치 선택 등을 매번 다시 넣지 않게).
                // 숨은 데스크톱 자동 시험은 늘 빈 설정으로 시작한다.
                Manager = new TestPluginManager(Id, PluginDirectory, Path.Combine(Root, "plugin-data"),
                    HeadlessEnvironment.Debugging ? InteractiveSettingsFile : null);
                if (HeadlessEnvironment.Debugging)
                {
                    ShareFolderssModels(Id, Path.Combine(Root, "plugin-data"));
                    Environment.SetEnvironmentVariable("FOLDERSS_VOICE_TRACE", "1");    // 실시간 자막 추적 로그: plugin-data\logs\live-trace-*.log
                }
                Plugin = ui.Run(() =>
                {
                    var plugin = (IFolderssPlugin)Activator.CreateInstance(type);
                    plugin.Initialize(Manager);
                    return plugin;
                });
            }
            ShotFolder = Path.Combine(Root, "shots");
            Directory.CreateDirectory(ShotFolder);
        }

        /// <summary>
        /// 화면을 띄워 직접 써 볼 때(디버거·FOLDERSS_UI_INTERACTIVE=1)만: Folderss 본체의 이 플러그인 모델 폴더
        /// (%LOCALAPPDATA%\Folderss\plugin-data\&lt;id&gt;\models)가 있으면 실행 폴더의 models를 그곳으로 잇는다(디렉터리 연결, 관리자 권한 불필요).
        /// 실행마다 수백 MB 모델을 다시 받지 않게. 숨은 데스크톱 자동 시험은 늘 빈 폴더로 시작한다(모델 유무 시험이 있으므로).
        /// </summary>
        private static void ShareFolderssModels(string id, string dataDirectory)
        {
            string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Folderss", "plugin-data", id, "models");
            string link = Path.Combine(dataDirectory, "models");
            if (!Directory.Exists(source) || Directory.Exists(link))
                return;
            Directory.CreateDirectory(dataDirectory);
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add(source);
            using (var p = System.Diagnostics.Process.Start(start))
                p.WaitForExit(10000);
        }

        /// <summary>화면 모드 설정 파일(실행 사이에 유지): 작업 폴더\interactive-settings.json.</summary>
        public static string InteractiveSettingsFile { get { return Path.Combine(HeadlessEnvironment.WorkFolder, "interactive-settings.json"); } }

        public static PluginUnderTest Load(UiThread ui)
        {
            lock (Gate)
                return _instance ?? (_instance = new PluginUnderTest(ui));
        }

        public string Id { get; }
        /// <summary>plugin.json의 name(Folderss 메뉴 이름이자 팝업 창 제목).</summary>
        public string Title { get; }
        /// <summary>이번 실행의 작업 폴더(플러그인·데이터·캡처가 이 아래). 시험 대상 파일도 여기 만든다.</summary>
        public string Root { get; }
        public string PluginDirectory { get; }
        public string ShotFolder { get; }
        public PluginLoadContext Context { get; }
        public Assembly Assembly { get; }
        public IFolderssPlugin Plugin { get; }
        public TestPluginManager Manager { get; }

        /// <summary>
        /// ⋯ 메뉴 > 플러그인으로 연 것처럼 <see cref="IFolderssPlugin.CreateView"/>를 팝업 창에 담아 보인다(UI 스레드에서 부른다).
        /// 크기·제목·테마 연결은 Folderss PluginManager.ShowPluginWindow와 같다. 숨은 데스크톱이면 사용자 화면에는 보이지 않는다.
        /// </summary>
        public Window OpenView(double width = 900, double height = 600)
        {
            var view = Plugin.CreateView();
            if (view == null)
                throw new InvalidOperationException("CreateView()가 null을 반환했습니다.");
            var window = new Window
            {
                Title = Title,
                Width = width,
                Height = height,
                MinWidth = 320,
                MinHeight = 240,
                ResizeMode = ResizeMode.CanResizeWithGrip,
                Content = view
            };
            if (HeadlessEnvironment.Debugging)
            {
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                window.Content = null;      // 화면을 창에서 떼고 막대 아래에 다시 붙인다(요소는 부모 하나만 가질 수 있다)
                window.Content = WithHostBar(window, view);
            }
            else
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = 0;
                window.Top = 0;
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
            }
            window.SetResourceReference(Window.BackgroundProperty, "WindowBackground");
            window.SetResourceReference(Window.ForegroundProperty, "PrimaryText");
            window.SetResourceReference(Window.FontFamilyProperty, "AppFontFamily");
            window.Show();
            return window;
        }

        /// <summary>
        /// 직접 써 볼 때(화면 모드)만: 플러그인 화면 위에 시험 호스트 막대를 붙인다 — [⚙ 녹음기 설정]이 Folderss의 설정 > 녹음기 탭 대신
        /// 설정 탭(<see cref="IPluginSettingsPage"/>)을 [저장] 버튼과 함께 연다. 자동 시험은 이 막대가 없다(플러그인 화면만).
        /// </summary>
        private FrameworkElement WithHostBar(Window owner, FrameworkElement view)
        {
            var root = new DockPanel();
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 4, 6, 2) };
            var settings = new Button { Content = "⚙ 녹음기 설정", Padding = new Thickness(10, 0, 10, 0), Height = 28, ToolTip = "Folderss의 설정 > 녹음기 탭 대신(시험 호스트)" };
            System.Windows.Automation.AutomationProperties.SetAutomationId(settings, "HostSettings");
            settings.Click += (o, e) => ShowSettings(owner);
            var note = new TextBlock { Text = "시험 호스트", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontSize = 11 };
            note.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            bar.Children.Add(settings);
            bar.Children.Add(note);
            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);
            root.Children.Add(view);
            return root;
        }

        private Window _settings;

        /// <summary>녹음기 설정 창을 연다(이미 열려 있으면 앞으로). 열 때마다 설정 탭 화면을 새로 만든다(Folderss와 같게 — 저장한 값으로 시작).</summary>
        public void ShowSettings(Window owner)
        {
            if (_settings != null && _settings.IsLoaded)
            {
                _settings.Activate();
                return;
            }
            var page = Manager.SettingsPages[0];
            var w = new Window { Width = 620, Height = 720, Title = "녹음기 설정 (시험 호스트)", Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            w.SetResourceReference(Control.BackgroundProperty, "PanelBackground");
            var root = new DockPanel();
            var bar = new DockPanel { Margin = new Thickness(16, 8, 16, 12) };
            var save = new Button { Content = "저장", Padding = new Thickness(10, 0, 10, 0), Height = 28, MinWidth = 72, Margin = new Thickness(0) };     // 플러그인 SettingsWindow·UiKit.ButtonHeight와 같게
            var close = new Button { Content = "닫기", Padding = new Thickness(10, 0, 10, 0), Height = 28, MinWidth = 72, Margin = new Thickness(6, 0, 0, 0) };
            var result = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
            result.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            save.Click += (o, e) =>
            {
                try
                {
                    page.Save();
                    result.Text = "저장함 " + DateTime.Now.ToString("HH:mm:ss") + " — 녹음기 화면은 약 2초 안에 새 설정을 읽습니다.";
                }
                catch (Exception ex)
                {
                    result.Text = "저장 실패: " + ex.Message;
                }
            };
            close.Click += (o, e) => w.Close();
            DockPanel.SetDock(save, Dock.Left);
            DockPanel.SetDock(close, Dock.Left);
            bar.Children.Add(save);
            bar.Children.Add(close);
            bar.Children.Add(result);
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(new ScrollViewer { Content = page.CreateView(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            w.Content = root;
            _settings = w;
            w.Show();
        }

        /// <summary>테마를 바꾼다(색 사전 + 플러그인이 GetAppSettings로 읽는 "theme"). UI 스레드에서 부른다. 이름은 <see cref="UiThread.Themes"/>.</summary>
        public void ApplyTheme(string name)
        {
            UiThread.ApplyTheme(name);
            Manager.AppSettings["theme"] = name;
        }
    }

    /// <summary>Folderss PluginManager.PluginLoadContext와 같다: 계약은 기본 컨텍스트에서, 나머지·네이티브 DLL은 플러그인의 .deps.json으로.</summary>
    internal sealed class PluginLoadContext : AssemblyLoadContext
    {
        private static readonly string ContractName = typeof(IFolderssPlugin).Assembly.GetName().Name;
        private readonly AssemblyDependencyResolver _resolver;

        public PluginLoadContext(string pluginId, string assemblyPath) : base("plugin:" + pluginId)
        {
            _resolver = new AssemblyDependencyResolver(assemblyPath);
        }

        /// <summary>이 컨텍스트가 불러온 네이티브 DLL 경로(zip에 넣은 네이티브 DLL이 실제로 쓰이는지 시험이 볼 때).</summary>
        public List<string> NativeLoads { get; } = new List<string>();

        protected override Assembly Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, ContractName, StringComparison.OrdinalIgnoreCase))
                return null;
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (path == null)
                return IntPtr.Zero;
            lock (NativeLoads)
                NativeLoads.Add(path);
            return LoadUnmanagedDllFromPath(path);
        }
    }

    /// <summary>
    /// 시험용 <see cref="IPluginManager"/>: 설정은 데이터 폴더의 settings.json(Folderss와 같은 평평한 문자열 사전), 본체 설정은 <see cref="AppSettings"/>,
    /// 폴더 패널은 <see cref="TestFolderPanel"/>, 설정 탭은 <see cref="SettingsPages"/>에 모아 둔다. 시험은 OpenView 전에 설정을 넣어 둘 수 있다.
    /// </summary>
    internal sealed class TestPluginManager : IPluginManager
    {
        private readonly Dictionary<string, string> _settings = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly object _gate = new object();

        /// <summary>설정을 쓰는 파일. 기본은 데이터 폴더의 settings.json(빈 채로 시작), 화면 모드는 실행 사이에 유지하는 파일(있으면 읽어 시작).</summary>
        private readonly string _settingsFile;

        public TestPluginManager(string id, string pluginDirectory, string dataDirectory, string persistentSettingsFile = null)
        {
            PluginId = id;
            PluginDirectory = pluginDirectory;
            DataDirectory = dataDirectory;
            Directory.CreateDirectory(dataDirectory);
            _settingsFile = persistentSettingsFile ?? Path.Combine(dataDirectory, "settings.json");
            if (persistentSettingsFile != null && File.Exists(persistentSettingsFile))
            {
                try
                {
                    foreach (var kv in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(persistentSettingsFile)) ?? new Dictionary<string, string>())
                        _settings[kv.Key] = kv.Value;
                }
                catch (Exception)
                {
                    // 깨진 파일: 빈 설정으로 시작
                }
            }
        }

        public string PluginId { get; }
        public string PluginDirectory { get; }
        public string DataDirectory { get; }
        /// <summary><see cref="GetAppSettings"/>가 돌려주는 본체 설정. 키는 계약의 GetAppSettings 주석(theme, git.*, diff.*, console.*) — 시험에 필요한 것만 넣는다.</summary>
        public Dictionary<string, string> AppSettings { get; } = new Dictionary<string, string> { { "theme", "Black" } };
        public List<IPluginSettingsPage> SettingsPages { get; } = new List<IPluginSettingsPage>();
        public List<TestFolderPanel> FolderPanels { get; } = new List<TestFolderPanel>();

        public string GetSetting(string key)
        {
            lock (_gate)
            {
                string value;
                return _settings.TryGetValue(key, out value) ? value : null;
            }
        }

        public void SetSetting(string key, string value)
        {
            lock (_gate)
            {
                if (value == null)
                    _settings.Remove(key);
                else
                    _settings[key] = value;
                File.WriteAllText(_settingsFile, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        public IReadOnlyDictionary<string, string> GetAllSettings()
        {
            lock (_gate)
                return new Dictionary<string, string>(_settings);
        }

        public IReadOnlyDictionary<string, string> GetAppSettings()
        {
            return new Dictionary<string, string>(AppSettings);
        }

        public IFolderPanel CreateFolderPanel(string path)
        {
            var panel = new TestFolderPanel(path);
            FolderPanels.Add(panel);
            return panel;
        }

        public void AddSettingsPage(IPluginSettingsPage page)
        {
            SettingsPages.Add(page);
        }
    }

    /// <summary>
    /// 시험용 폴더 패널: 폴더 안 항목 이름을 목록(AutomationId FolderPanelList)으로만 보인다 — Folderss 폴더 패널의 모양·기능(열기·메뉴 등)은 없다.
    /// 시험은 <see cref="NavigateTo"/>나 목록 선택으로 플러그인 쪽 처리(PathChanged·SelectedPaths)를 돌린다. UI 스레드에서 쓴다.
    /// </summary>
    internal sealed class TestFolderPanel : IFolderPanel
    {
        private readonly ListBox _list = new ListBox { SelectionMode = SelectionMode.Extended };

        public TestFolderPanel(string path)
        {
            System.Windows.Automation.AutomationProperties.SetAutomationId(_list, "FolderPanelList");
            Load(path);
        }

        public FrameworkElement View { get { return _list; } }

        public string CurrentPath { get; private set; }

        public IReadOnlyList<string> SelectedPaths
        {
            get { return _list.SelectedItems.Cast<ListBoxItem>().Select(item => (string)item.Tag).ToList(); }
        }

        public void NavigateTo(string path)
        {
            Load(path);
            PathChanged?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler PathChanged;

        private void Load(string path)
        {
            CurrentPath = path;
            _list.Items.Clear();
            if (!Directory.Exists(path))
                return;
            foreach (var entry in Directory.EnumerateDirectories(path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                         .Concat(Directory.EnumerateFiles(path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)))
                _list.Items.Add(new ListBoxItem { Content = Path.GetFileName(entry), Tag = entry });
        }
    }
}
