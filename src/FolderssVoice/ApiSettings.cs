using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 외부 인식 서버 설정(OpenAI 호환). 녹음을 PC 밖으로 보내는 유일한 길이므로:
    /// 기본은 비어 있고, 사용자가 주소를 넣고 "전송 허용"을 체크해 저장해야만 자막 패널의 선택 항목에 나타난다.
    /// 자동으로 보내지 않는다 — 사용자가 그 항목을 골라 [자막 만들기]를 누를 때만 보낸다.
    /// </summary>
    internal sealed class ApiSettings
    {
        private const string KeyName = "api.name", KeyUrl = "api.url", KeyModel = "api.model", KeyKey = "api.key", KeyAllowed = "api.allowed";

        public string Name { get; set; }
        /// <summary>사용자가 적은 주소(기준 주소 또는 전체 주소).</summary>
        public string Url { get; set; }
        public string Model { get; set; }
        public string ApiKey { get; set; }
        public bool Allowed { get; set; }

        /// <summary>쓸 수 있는 상태인가: 허용했고 주소가 올바름.</summary>
        public bool Usable { get { return Allowed && Endpoint != null; } }

        /// <summary>요청 주소(…/audio/transcriptions). 주소가 틀리면 null.</summary>
        public string Endpoint { get { return ApiEndpoint.Normalize(Url, out _); } }

        public string DisplayName
        {
            get { return string.IsNullOrWhiteSpace(Name) ? ApiEndpoint.HostOf(Endpoint ?? "") : Name.Trim(); }
        }

        public static ApiSettings Load(IPluginManager m)
        {
            var s = new ApiSettings();
            try
            {
                s.Name = m.GetSetting(KeyName) ?? "";
                s.Url = m.GetSetting(KeyUrl) ?? "";
                s.Model = m.GetSetting(KeyModel) ?? "";
                s.Allowed = m.GetSetting(KeyAllowed) == "true";
                s.ApiKey = Unprotect(m.GetSetting(KeyKey));
            }
            catch (Exception)
            {
                // 설정을 읽지 못하면 서버 없음으로 본다(보내지 않는 쪽이 안전)
                return new ApiSettings();
            }
            return s;
        }

        /// <summary>실패하면 예외(설정 창의 "설정 저장 실패"에 모인다).</summary>
        public void Save(IPluginManager m)
        {
            m.SetSetting(KeyName, (Name ?? "").Trim());
            m.SetSetting(KeyUrl, (Url ?? "").Trim());
            m.SetSetting(KeyModel, (Model ?? "").Trim());
            m.SetSetting(KeyAllowed, Allowed ? "true" : "false");
            m.SetSetting(KeyKey, string.IsNullOrEmpty(ApiKey) ? null : Protect(ApiKey));
        }

        // API 키는 설정 파일(평문 JSON)에 그대로 두지 않고 Windows DPAPI(현재 사용자)로 암호화해 둔다.
        private static string Protect(string text)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
        }

        private static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored))
                return "";
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception)
            {
                return "";      // 다른 PC·사용자에서 복사해 온 설정: 키를 다시 입력해야 한다
            }
        }
    }

    /// <summary>Folderss 설정 창의 "녹음기" 탭.</summary>
    internal sealed class ApiSettingsPage : IPluginSettingsPage
    {
        private readonly IPluginManager _m;
        private TextBox _name, _url, _model;
        private PasswordBox _key;
        private CheckBox _allowed;
        private ComboBox _context;
        private TextBlock _contextLabel, _contextNote;
        private CheckBox _windowsDictation;
        private ComboBox _liveEngine, _liveRefine;
        private TextBlock _modelState, _testResult, _baseState, _refineState;
        private Button _download, _test, _baseDownload, _refineDownload, _openModels;
        private Button _activeDownload;     // 지금 받는 중인 버튼("받기 취소"로 바뀜)
        private CancellationTokenSource _downloading, _testing;
        private static HttpClient _modelHttp;

        public ApiSettingsPage(IPluginManager manager) { _m = manager; }

        public string Title { get { return "녹음기"; } }

        public FrameworkElement CreateView()
        {
            var s = ApiSettings.Load(_m);
            var panel = new StackPanel { Margin = new Thickness(16), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
            // 설정 창은 탭 내용에 글자색을 물려주지 않는다 — 모든 글과 테마 스타일이 없는 컨트롤(PasswordBox·CheckBox)에 테마 색을 직접 연결한다
            BuildLiveCaption(panel);
            panel.Unloaded += (o, e) => { _downloading?.Cancel(); _testing?.Cancel(); };
            var title = new TextBlock { Text = "외부 인식 서버 (OpenAI 호환)", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 20, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("자막을 만들 때 받아쓰기를 이 PC의 모델 대신 서버에 맡깁니다. 화자 나누기는 이 PC에서 하고, 줄마다 잘라낸 소리만 서버로 보냅니다.\n"
                + "비워 두면 녹음은 PC 밖으로 나가지 않습니다."));
            _name = Field(panel, "이름 (선택 항목에 보일 이름)", s.Name, "ApiName", "예: 사내 Whisper");
            _url = Field(panel, "서버 주소", s.Url, "ApiUrl", "예: http://서버:11800/v1  — 뒤에 /audio/transcriptions 를 붙여 요청합니다");
            _model = Field(panel, "모델 이름 (비우면 whisper-1)", s.Model, "ApiModel", "요청의 model 필드로 보냅니다");
            panel.Children.Add(Label("API 키 (필요 없는 서버면 비움)"));
            _key = new PasswordBox { Password = s.ApiKey, Margin = new Thickness(0, 2, 0, 2) };
            _key.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            _key.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _key.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            _key.SetResourceReference(PasswordBox.CaretBrushProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_key, "ApiKey");
            panel.Children.Add(_key);
            panel.Children.Add(Note("키는 Windows 계정으로 암호화해 저장합니다(다른 PC로 설정을 복사하면 다시 입력해야 합니다)."));
            var allowText = new TextBlock { Text = "이 서버로 녹음(잘라낸 소리)을 전송하는 것을 허용합니다", TextWrapping = TextWrapping.Wrap };
            allowText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            _allowed = new CheckBox { IsChecked = s.Allowed, Margin = new Thickness(0, 12, 0, 4), Content = allowText };
            _allowed.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_allowed, "ApiAllowed");
            panel.Children.Add(_allowed);
            panel.Children.Add(Note("허용해도 자동으로 보내지 않습니다. 자막 패널에서 이 서버를 골라 [자막 만들기]를 누를 때만 보냅니다.\n"
                + "http:// 주소는 암호화되지 않습니다 — 사내망 서버에만 쓰세요."));

            _contextLabel = Label("서버 엔진 문맥 (앞 글 개수)");
            panel.Children.Add(_contextLabel);
            _context = new ComboBox { Width = 200, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 2) };
            AutomationProperties.SetAutomationId(_context, "LiveCaptionContext");
            _context.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            for (int n = 0; n <= LiveCaptioner.MaxContextCaptions; n++)
                _context.Items.Add(n == 0 ? "0 — 넣지 않음 (기본)" : n + "개");
            _context.SelectedIndex = LiveCaptionPanel.ContextCaptions(_m);
            panel.Children.Add(_context);
            _contextNote = Note("실시간 자막 엔진이 '서버'일 때만 씁니다(이 PC·Windows 엔진은 문맥을 쓰지 않음). 말 조각을 보낼 때 바로 앞에서 받아쓴 글 몇 개를 함께 보내 서버가 낱말을 이어 맞추게 합니다(최대 " + LiveCaptioner.MaxPromptChars + "자).\n"
                + "혼자 하는 발표·낭독처럼 이어지는 말에서는 나아질 수 있지만, 여러 사람 대화나 주제가 바뀌면 그쪽으로 끌려가 오히려 나빠집니다(합성 4명 대화 12.5% → 37.6%). "
                + "실시간 자막을 다시 켤 때부터 적용됩니다.");
            panel.Children.Add(_contextNote);
            _liveEngine.SelectionChanged += (o, e) => UpdateContextEnabled();
            UpdateContextEnabled();

            var dictTitle = new TextBlock { Text = "실시간 자막 — Windows 음성 인식", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 20, 0, 6) };
            dictTitle.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(dictTitle);
            var dictText = new TextBlock { Text = "Windows 온라인 음성 인식으로 실시간 자막을 허용합니다", TextWrapping = TextWrapping.Wrap };
            dictText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            _windowsDictation = new CheckBox { IsChecked = _m.GetSetting(LiveCaptionPanel.KeyWindowsAllowed) == "true", Margin = new Thickness(0, 4, 0, 4), Content = dictText };
            _windowsDictation.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_windowsDictation, "WindowsDictationAllowed");
            panel.Children.Add(_windowsDictation);
            panel.Children.Add(Note("음성 관리자 실시간 자막의 'Windows 음성 인식' 엔진은 Windows가 마이크 소리를 Microsoft 온라인 음성 인식으로 보내 처리합니다. "
                + "Windows 설정 > 개인 정보 > 음성의 '온라인 음성 인식'도 켜져 있어야 하고, Windows 설정 > 시간 및 언어 > 음성에 받아쓸 언어가 설치되어 있어야 합니다"
                + "(Windows 음성 인식 팩에는 한국어가 없습니다 — 한국어는 '이 PC' 엔진을 쓰세요). "
                + "허용해도 실시간 자막을 그 엔진으로 켠 동안만 듣습니다."));
            return panel;
        }

        // ───────────────────────── 실시간 자막 ─────────────────────────

        private sealed class Choice
        {
            public string Key, Label;
            public override string ToString() { return Label; }
        }

        private void BuildLiveCaption(Panel panel)
        {
            var title = new TextBlock { Text = "실시간 자막", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("음성 관리자 화면에는 '실시간 자막' 스위치만 있습니다. 받아쓰는 엔진과 보정은 여기서 고릅니다(저장하면 켜져 있는 자막도 새 설정으로 다시 시작)."));

            panel.Children.Add(Label("엔진"));
            _liveEngine = Combo("LiveCaptionEngine", 260);
            foreach (var key in new[] { LiveCaptionSettings.EngineLocal, LiveCaptionSettings.EngineServer, LiveCaptionSettings.EngineWindows })
                _liveEngine.Items.Add(new Choice { Key = key, Label = LiveCaptionSettings.EngineLabel(_m, key) });
            _liveEngine.SelectedItem = _liveEngine.Items.Cast<Choice>().First(c => c.Key == LiveCaptionSettings.Engine(_m));
            panel.Children.Add(_liveEngine);
            panel.Children.Add(Note("이 PC: sherpa-onnx가 아래 모델을 이 PC에서 돌립니다 — 소리를 밖으로 보내지 않습니다. 서버·Windows는 아래에서 전송을 허용해야 켤 수 있습니다."));

            panel.Children.Add(Label("받아쓰기 모델 — 실시간 자막에 필요 (이 PC 엔진, 1단계)"));
            var model = new TextBlock { Text = LiveCaptionSettings.LocalModelLabel, Margin = new Thickness(0, 0, 0, 2), TextWrapping = TextWrapping.Wrap };
            model.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(model, "LiveCaptionModel");
            panel.Children.Add(model);
            panel.Children.Add(ModelRow(out _baseState, out _baseDownload, "LiveCaptionBaseState", "LiveCaptionDownloadBase",
                () => LocalLiveEngine.MissingModels(LiveCaptionSettings.ModelFolder(_m))));
            panel.Children.Add(Note("말하는 동안 글을 바로 보여 주고, 쉼 0.5초에서 문장을 확정합니다. 한국어 전용."));

            panel.Children.Add(Label("보정 모델 — 선택, 정확도 보정 (이 PC 엔진, 2단계)"));
            _liveRefine = Combo("LiveCaptionRefine", 260);
            foreach (var key in new[] { LiveCaptionSettings.RefineNone }.Concat(LiveCaptionSettings.RefineModels.Select(x => x.Key)))
                _liveRefine.Items.Add(new Choice { Key = key, Label = LiveCaptionSettings.RefineLabel(key) });
            _liveRefine.SelectedItem = _liveRefine.Items.Cast<Choice>().First(c => c.Key == LiveCaptionSettings.RefineKey(_m));
            panel.Children.Add(_liveRefine);
            panel.Children.Add(ModelRow(out _refineState, out _refineDownload, "LiveCaptionRefineState", "LiveCaptionDownloadRefine", RefineMissing));
            panel.Children.Add(Note("말이 끝나면 그 소리를 이 모델로 다시 받아써 약 1초 뒤 글을 바꿉니다(시험에서 글자 오류 18% → 10%). 메모리·CPU를 더 씁니다."));

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            _download = new Button { Content = "필요한 모델 모두 받기", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0) };
            AutomationProperties.SetAutomationId(_download, "LiveCaptionDownloadModel");
            _download.Click += (o, e) => DownloadClick(_download, _modelState,
                () => LiveCaptionSettings.MissingFor(LiveCaptionSettings.ModelFolder(_m), SelectedEngine, SelectedRefine));
            _openModels = new Button { Content = "모델 폴더 열기", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "인터넷이 막힌 PC는 다른 PC에서 받은 모델 파일을 이 폴더에 넣으면 됩니다(파일 이름이 같아야 함)." };
            AutomationProperties.SetAutomationId(_openModels, "LiveCaptionOpenModels");
            _openModels.Click += (o, e) => OpenModelFolder();
            _test = new Button { Content = "테스트", Padding = new Thickness(10, 2, 10, 2),
                ToolTip = "고른 엔진이 동작하는지 확인합니다(마이크는 쓰지 않음). 이 PC: 모델을 올려 봄 / 서버: 무음 1초를 보내 응답 확인 / Windows: 설치된 언어 확인" };
            AutomationProperties.SetAutomationId(_test, "LiveCaptionTest");
            _test.Click += (o, e) => { if (_testing == null) RunTest(); else _testing.Cancel(); };
            row.Children.Add(_download);
            row.Children.Add(_test);
            row.Children.Add(_openModels);
            panel.Children.Add(row);
            _modelState = Note("");
            AutomationProperties.SetAutomationId(_modelState, "LiveCaptionModelState");
            _modelState.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(_modelState);
            _testResult = Note("");
            _testResult.FontSize = 12;
            AutomationProperties.SetAutomationId(_testResult, "LiveCaptionTestResult");
            _testResult.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(_testResult);

            _liveEngine.SelectionChanged += (o, e) => { _testResult.Text = ""; UpdateModelState(); };
            _liveRefine.SelectionChanged += (o, e) => { _testResult.Text = ""; UpdateModelState(); };
            UpdateModelState();
        }

        private ComboBox Combo(string id, double width)
        {
            var c = new ComboBox { Width = width, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 2) };
            AutomationProperties.SetAutomationId(c, id);
            c.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            return c;
        }

        /// <summary>문맥 설정은 서버 엔진에만 — 다른 엔진이면 흐리게(값은 그대로 저장).</summary>
        private void UpdateContextEnabled()
        {
            bool server = SelectedEngine == LiveCaptionSettings.EngineServer;
            _context.IsEnabled = server;
            _contextLabel.Opacity = server ? 1 : 0.5;
            _context.ToolTip = server ? null : "실시간 자막 엔진이 '서버'일 때만 씁니다.";
        }

        private string SelectedEngine { get { return (_liveEngine.SelectedItem as Choice)?.Key ?? LiveCaptionSettings.EngineLocal; } }
        private string SelectedRefine { get { return (_liveRefine.SelectedItem as Choice)?.Key ?? LiveCaptionSettings.RefineNone; } }

        private void UpdateModelState()
        {
            bool local = SelectedEngine == LiveCaptionSettings.EngineLocal;
            _liveRefine.IsEnabled = local && _downloading == null;
            if (_downloading != null)
                return;     // 진행률은 DownloadModels가 쓴다
            var missing = LiveCaptionSettings.MissingFor(LiveCaptionSettings.ModelFolder(_m), SelectedEngine, SelectedRefine);
            _download.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var baseMissing = LocalLiveEngine.MissingModels(LiveCaptionSettings.ModelFolder(_m));
            SetRow(_baseState, _baseDownload, local, baseMissing, ModelCatalog.KoreanStreaming.Sum(f => f.Size), null);
            var refine = LiveCaptionSettings.RefineModelOf(SelectedRefine);
            SetRow(_refineState, _refineDownload, local, RefineMissing(), refine?.Files.Sum(f => f.Size) ?? 0,
                refine == null ? "보정 없이 1단계 글만 씁니다." : null);
            _modelState.Text = !local ? ""
                : missing.Count == 0 ? "모델: 준비됨"
                : "모델: " + string.Join(", ", missing.Select(f => f.Name)) + " 없음 — 모델 옆 [받기]나 [필요한 모델 모두 받기]로 huggingface.co에서 받습니다(" + Math.Max(1, missing.Sum(f => f.Size) / 1048576) + "MB, 소리는 보내지 않음).";
        }

        private List<ModelFile> RefineMissing()
        {
            var refine = LiveCaptionSettings.RefineModelOf(SelectedRefine);
            return refine == null ? new List<ModelFile>() : ModelCatalog.Missing(LiveCaptionSettings.ModelFolder(_m), refine.Files);
        }

        /// <summary>모델 한 줄: 상태 글 + [받기](없을 때만). 받는 중에는 그 버튼이 [받기 취소]가 되고 진행률은 그 줄에 쓴다.</summary>
        private StackPanel ModelRow(out TextBlock state, out Button download, string stateId, string buttonId, Func<List<ModelFile>> missing)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            var st = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            st.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            AutomationProperties.SetAutomationId(st, stateId);
            var bt = new Button { Content = "받기", Padding = new Thickness(10, 1, 10, 1) };
            AutomationProperties.SetAutomationId(bt, buttonId);
            bt.Click += (o, e) => DownloadClick(bt, st, missing);
            row.Children.Add(st);
            row.Children.Add(bt);
            state = st;
            download = bt;
            return row;
        }

        private void SetRow(TextBlock state, Button download, bool local, List<ModelFile> missing, long totalSize, string none)
        {
            if (!local)
            {
                state.Text = "이 PC 엔진을 고르면 씁니다.";
                download.Visibility = Visibility.Collapsed;
                return;
            }
            if (none != null)
            {
                state.Text = none;
                download.Visibility = Visibility.Collapsed;
                return;
            }
            state.Text = missing.Count == 0 ? "✓ 받아 둠 (" + Math.Max(1, totalSize / 1048576) + "MB)"
                : "없음 — " + Math.Max(1, missing.Sum(f => f.Size) / 1048576) + "MB 받아야 합니다";
            download.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void DownloadClick(Button button, TextBlock progress, Func<List<ModelFile>> missing)
        {
            if (_downloading != null)
            {
                if (_activeDownload == button)
                    _downloading.Cancel();
                return;
            }
            DownloadModels(button, progress, missing());
        }

        private void OpenModelFolder()
        {
            string folder = LiveCaptionSettings.ModelFolder(_m);
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _testResult.Text = "모델 폴더를 열지 못했습니다(" + folder + "): " + ex.Message;
            }
        }

        private async void DownloadModels(Button button, TextBlock progress, List<ModelFile> missing)
        {
            string folder = LiveCaptionSettings.ModelFolder(_m);
            if (missing.Count == 0)
            {
                UpdateModelState();
                return;
            }
            var cts = _downloading = new CancellationTokenSource();
            _activeDownload = button;
            object label = button.Content;
            button.Content = "받기 취소";
            foreach (var b in new[] { _download, _baseDownload, _refineDownload })
                if (b != button)
                    b.IsEnabled = false;
            _liveEngine.IsEnabled = _liveRefine.IsEnabled = _test.IsEnabled = false;
            progress.Text = "모델 받는 중…";
            try
            {
                if (_modelHttp == null)
                    _modelHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
                var watch = Stopwatch.StartNew();
                long last = -1000;
                await ModelCatalog.DownloadAsync(_modelHttp, folder, missing, (done, total, name) =>
                {
                    if (watch.ElapsedMilliseconds - last < 300)
                        return;
                    last = watch.ElapsedMilliseconds;
                    progress.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_downloading == cts)
                            progress.Text = "받는 중 " + done / 1048576 + " / " + total / 1048576 + "MB";
                    }));
                }, cts.Token);
                _testResult.Text = "모델을 받았습니다.";
            }
            catch (OperationCanceledException)
            {
                _testResult.Text = "모델 받기를 취소했습니다.";
            }
            catch (Exception ex)
            {
                _testResult.Text = "모델을 받지 못했습니다: " + ex.Message + " — 인터넷이 막혀 있으면 [모델 폴더 열기]로 다른 PC에서 받은 파일을 넣으세요.";
            }
            finally
            {
                _downloading = null;
                _activeDownload = null;
                button.Content = label;
                foreach (var b in new[] { _download, _baseDownload, _refineDownload })
                    b.IsEnabled = true;
                _liveEngine.IsEnabled = _test.IsEnabled = true;
                UpdateModelState();
            }
        }

        private async void RunTest()
        {
            var cts = _testing = new CancellationTokenSource();
            _test.Content = "테스트 취소";
            foreach (var b in new[] { _download, _baseDownload, _refineDownload })
                b.IsEnabled = false;
            _testResult.Text = "테스트 중…";
            var api = new ApiSettings { Name = _name.Text, Url = _url.Text, Model = _model.Text, ApiKey = _key.Password, Allowed = _allowed.IsChecked == true };
            try
            {
                _testResult.Text = await LiveCaptionSettings.TestAsync(_m, SelectedEngine, SelectedRefine, api, cts.Token);
            }
            catch (Exception ex)
            {
                _testResult.Text = "실패: " + ex.Message;
            }
            finally
            {
                _testing = null;
                _test.Content = "테스트";
                foreach (var b in new[] { _download, _baseDownload, _refineDownload })
                    b.IsEnabled = true;
            }
        }

        public void Save()
        {
            var s = new ApiSettings { Name = _name.Text, Url = _url.Text, Model = _model.Text, ApiKey = _key.Password, Allowed = _allowed.IsChecked == true };
            if (!string.IsNullOrWhiteSpace(s.Url))
            {
                ApiEndpoint.Normalize(s.Url, out string problem);
                if (problem != null)
                    throw new InvalidOperationException("녹음기 외부 인식 서버: " + problem);
            }
            else if (s.Allowed)
                throw new InvalidOperationException("녹음기 외부 인식 서버: 전송을 허용하려면 서버 주소를 입력하세요.");
            s.Save(_m);
            _m.SetSetting(LiveCaptionPanel.KeyContextCaptions, Math.Max(0, _context.SelectedIndex).ToString(CultureInfo.InvariantCulture));
            _m.SetSetting(LiveCaptionPanel.KeyWindowsAllowed, _windowsDictation.IsChecked == true ? "true" : "false");
            _m.SetSetting(LiveCaptionPanel.KeyEngine, SelectedEngine);
            _m.SetSetting(LiveCaptionPanel.KeyRefine, SelectedRefine);
        }

        private static TextBox Field(Panel host, string label, string value, string id, string hint)
        {
            host.Children.Add(Label(label));
            var box = new TextBox { Text = value ?? "", Margin = new Thickness(0, 2, 0, 2) };
            box.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            box.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            box.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            AutomationProperties.SetAutomationId(box, id);
            host.Children.Add(box);
            host.Children.Add(Note(hint));
            return box;
        }

        private static TextBlock Label(string text)
        {
            var t = new TextBlock { Text = text, Margin = new Thickness(0, 8, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            return t;
        }

        private static TextBlock Note(string text)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11 };
            t.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            return t;
        }
    }
}
