using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 받아쓰기 탭: 큰 글 칸 하나에 받아쓴 글이 계속 이어서 들어간다. [시작]부터 [중지]까지 듣고, 조용해도 멈추지 않는다
    /// (Win+H가 몇 초 조용하면 꺼지는 것을 대신하려고 만들었다).
    /// - 엔진: Windows 음성 인식(설정에서 허용 시, Microsoft 온라인 음성 인식으로 감) / 사내 인식 서버(설정에서 허용 시).
    ///   둘 다 허용하지 않으면 시작할 수 없다. 화면이 보일 때만 듣고, 가려지거나 닫히면 멈춘다.
    /// - 언어(Windows 엔진): 이 PC에 설치된 받아쓰기 언어를 확인해 고르게 한다. 저장값 → 한국어 → Windows 음성 언어 순.
    /// - 글은 맨 끝에 이어 붙인다(고치던 자리에 끼어들지 않게). 쓰는 동안 플러그인 데이터 폴더에 자동 저장하고 다시 열면 이어진다.
    /// </summary>
    internal sealed class DictationView : Grid
    {
        public const string KeyEngine = "dictation.engine", KeyLanguage = "dictation.language", KeyWindowsAllowed = "dictation.windowsAllowed";
        private const string EngineWindows = "windows", EngineServer = "server";
        private static HttpClient _http;

        private readonly IPluginManager _m;
        private readonly DispatcherTimer _autosave;
        private IDictationEngine _engine;
        private CancellationTokenSource _languageCheck;
        private bool _languagesLoaded, _loading;

        private ComboBox _engineCombo, _languageCombo;
        private Button _startButton, _settingsButton, _voiceTypingButton;
        private TextBlock _status, _partial;
        private TextBox _text;
        private string _settingsUri;

        private sealed class EngineChoice
        {
            public string Key;
            public string Label;
            public string Reason;       // 쓸 수 없는 이유(null이면 쓸 수 있음)
            public override string ToString() { return Reason == null ? Label : Label + " — 설정에서 허용 필요"; }
        }

        public DictationView(IPluginManager manager)
        {
            _m = manager;
            SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "PrimaryText");
            Build();
            _autosave = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _autosave.Tick += (s, e) => { _autosave.Stop(); SaveDraft(); };
            LoadDraft();
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible)
                    Refresh();
                else
                    Stop("화면이 가려져 받아쓰기를 멈췄습니다.");
            };
            Unloaded += (s, e) =>
            {
                Stop(null);
                _languageCheck?.Cancel();
                if (_autosave.IsEnabled)
                {
                    _autosave.Stop();
                    SaveDraft();
                }
            };
        }

        private string DraftPath { get { return Path.Combine(_m.DataDirectory, "dictation.txt"); } }

        // ───────────────────────── 화면 ─────────────────────────

        private void Build()
        {
            Margin = new Thickness(12, 10, 12, 10);
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            _startButton = Id(new Button { Content = "● 받아쓰기 시작", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 4) }, "DictationStart");
            _startButton.Click += (s, e) => { if (_engine == null) Start(); else Stop("받아쓰기를 멈췄습니다."); };
            top.Children.Add(_startButton);
            _voiceTypingButton = Id(new Button { Content = "🎤 Win+H 음성 입력", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 12, 4),
                ToolTip = "Windows 음성 입력(Win+H)을 글 칸 끝에서 켭니다. Windows 기능이라 음성이 Microsoft로 갑니다.\n" +
                          "몇 초 조용하면 Windows가 끄므로 다시 누르세요. 이미 켜져 있을 때 누르면 꺼집니다." }, "DictationVoiceTyping");
            _voiceTypingButton.Click += (s, e) => StartVoiceTyping();
            top.Children.Add(_voiceTypingButton);
            top.Children.Add(Label("엔진"));
            _engineCombo = Id(new ComboBox { MinWidth = 200, Margin = new Thickness(6, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center }, "DictationEngine");
            _engineCombo.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _engineCombo.SelectionChanged += (s, e) => OnEngineChanged();
            top.Children.Add(_engineCombo);
            top.Children.Add(Label("언어"));
            _languageCombo = Id(new ComboBox { MinWidth = 150, Margin = new Thickness(6, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "이 PC에 설치된 Windows 음성 인식 언어. 한국어가 없으면 Windows 설정 > 시간 및 언어 > 음성에서 추가하세요." }, "DictationLanguage");
            _languageCombo.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _languageCombo.SelectionChanged += (s, e) =>
            {
                if (!_loading && _languageCombo.SelectedItem is DictationLanguage l)
                    Save(KeyLanguage, l.Tag);
            };
            _languageCombo.DropDownOpened += (s, e) => { if (!_languagesLoaded) LoadLanguages(); };
            top.Children.Add(_languageCombo);
            SetRow(top, 0);
            Children.Add(top);

            var statusRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _settingsButton = Id(new Button { Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed, Content = "Windows 설정 열기" }, "DictationOpenSettings");
            _settingsButton.Click += (s, e) => OpenSettings();
            DockPanel.SetDock(_settingsButton, Dock.Right);
            statusRow.Children.Add(_settingsButton);
            _status = Id(new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, "DictationStatus");
            _status.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            statusRow.Children.Add(_status);
            SetRow(statusRow, 1);
            Children.Add(statusRow);

            _text = Id(new TextBox { AcceptsReturn = true, AcceptsTab = false, TextWrapping = TextWrapping.Wrap, FontSize = 15, Padding = new Thickness(6),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "DictationText");
            _text.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _text.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            _text.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            _text.SetResourceReference(TextBox.CaretBrushProperty, "PrimaryText");
            _text.TextChanged += (s, e) => { _autosave.Stop(); _autosave.Start(); };
            SetRow(_text, 2);
            Children.Add(_text);

            _partial = Id(new TextBlock { TextWrapping = TextWrapping.Wrap, FontStyle = FontStyles.Italic, Margin = new Thickness(2, 4, 2, 0), MinHeight = 18 }, "DictationPartial");
            _partial.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            SetRow(_partial, 3);
            Children.Add(_partial);

            var bottom = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var copy = Id(SmallButton("복사"), "DictationCopy");
            copy.Click += (s, e) => Copy();
            var save = Id(SmallButton("저장…"), "DictationSave");
            save.Click += (s, e) => SaveAs();
            var clear = Id(SmallButton("지우기"), "DictationClear");
            clear.ToolTip = "글을 모두 지웁니다(Ctrl+Z로 되돌릴 수 있음)";
            clear.Click += (s, e) => { _text.Focus(); _text.SelectAll(); _text.SelectedText = ""; };
            buttons.Children.Add(copy);
            buttons.Children.Add(save);
            buttons.Children.Add(clear);
            DockPanel.SetDock(buttons, Dock.Left);
            bottom.Children.Add(buttons);
            var hint = Label("받아쓴 글은 맨 끝에 이어 붙습니다. 글 칸은 직접 고칠 수 있고, 자동으로 임시 저장됩니다.");
            hint.FontSize = 11;
            hint.Margin = new Thickness(10, 0, 0, 0);
            hint.TextWrapping = TextWrapping.Wrap;
            bottom.Children.Add(hint);
            SetRow(bottom, 4);
            Children.Add(bottom);
        }

        private static T Id<T>(T element, string id) where T : DependencyObject
        {
            AutomationProperties.SetAutomationId(element, id);
            return element;
        }

        private static TextBlock Label(string text)
        {
            var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            return t;
        }

        private static Button SmallButton(string text)
        {
            return new Button { Content = text, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0) };
        }

        // ───────────────────────── 엔진·언어 ─────────────────────────

        /// <summary>화면이 보일 때마다: 설정(허용)을 다시 읽어 엔진 목록을 만든다.</summary>
        private void Refresh()
        {
            var api = ApiSettings.Load(_m);
            var choices = new List<EngineChoice>
            {
                new EngineChoice { Key = EngineWindows, Label = "Windows 음성 인식",
                    Reason = Setting(KeyWindowsAllowed) == "true" ? null : "설정 > 녹음기에서 'Windows 온라인 음성 인식으로 받아쓰기'를 허용해야 쓸 수 있습니다(음성이 Microsoft로 갑니다)." },
                new EngineChoice { Key = EngineServer, Label = "서버: " + (api.Usable ? api.DisplayName : "사내 인식 서버"),
                    Reason = api.Usable ? null : "설정 > 녹음기에서 외부 인식 서버 주소를 넣고 전송을 허용해야 쓸 수 있습니다." }
            };
            string wanted = Setting(KeyEngine);
            _loading = true;
            try
            {
                _engineCombo.ItemsSource = choices;
                _engineCombo.SelectedItem = choices.FirstOrDefault(c => c.Key == wanted && c.Reason == null)
                    ?? choices.FirstOrDefault(c => c.Reason == null) ?? choices[0];
            }
            finally
            {
                _loading = false;
            }
            OnEngineChanged();
        }

        private EngineChoice SelectedEngine { get { return _engineCombo.SelectedItem as EngineChoice; } }

        private void OnEngineChanged()
        {
            var e = SelectedEngine;
            if (e == null)
                return;
            if (!_loading)
                Save(KeyEngine, e.Key);
            bool windows = e.Key == EngineWindows;
            _languageCombo.IsEnabled = windows && _engine == null;
            if (windows && !_languagesLoaded && e.Reason == null)
                LoadLanguages();
            UpdateUi();
        }

        /// <summary>설치된 받아쓰기 언어를 작업 프로세스로 확인해 선택 칸을 채운다.</summary>
        private async void LoadLanguages()
        {
            _languageCheck?.Cancel();
            var cts = _languageCheck = new CancellationTokenSource();
            SetStatus("이 PC의 음성 인식 언어를 확인하는 중…", null);
            try
            {
                var result = await WindowsDictationEngine.LanguagesAsync(_m.PluginDirectory, cts.Token);
                if (cts.IsCancellationRequested)
                    return;
                var items = result.Items ?? new List<DictationLanguage>();
                string chosen = DictationText.ChooseLanguage(Setting(KeyLanguage), items, result.System);
                _loading = true;
                try
                {
                    _languageCombo.ItemsSource = items;
                    _languageCombo.SelectedItem = items.FirstOrDefault(l => l.Tag == chosen);
                }
                finally
                {
                    _loading = false;
                }
                _languagesLoaded = true;
                if (items.Count == 0)
                    SetStatus("이 PC에 Windows 음성 인식 언어가 없습니다. Windows 설정 > 시간 및 언어 > 음성에서 언어를 추가하세요.", "ms-settings:speech");
                else if (!items.Any(l => string.Equals(l.Tag, "ko-KR", StringComparison.OrdinalIgnoreCase)))
                    SetStatus("한국어 음성 인식이 설치되어 있지 않습니다(설치된 언어: " + string.Join(", ", items.Select(l => l.Tag)) + "). "
                        + "Windows 설정 > 시간 및 언어 > 음성에서 한국어를 추가할 수 있는지 확인하세요. 안 되면 서버 엔진을 쓰세요.", "ms-settings:speech");
                else
                    SetStatus(null, null);
                UpdateUi();
            }
            catch (Exception ex)
            {
                if (!cts.IsCancellationRequested)
                    SetStatus("음성 인식 언어를 확인하지 못했습니다: " + ex.Message, null);
            }
        }

        // ───────────────────────── 시작·중지 ─────────────────────────

        private void Start()
        {
            var choice = SelectedEngine;
            if (choice == null || choice.Reason != null)
            {
                SetStatus(choice?.Reason ?? "엔진을 고르세요.", null);
                return;
            }
            IDictationEngine engine;
            string target;
            if (choice.Key == EngineWindows)
            {
                var lang = _languageCombo.SelectedItem as DictationLanguage;
                if (lang == null)
                {
                    SetStatus("받아쓸 언어를 고르세요. 목록이 비어 있으면 Windows 설정 > 시간 및 언어 > 음성에서 언어를 추가하세요.", "ms-settings:speech");
                    return;
                }
                engine = new WindowsDictationEngine(_m.PluginDirectory, lang.Tag);
                target = "Windows 음성 인식(" + lang.Tag + ", Microsoft 온라인)";
            }
            else
            {
                var api = ApiSettings.Load(_m);
                if (!api.Usable)
                {
                    Refresh();
                    return;
                }
                engine = new ServerDictationEngine(Http(), DeviceId(), api.Endpoint, api.Model, api.ApiKey, LiveCaptionPanel.ContextCaptions(_m));
                target = api.DisplayName + "(" + ApiEndpoint.HostOf(api.Endpoint) + ")";
            }
            engine.Partial += t => Ui(() => { if (engine == _engine) _partial.Text = t; });
            engine.Final += t => Ui(() => { if (engine == _engine) Append(t); });
            engine.State += t => Ui(() => { if (engine == _engine) SetStatus(t + " · " + target, null); });
            engine.Problem += (code, text, fatal) => Ui(() =>
            {
                if (engine != _engine)
                    return;
                if (fatal)
                    StopEngine();
                SetStatus(text, SettingsFor(code));
                UpdateUi();
            });
            try
            {
                _engine = engine;
                engine.Start();
                SetStatus("시작하는 중 · " + target, null);
            }
            catch (Exception ex)
            {
                _engine = null;
                engine.Dispose();
                SetStatus("받아쓰기를 시작하지 못했습니다: " + ex.Message, null);
            }
            UpdateUi();
        }

        private void Stop(string message)
        {
            if (_engine == null)
                return;
            StopEngine();
            if (message != null)
                SetStatus(message, null);
            UpdateUi();
        }

        private void StopEngine()
        {
            var engine = _engine;
            _engine = null;
            _partial.Text = "";
            engine?.Dispose();
        }

        private void UpdateUi()
        {
            bool running = _engine != null;
            var choice = SelectedEngine;
            _startButton.Content = running ? "■ 받아쓰기 중지" : "● 받아쓰기 시작";
            _startButton.IsEnabled = running || (choice != null && choice.Reason == null);
            _startButton.ToolTip = !running && choice?.Reason != null ? choice.Reason : null;
            ToolTipService.SetShowOnDisabled(_startButton, true);
            _engineCombo.IsEnabled = !running;
            _languageCombo.IsEnabled = !running && choice?.Key == EngineWindows;
            if (!running && choice?.Reason != null && (_status.Text.Length == 0 || _settingsUri == null))
                SetStatus(choice.Reason, null);
        }

        /// <summary>
        /// Win+H: 글 칸 끝에 커서를 두고 Windows 음성 입력을 켠다. 글은 Windows가 커서 자리에 직접 넣는다(자동 저장은 TextChanged로 그대로 됨).
        /// 플러그인 엔진과 동시에 돌면 두 글이 섞이므로 엔진은 먼저 멈춘다.
        /// </summary>
        private void StartVoiceTyping()
        {
            Stop(null);
            _text.Focus();
            _text.CaretIndex = _text.Text.Length;
            _text.ScrollToEnd();
            // 포커스가 실제로 글 칸에 옮겨진 뒤 보낸다(버튼 클릭 처리 중에 보내면 버튼이 포커스를 갖고 있을 수 있음)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                bool sent;
                try { sent = VoiceTyping.Toggle(); }
                catch (Exception ex) { SetStatus("Win+H를 보내지 못했습니다: " + ex.Message, null); return; }
                SetStatus(sent
                    ? "Windows 음성 입력을 켰습니다. 조용하면 Windows가 끄므로 그때 다시 누르세요(글 칸에서 직접 Win+H를 눌러도 됩니다)."
                    : "Win+H를 보내지 못했습니다(다른 프로그램이 키 입력을 막음). 글 칸을 누르고 직접 Win+H를 눌러 보세요.", null);
            }));
        }

        /// <summary>확정된 글을 맨 끝에 이어 붙인다. 고치던 자리(커서)는 그대로 두고, 커서가 끝에 있었으면 따라 내려간다.</summary>
        private void Append(string text)
        {
            text = (text ?? "").Trim();
            _partial.Text = "";
            if (text.Length == 0)
                return;
            bool atEnd = _text.CaretIndex == _text.Text.Length && _text.SelectionLength == 0;
            _text.AppendText(DictationText.Separator(_text.Text) + text);
            if (atEnd)
            {
                _text.CaretIndex = _text.Text.Length;
                _text.ScrollToEnd();
            }
        }

        // ───────────────────────── 저장·복사·설정 ─────────────────────────

        private void LoadDraft()
        {
            try
            {
                if (File.Exists(DraftPath))
                    _text.Text = File.ReadAllText(DraftPath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                SetStatus("임시 저장한 글을 읽지 못했습니다: " + ex.Message, null);
            }
        }

        private void SaveDraft()
        {
            try
            {
                string temp = DraftPath + ".tmp";
                File.WriteAllText(temp, _text.Text, new UTF8Encoding(false));
                File.Move(temp, DraftPath, true);
            }
            catch (Exception ex)
            {
                SetStatus("임시 저장하지 못했습니다: " + ex.Message, null);
            }
        }

        private void SaveAs()
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = "받아쓰기 저장", Filter = "텍스트 (*.txt)|*.txt|모든 파일 (*.*)|*.*", FileName = "받아쓰기_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".txt" };
            string folder = Setting("folder") ?? RecordingFiles.DefaultFolder();
            if (Directory.Exists(folder))
                dialog.InitialDirectory = folder;
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                return;
            try
            {
                File.WriteAllText(dialog.FileName, _text.Text, new UTF8Encoding(true));
                SetStatus("저장했습니다: " + dialog.FileName, null);
            }
            catch (Exception ex)
            {
                SetStatus("저장하지 못했습니다: " + ex.Message, null);
            }
        }

        private void Copy()
        {
            if (_text.Text.Length == 0)
                return;
            try
            {
                Clipboard.SetText(_text.Text);
                SetStatus("받아쓴 글을 복사했습니다.", null);
            }
            catch (Exception ex)
            {
                SetStatus("클립보드에 복사하지 못했습니다(다른 프로그램이 사용 중일 수 있음): " + ex.Message, null);
            }
        }

        private static string SettingsFor(string code)
        {
            switch (code)
            {
                case DictationMessage.CodePrivacy: return "ms-settings:privacy-speech";
                case DictationMessage.CodeMicrophone: return "ms-settings:privacy-microphone";
                case DictationMessage.CodeLanguage: return "ms-settings:speech";
                default: return null;
            }
        }

        private void SetStatus(string text, string settingsUri)
        {
            _status.Text = text ?? "";
            _settingsUri = settingsUri;
            _settingsButton.Visibility = settingsUri == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OpenSettings()
        {
            if (_settingsUri == null)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(_settingsUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetStatus("Windows 설정을 열지 못했습니다: " + ex.Message, null);
            }
        }

        private string DeviceId()
        {
            string d = Setting("device");
            return string.IsNullOrEmpty(d) ? null : d;
        }

        private void Ui(Action a)
        {
            Dispatcher.BeginInvoke(a);
        }

        private string Setting(string key)
        {
            try { return _m.GetSetting(key); }
            catch (Exception) { return null; }
        }

        private void Save(string key, string value)
        {
            try { _m.SetSetting(key, value); }
            catch (Exception ex) { SetStatus("설정을 저장하지 못했습니다: " + ex.Message, null); }
        }

        private static HttpClient Http()
        {
            if (_http == null)
                _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            return _http;
        }
    }
}
