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
using System.Windows.Media;
using System.Windows.Shapes;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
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
        private CancellationTokenSource _downloading, _testing, _serverTesting;
        private TabControl _tabs;
        private TabItem _tabLanguage, _tabLive, _tabServers, _tabSpeakers, _tabInstall;
        private StackPanel _languagePage, _livePage, _serversPage, _speakersPage, _installPage, _serverEditor;
        private ComboBox _language;
        private TextBlock _languageWarning;
        private ListBox _serverList;
        private Button _serverRemove, _serverTest;
        private TextBlock _serverTestResult;
        private bool _loadingServer;
        /// <summary>외부 서버 탭에서 고치는 목록(저장 전까지 이 창 안에서만).</summary>
        private List<ApiSettings> _servers;

        public ApiSettingsPage(IPluginManager manager) { _m = manager; }

        public string Title { get { return "녹음기"; } }

        public FrameworkElement CreateView()
        {
            _servers = ApiServers.Load(_m);
            var root = new StackPanel { Margin = new Thickness(16), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
            // 설정 창은 탭 내용에 글자색을 물려주지 않는다 — 모든 글과 테마 스타일이 없는 컨트롤(PasswordBox·CheckBox)에 테마 색을 직접 연결한다
            root.Unloaded += (o, e) => { _downloading?.Cancel(); _testing?.Cancel(); _serverTesting?.Cancel(); };

            // 탭: [언어] [실시간 자막] [외부 서버] [화자 분리] [설치]. 탭 머리글은 테마 색으로 직접 그린다(기본 TabItem은 어두운 테마에서 흰 머리글이 된다)
            _tabs = new TabControl { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0, 12, 0, 0) };
            AutomationProperties.SetAutomationId(_tabs, "SettingsTabs");
            _tabs.Resources.Add(typeof(TabItem), TabItemStyle());

            _languagePage = new StackPanel();
            BuildLanguage(_languagePage);
            _livePage = new StackPanel();
            BuildLiveCaption(_livePage);
            BuildContextAndWindows(_livePage);
            _serversPage = new StackPanel();
            BuildServers(_serversPage);
            _speakersPage = new StackPanel();
            BuildSpeakers(_speakersPage);
            _installPage = new StackPanel();
            BuildInstall(_installPage);

            _tabLanguage = Tab("언어", "SettingsTabLanguage", _languagePage, "영상·회의에서 말하는 언어(받아쓰기에 씀)");
            _tabLive = Tab("실시간 자막", "SettingsTabLive", _livePage, "엔진·모델·보정·Windows 음성 인식");
            _tabServers = Tab("외부 서버", "SettingsTabServers", _serversPage, "자막 만들기·실시간 자막에 쓸 외부 인식 서버(OpenAI 호환)를 등록합니다. 여러 개를 등록할 수 있습니다.");
            _tabSpeakers = Tab("화자 분리", "SettingsTabSpeakers", _speakersPage, "자막 만들기에서 누가 말했는지 나누는 방법(이 PC에서 처리)");
            _tabInstall = Tab("설치", "SettingsTabInstall", _installPage, "이 PC에서 돌리는 모델이 설치되었는지 한눈에 보고 받습니다.");
            _tabs.SelectedItem = _tabLanguage;
            UpdateLanguageWarning();
            // 안쪽 콤보·목록의 SelectionChanged도 올라오므로 탭 컨트롤 자신의 것만
            _tabs.SelectionChanged += (o, e) => { if (e.OriginalSource == _tabs) OnTabChanged(); };
            root.Children.Add(_tabs);
            return root;
        }

        private TabItem Tab(string header, string id, FrameworkElement content, string tip)
        {
            var t = new TabItem { Header = header, Content = content, ToolTip = tip };
            AutomationProperties.SetAutomationId(t, id);
            _tabs.Items.Add(t);
            return t;
        }

        /// <summary>탭 머리글: 글자는 테마 색(고른 탭 PrimaryText, 나머지 SecondaryText), 고른 탭 아래에 강조색 줄.</summary>
        private static Style TabItemStyle()
        {
            const string xaml = @"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='TabItem'>
  <Setter Property='Foreground' Value='{DynamicResource SecondaryText}'/>
  <Setter Property='FontWeight' Value='SemiBold'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='TabItem'>
        <Border x:Name='Bd' Padding='14,6,14,5' Margin='0,0,2,0' Background='Transparent' BorderThickness='0,0,0,2' BorderBrush='Transparent'>
          <ContentPresenter ContentSource='Header' RecognizesAccessKey='True'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='Bd' Property='Background' Value='{DynamicResource ControlHoverBrush}'/>
          </Trigger>
          <Trigger Property='IsSelected' Value='True'>
            <Setter TargetName='Bd' Property='BorderBrush' Value='{DynamicResource AccentBrush}'/>
            <Setter Property='Foreground' Value='{DynamicResource PrimaryText}'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
            return (Style)System.Windows.Markup.XamlReader.Parse(xaml);
        }

        private void OnTabChanged()
        {
            if (_tabs.SelectedItem == _tabLive)
                RefreshEngineChoices();     // 외부 서버 탭에서 고친 목록을 엔진 선택에 반영
            else if (_tabs.SelectedItem == _tabInstall)
                UpdateInstallList();
            else if (_tabs.SelectedItem == _tabLanguage)
                UpdateLanguageWarning();
            else if (_tabs.SelectedItem == _tabSpeakers)
                UpdateSpeakerModelState();
        }

        // ───────────────────────── 언어 ─────────────────────────

        /// <summary>
        /// [언어] 탭: 콘텐츠 언어(영상·회의에서 말하는 언어). 나중에 "번역 대상 언어"가 같은 탭 아래에 절로 더해질 것을 생각해
        /// 절 제목 + 콤보 + 설명 묶음으로 둔다.
        /// </summary>
        private void BuildLanguage(Panel panel)
        {
            var title = new TextBlock { Text = "콘텐츠 언어", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("영상·회의에서 말하는 언어입니다. 받아쓰기(실시간 자막·자막 만들기)가 이 언어로 알아듣습니다. "
                + "자동 감지는 모델·서버가 소리에서 언어를 고릅니다(짧은 말에서는 틀리기 쉬움)."));

            panel.Children.Add(Label("말하는 언어"));
            _language = Combo("ContentLanguageCombo", 200);
            foreach (var c in ContentLanguage.Choices)
                _language.Items.Add(new Choice { Key = c.Code, Label = c.Label });
            string current = LiveCaptionSettings.Language(_m);
            _language.SelectedItem = _language.Items.Cast<Choice>().First(c => c.Key == current);
            panel.Children.Add(_language);
            panel.Children.Add(Note("이 PC 실시간 엔진(sherpa-onnx)의 받아쓰기 모델과 자막 만들기의 '한국어 스트리밍 Zipformer'는 한국어 전용입니다. "
                + "다른 언어는 실시간 자막 엔진을 서버(예: 이 PC에서 돌리는 Whisper large 서버)로 바꾸거나, 자막 만들기에서 Whisper·SenseVoice 모델이나 서버를 고르세요."));
            _languageWarning = Note("");
            _languageWarning.Margin = new Thickness(0, 6, 0, 0);
            _languageWarning.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_languageWarning, "ContentLanguageWarning");
            panel.Children.Add(_languageWarning);
            _language.SelectionChanged += (o, e) => { UpdateLanguageWarning(); if (_liveEngine != null) UpdateModelState(); };
        }

        private string SelectedLanguage { get { return (_language?.SelectedItem as Choice)?.Key ?? ContentLanguage.Default; } }

        /// <summary>지금 고른 실시간 자막 엔진이 고른 언어를 받아쓸 수 없으면 그 이유(이 PC 엔진 + 한국어 아님).</summary>
        private void UpdateLanguageWarning()
        {
            if (_languageWarning == null || _liveEngine == null)
                return;
            string reason = SelectedEngine == LiveCaptionSettings.EngineLocal ? LiveCaptionSettings.LocalLanguageReason(SelectedLanguage) : null;
            _languageWarning.Text = reason == null ? "" : "실시간 자막: " + reason;
            _languageWarning.Visibility = reason == null ? Visibility.Collapsed : Visibility.Visible;
        }

        // ───────────────────────── 화자 분리 ─────────────────────────

        private ComboBox _speakerCount;
        private Slider _sensitivity;
        private TextBlock _thresholdText, _sensitivityLabel, _sensitivityNote, _speakerModelState;
        private Button _thresholdReset;
        private StackPanel _sensitivityBox;
        private int _loadedSpeakerCount;

        /// <summary>
        /// [화자 분리] 탭: 기본 화자 수(자막 만들기 콤보와 같은 키) · 구분 민감도(자동일 때 쓰는 군집 문턱값) · 모델 상태.
        /// 민감도 슬라이더는 오른쪽으로 갈수록 더 많은 사람으로 나눈다(내부 값은 문턱값 = 최소+최대 − 슬라이더 값, 작을수록 많이 나눔).
        /// </summary>
        private void BuildSpeakers(Panel panel)
        {
            var title = new TextBlock { Text = "화자 분리", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("[자막 만들기]에서 누가 말했는지 나눕니다. 받아쓰기 모델·서버(Whisper large·Groq 등)와 상관없이 늘 이 PC에서 돌고, 소리를 밖으로 보내지 않습니다.\n"
                + "모델: pyannote segmentation 3.0(말소리 구간) + 3D-Speaker ERes2NetV2(목소리 특징). 말 조각(줄)마다 목소리를 뽑아 비슷한 것끼리 묶습니다.\n"
                + "배경음·음악이 큰 영상이나 짧은 녹음에서는 잘 나누지 못합니다(두 사람이 한 사람으로 묶이기도 함). 사람 수를 알면 정해 주는 쪽이 정확합니다."));

            panel.Children.Add(Label("기본 화자 수"));
            _speakerCount = Combo("DiarizationSpeakerCount", 160);
            _speakerCount.Items.Add("자동");
            for (int n = 1; n <= DiarizationSettings.MaxSpeakers; n++)
                _speakerCount.Items.Add(n + "명");
            _loadedSpeakerCount = DiarizationSettings.SpeakerCount(_m.GetSetting);
            _speakerCount.SelectedIndex = _loadedSpeakerCount;
            panel.Children.Add(_speakerCount);
            panel.Children.Add(Note("[자막 만들기] 탭의 화자 수와 같은 값입니다(저장하면 그 칸도 바뀜). 자동은 아래 민감도로 사람 수를 짐작합니다."));

            _sensitivityBox = new StackPanel();
            _sensitivityLabel = Label("구분 민감도 (화자 수가 자동일 때)");
            _sensitivityBox.Children.Add(_sensitivityLabel);
            // [슬라이더 | 문턱값 | 기본값으로], 아래 줄에 슬라이더 양 끝 뜻
            var row = new Grid { Margin = new Thickness(0, 2, 0, 0), Width = 480, HorizontalAlignment = HorizontalAlignment.Left };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _sensitivity = new Slider
            {
                Minimum = DiarizationSettings.MinThreshold, Maximum = DiarizationSettings.MaxThreshold,
                TickFrequency = DiarizationSettings.ThresholdStep, IsSnapToTickEnabled = true, TickPlacement = System.Windows.Controls.Primitives.TickPlacement.BottomRight,
                SmallChange = DiarizationSettings.ThresholdStep, LargeChange = DiarizationSettings.ThresholdStep * 2, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "오른쪽: 비슷한 목소리도 다른 사람으로 나눔 / 왼쪽: 적은 사람으로 묶음"
            };
            AutomationProperties.SetAutomationId(_sensitivity, "DiarizationSensitivity");
            AutomationProperties.SetName(_sensitivity, "구분 민감도");
            Place(row, _sensitivity, 0, 0);
            _thresholdText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            _thresholdText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_thresholdText, "DiarizationThresholdText");
            Place(row, _thresholdText, 0, 1);
            _thresholdReset = new Button { Content = "기본값으로", Padding = new Thickness(10, 1, 10, 1), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "문턱값 " + DiarizationSettings.Format(DiarizationSettings.DefaultThreshold) + "으로 되돌립니다." };
            AutomationProperties.SetAutomationId(_thresholdReset, "DiarizationThresholdReset");
            Place(row, _thresholdReset, 0, 2);
            var ends = new DockPanel();
            var right = Note("더 많은 사람으로 나눔 →");
            DockPanel.SetDock(right, Dock.Right);
            ends.Children.Add(right);
            ends.Children.Add(Note("← 적은 사람으로 묶음"));
            Place(row, ends, 1, 0);
            _sensitivityBox.Children.Add(row);
            _sensitivityNote = Note("");
            AutomationProperties.SetAutomationId(_sensitivityNote, "DiarizationSensitivityNote");
            _sensitivityBox.Children.Add(_sensitivityNote);
            panel.Children.Add(_sensitivityBox);
            SetThreshold(DiarizationSettings.Threshold(_m.GetSetting));
            _sensitivity.ValueChanged += (o, e) => UpdateThresholdText();
            _thresholdReset.Click += (o, e) => SetThreshold(DiarizationSettings.DefaultThreshold);
            _speakerCount.SelectionChanged += (o, e) => UpdateSensitivityEnabled();
            UpdateSensitivityEnabled();

            panel.Children.Add(Label("모델"));
            _speakerModelState = Note("");
            _speakerModelState.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_speakerModelState, "DiarizationModelState");
            panel.Children.Add(_speakerModelState);
            UpdateSpeakerModelState();
        }

        /// <summary>슬라이더 값 ↔ 문턱값: 오른쪽(큰 값)일수록 문턱값이 작아져 더 많은 사람으로 나뉜다.</summary>
        private float SelectedThreshold
        {
            get { return DiarizationSettings.ClampThreshold(DiarizationSettings.MinThreshold + DiarizationSettings.MaxThreshold - _sensitivity.Value); }
        }

        private void SetThreshold(float threshold)
        {
            _sensitivity.Value = Math.Round(DiarizationSettings.MinThreshold + DiarizationSettings.MaxThreshold - DiarizationSettings.ClampThreshold(threshold), 2);
            UpdateThresholdText();
        }

        private void UpdateThresholdText()
        {
            float t = SelectedThreshold;
            bool isDefault = Math.Abs(t - DiarizationSettings.DefaultThreshold) < 0.001f;
            _thresholdText.Text = "문턱값 " + DiarizationSettings.Format(t) + (isDefault ? " (기본)" : "");
            _thresholdReset.IsEnabled = !isDefault && _speakerCount.SelectedIndex == 0;
        }

        /// <summary>사람 수를 정하면 민감도는 쓰이지 않는다 — 흐리게(값은 그대로 저장).</summary>
        private void UpdateSensitivityEnabled()
        {
            bool auto = _speakerCount.SelectedIndex <= 0;
            _sensitivity.IsEnabled = auto;
            _sensitivityBox.Opacity = auto ? 1 : 0.5;
            _sensitivityNote.Text = auto
                ? "자동일 때 목소리 특징이 얼마나 달라야 다른 사람으로 볼지 정합니다(내부 문턱값 " + DiarizationSettings.Format(DiarizationSettings.MinThreshold) + "~" + DiarizationSettings.Format(DiarizationSettings.MaxThreshold)
                    + ", 작을수록 많이 나눔). 두 사람이 한 사람으로 묶이면 오른쪽으로, 한 사람이 여럿으로 쪼개지면 왼쪽으로 옮겨 보세요. 다음 [자막 만들기]부터 적용됩니다."
                : "화자 수를 " + _speakerCount.SelectedIndex + "명으로 정해 두어 민감도는 쓰지 않습니다(자동으로 돌리면 다시 씀).";
            UpdateThresholdText();
        }

        /// <summary>화자 분리 모델(segmentation·embedding) 설치 여부 — [설치] 탭과 같은 판정(이름·크기). 받기는 [설치] 탭에서.</summary>
        private void UpdateSpeakerModelState()
        {
            if (_speakerModelState == null)
                return;
            var files = new[] { ModelCatalog.Segmentation, ModelCatalog.Embedding };
            var missing = ModelCatalog.Missing(LiveCaptionSettings.ModelFolder(_m), files);
            _speakerModelState.Text = missing.Count == 0
                ? "✓ 설치됨 — " + string.Join(", ", files.Select(f => f.Name))
                : "설치 안 됨: " + string.Join(", ", missing.Select(f => f.Name)) + " — [설치] 탭의 '화자 나누기'에서 받습니다(처음 [자막 만들기]를 누를 때 받아도 됨, "
                    + Math.Max(1, missing.Sum(f => f.Size) / 1048576) + "MB).";
        }

        // ───────────────────────── 설치 ─────────────────────────

        /// <summary>설치 목록 한 줄: 모델 한 벌(파일 여러 개일 수 있음).</summary>
        private sealed class InstallItem
        {
            public string Name, Use;
            public ModelFile[] Files;
            public Ellipse Dot;
            public TextBlock State;
            public Button Button;
        }

        private readonly List<InstallItem> _installItems = new List<InstallItem>();
        private TextBlock _installSummary, _installResult;

        private void BuildInstall(Panel panel)
        {
            _installItems.Clear();      // 설정 창을 다시 열면 같은 페이지 객체로 화면을 새로 만든다
            var title = new TextBlock { Text = "모델 설치", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("이 PC에서 돌리는 모델입니다. [받기]는 huggingface.co에서 받습니다(소리는 보내지 않음). 인터넷이 막힌 PC는 [모델 폴더 열기]로 다른 PC에서 받은 파일을 넣으세요(파일 이름이 같아야 함)."));
            _installSummary = new TextBlock { Margin = new Thickness(0, 10, 0, 4), FontWeight = FontWeights.SemiBold };
            _installSummary.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_installSummary, "InstallSummary");
            panel.Children.Add(_installSummary);

            var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });                    // 상태
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });   // 이름·용도
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                          // 크기
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });                     // 버튼
            var items = new[]
            {
                new InstallItem { Name = "한국어 스트리밍 Zipformer", Use = "실시간 자막 — 이 PC 엔진에 필요(1단계)", Files = ModelCatalog.KoreanStreaming },
                new InstallItem { Name = "Whisper small (OpenAI)", Use = "실시간 자막 보정(기본) · 자막 만들기(기본)", Files = ModelCatalog.WhisperSmall.Files.ToArray() },
                new InstallItem { Name = "SenseVoice (Alibaba)", Use = "실시간 자막 보정 · 자막 만들기 — 라이선스 확인 필요", Files = ModelCatalog.SenseVoice.Files.ToArray() },
                new InstallItem { Name = "화자 나누기 (pyannote · ERes2NetV2)", Use = "자막 만들기에 필요(누가 말했는지 구분)", Files = new[] { ModelCatalog.Segmentation, ModelCatalog.Embedding } },
            };
            int row = 0;
            foreach (var it in items)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var state = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 8, 6) };
                it.Dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                it.State = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                it.State.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
                AutomationProperties.SetAutomationId(it.State, "InstallState" + row);
                state.Children.Add(it.Dot);
                state.Children.Add(it.State);
                Place(grid, state, row, 0);

                var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 8, 6) };
                var n = new TextBlock { Text = it.Name, TextWrapping = TextWrapping.Wrap };
                n.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
                name.Children.Add(n);
                name.Children.Add(Note(it.Use));
                Place(grid, name, row, 1);

                var size = new TextBlock { Text = Math.Max(1, it.Files.Sum(f => f.Size) / 1048576) + "MB", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                size.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
                Place(grid, size, row, 2);

                var item = it;
                it.Button = new Button { Content = "받기", Padding = new Thickness(10, 1, 10, 1), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetAutomationId(it.Button, "InstallDownload" + row);
                it.Button.Click += (o, e) => DownloadClick(item.Button, item.State, () => ModelCatalog.Missing(LiveCaptionSettings.ModelFolder(_m), item.Files));
                Place(grid, it.Button, row, 3);
                _installItems.Add(it);
                row++;
            }
            panel.Children.Add(grid);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var open = new Button { Content = "모델 폴더 열기", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0) };
            var refresh = new Button { Content = "새로 고침", Padding = new Thickness(10, 2, 10, 2), ToolTip = "모델 폴더에 직접 넣은 파일을 다시 확인합니다." };
            AutomationProperties.SetAutomationId(open, "InstallOpenFolder");
            AutomationProperties.SetAutomationId(refresh, "InstallRefresh");
            open.Click += (o, e) => OpenModelFolder(_installResult);
            refresh.Click += (o, e) => UpdateInstallList();
            buttons.Children.Add(open);
            buttons.Children.Add(refresh);
            panel.Children.Add(buttons);
            _installResult = Note("");
            _installResult.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_installResult, "InstallResult");
            panel.Children.Add(_installResult);
            panel.Children.Add(Note("외부 서버 모델(예: Groq의 whisper-large-v3)은 서버에서 돌아 이 PC에 설치하지 않습니다 — [외부 서버] 탭에서 등록합니다. "
                + "프로그램(받아쓰기 작업 프로세스)은 플러그인에 들어 있어 따로 설치하지 않습니다."));
            UpdateInstallList();
        }

        private static void Place(Grid grid, UIElement e, int row, int column)
        {
            Grid.SetRow(e, row);
            Grid.SetColumn(e, column);
            grid.Children.Add(e);
        }

        /// <summary>줄마다 설치됨(초록 점) / 일부만 / 설치 안 됨(주황 점)과 [받기]. 받는 중이면 그 줄은 진행률을 쓰므로 건드리지 않는다.</summary>
        private void UpdateInstallList()
        {
            if (_installSummary == null)
                return;
            string folder = LiveCaptionSettings.ModelFolder(_m);
            int installed = 0;
            foreach (var it in _installItems)
            {
                int missing = ModelCatalog.Missing(folder, it.Files).Count;
                bool ok = missing == 0;
                if (ok)
                    installed++;
                if (_downloading != null && _activeDownload == it.Button)
                    continue;
                it.State.Text = ok ? "설치됨" : missing == it.Files.Length ? "설치 안 됨" : "일부만 (" + (it.Files.Length - missing) + "/" + it.Files.Length + ")";
                it.Dot.Fill = ok ? Brushes.SeaGreen : Brushes.DarkOrange;
                it.Button.Visibility = ok ? Visibility.Hidden : Visibility.Visible;
            }
            _installSummary.Text = "설치됨 " + installed + " / " + _installItems.Count;
        }

        private void BuildContextAndWindows(Panel panel)
        {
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

            var dictTitle = new TextBlock { Text = "Windows 음성 인식", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 20, 0, 6) };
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
        }

        // ───────────────────────── 외부 서버 ─────────────────────────

        private void BuildServers(Panel panel)
        {
            var title = new TextBlock { Text = "외부 인식 서버 (OpenAI 호환)", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("받아쓰기를 이 PC의 모델 대신 서버에 맡깁니다. 여러 서버를 등록해 두고 골라 씁니다.\n"
                + "· 자막 만들기: 자막 칸의 모델 목록에 '서버: 이름'으로 나옵니다(화자 나누기는 이 PC, 줄마다 잘라낸 소리만 보냄).\n"
                + "· 실시간 자막: [실시간 자막] 탭의 엔진에서 '서버: 이름'을 고르면 말 구간마다 소리를 그 서버로 보냅니다.\n"
                + "등록하지 않거나 전송을 허용하지 않으면 소리는 PC 밖으로 나가지 않습니다."));

            _serverList = new ListBox { Height = 96, Margin = new Thickness(0, 8, 0, 4), DisplayMemberPath = null };
            _serverList.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            _serverList.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _serverList.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            AutomationProperties.SetAutomationId(_serverList, "ApiServerList");
            foreach (var srv in _servers)
                _serverList.Items.Add(srv);
            _serverList.SelectionChanged += (o, e) => LoadServerFields();
            panel.Children.Add(_serverList);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            var add = new Button { Content = "추가", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0) };
            _serverRemove = new Button { Content = "삭제", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0), ToolTip = "목록에서 뺍니다(저장해야 적용)." };
            _serverTest = new Button { Content = "테스트", Padding = new Thickness(10, 2, 10, 2),
                ToolTip = "고른 서버에 무음 1초를 보내 응답을 확인합니다(전송 허용이 켜져 있어야 함, 마이크 소리는 보내지 않음)." };
            AutomationProperties.SetAutomationId(add, "ApiServerAdd");
            AutomationProperties.SetAutomationId(_serverRemove, "ApiServerRemove");
            AutomationProperties.SetAutomationId(_serverTest, "ApiServerTest");
            add.Click += (o, e) => AddServer();
            _serverRemove.Click += (o, e) => RemoveServer();
            _serverTest.Click += (o, e) => { if (_serverTesting == null) TestServer(); else _serverTesting.Cancel(); };
            buttons.Children.Add(add);
            buttons.Children.Add(_serverRemove);
            buttons.Children.Add(_serverTest);
            panel.Children.Add(buttons);
            _serverTestResult = Note("");
            AutomationProperties.SetAutomationId(_serverTestResult, "ApiServerTestResult");
            _serverTestResult.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(_serverTestResult);

            _serverEditor = new StackPanel();
            _name = Field(_serverEditor, "이름 (선택 항목에 보일 이름)", "", "ApiName", "예: 사내 Whisper");
            _url = Field(_serverEditor, "서버 주소", "", "ApiUrl", "예: http://서버:11800/v1  — 뒤에 /audio/transcriptions 를 붙여 요청합니다");
            _model = Field(_serverEditor, "모델 이름 (비우면 whisper-1)", "", "ApiModel", "요청의 model 필드로 보냅니다");
            _serverEditor.Children.Add(Label("API 키 (필요 없는 서버면 비움)"));
            _key = new PasswordBox { Margin = new Thickness(0, 2, 0, 2) };
            _key.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            _key.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _key.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            _key.SetResourceReference(PasswordBox.CaretBrushProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_key, "ApiKey");
            _serverEditor.Children.Add(_key);
            _serverEditor.Children.Add(Note("키는 Windows 계정으로 암호화해 저장합니다(다른 PC로 설정을 복사하면 다시 입력해야 합니다)."));
            var allowText = new TextBlock { Text = "이 서버로 소리(잘라낸 녹음·실시간 자막의 말 구간)를 전송하는 것을 허용합니다", TextWrapping = TextWrapping.Wrap };
            allowText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            _allowed = new CheckBox { Margin = new Thickness(0, 12, 0, 4), Content = allowText };
            _allowed.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_allowed, "ApiAllowed");
            _serverEditor.Children.Add(_allowed);
            _serverEditor.Children.Add(Note("허용해도 자동으로 보내지 않습니다. 이 서버를 골라 [자막 만들기]를 누르거나 실시간 자막 엔진으로 켤 때만 보냅니다.\n"
                + "http:// 주소는 암호화되지 않습니다 — 사내망 서버에만 쓰세요."));
            panel.Children.Add(_serverEditor);

            _name.TextChanged += (o, e) => StoreServerFields();
            _url.TextChanged += (o, e) => StoreServerFields();
            _model.TextChanged += (o, e) => StoreServerFields();
            _key.PasswordChanged += (o, e) => StoreServerFields();
            _allowed.Checked += (o, e) => StoreServerFields();
            _allowed.Unchecked += (o, e) => StoreServerFields();
            _serverList.SelectedIndex = _servers.Count > 0 ? 0 : -1;
            LoadServerFields();
        }

        private ApiSettings SelectedListServer { get { return _serverList.SelectedItem as ApiSettings; } }

        private void LoadServerFields()
        {
            var srv = SelectedListServer;
            _loadingServer = true;
            try
            {
                _name.Text = srv?.Name ?? "";
                _url.Text = srv?.Url ?? "";
                _model.Text = srv?.Model ?? "";
                _key.Password = srv?.ApiKey ?? "";
                _allowed.IsChecked = srv?.Allowed == true;
            }
            finally
            {
                _loadingServer = false;
            }
            _serverEditor.IsEnabled = srv != null;
            _serverEditor.Opacity = srv != null ? 1 : 0.5;
            _serverRemove.IsEnabled = _serverTest.IsEnabled = srv != null;
            _serverTestResult.Text = _servers.Count == 0 ? "등록한 서버가 없습니다 — [추가]를 눌러 서버를 등록하세요." : "";
        }

        private void StoreServerFields()
        {
            var srv = SelectedListServer;
            if (_loadingServer || srv == null)
                return;
            srv.Name = _name.Text;
            srv.Url = _url.Text;
            srv.Model = _model.Text;
            srv.ApiKey = _key.Password;
            srv.Allowed = _allowed.IsChecked == true;
            _serverList.Items.Refresh();
        }

        private void AddServer()
        {
            var srv = new ApiSettings { Id = ApiServers.NewId(), Name = "", Url = "", Model = "", ApiKey = "" };
            _servers.Add(srv);
            _serverList.Items.Add(srv);
            _serverList.SelectedItem = srv;
            _url.Focus();
        }

        private void RemoveServer()
        {
            var srv = SelectedListServer;
            if (srv == null)
                return;
            int i = _serverList.SelectedIndex;
            _servers.Remove(srv);
            _serverList.Items.Remove(srv);
            _serverList.SelectedIndex = Math.Min(i, _serverList.Items.Count - 1);
            LoadServerFields();
        }

        private async void TestServer()
        {
            var srv = SelectedListServer;
            if (srv == null)
                return;
            var cts = _serverTesting = new CancellationTokenSource();
            _serverTest.Content = "테스트 취소";
            _serverTestResult.Text = "테스트 중…";
            try
            {
                _serverTestResult.Text = await LiveCaptionSettings.TestAsync(_m, LiveCaptionSettings.EngineServer, LiveCaptionSettings.RefineNone, srv.Clone(), SelectedLanguage, cts.Token);
            }
            catch (Exception ex)
            {
                _serverTestResult.Text = "실패: " + ex.Message;
            }
            finally
            {
                _serverTesting = null;
                _serverTest.Content = "테스트";
            }
        }

        // ───────────────────────── 실시간 자막 ─────────────────────────

        private sealed class Choice
        {
            public string Key, Label;
            /// <summary>엔진 '서버'일 때 그 서버 Id(서버가 하나도 없으면 null).</summary>
            public string ServerId;
            public override string ToString() { return Label; }
        }

        private void BuildLiveCaption(Panel panel)
        {
            var title = new TextBlock { Text = "실시간 자막", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("음성 관리자 화면에는 '실시간 자막' 스위치만 있습니다. 받아쓰는 엔진과 보정은 여기서 고릅니다(저장하면 켜져 있는 자막도 새 설정으로 다시 시작)."));

            panel.Children.Add(Label("엔진"));
            _liveEngine = Combo("LiveCaptionEngine", 320);
            _wantedEngine = LiveCaptionSettings.Engine(_m);
            _wantedServer = LiveCaptionSettings.Engine(_m) == LiveCaptionSettings.EngineServer ? LiveCaptionSettings.Server(_m).Id : null;
            RefreshEngineChoices();
            panel.Children.Add(_liveEngine);
            panel.Children.Add(Note("이 PC: sherpa-onnx가 아래 모델을 이 PC에서 돌립니다 — 소리를 밖으로 보내지 않습니다.\n"
                + "서버: [외부 서버] 탭에 등록하고 전송을 허용한 서버마다 '서버: 이름'이 나옵니다(이 PC 모델·보정은 쓰지 않음). Windows는 아래에서 허용해야 켤 수 있습니다."));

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
            _openModels.Click += (o, e) => OpenModelFolder(_testResult);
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

            _liveEngine.SelectionChanged += (o, e) => { _testResult.Text = ""; UpdateModelState(); UpdateLanguageWarning(); };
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
        private string SelectedServerId { get { return (_liveEngine.SelectedItem as Choice)?.ServerId; } }
        private string _wantedEngine, _wantedServer;

        /// <summary>엔진 목록: 이 PC · 서버마다 하나(없으면 안내 항목 하나) · Windows. 고른 것은 유지한다.</summary>
        private void RefreshEngineChoices()
        {
            if (_liveEngine.SelectedItem is Choice cur)
            {
                _wantedEngine = cur.Key;
                _wantedServer = cur.ServerId;
            }
            var items = new List<Choice> { new Choice { Key = LiveCaptionSettings.EngineLocal, Label = LiveCaptionSettings.EngineLabel(_m, LiveCaptionSettings.EngineLocal) } };
            foreach (var srv in _servers)
                items.Add(new Choice { Key = LiveCaptionSettings.EngineServer, ServerId = srv.Id,
                    Label = "서버: " + (string.IsNullOrWhiteSpace(srv.Name) && srv.Endpoint == null ? "(새 서버)" : srv.DisplayName) + (srv.Usable ? "" : " — 전송 허용 안 함") });
            if (_servers.Count == 0)
                items.Add(new Choice { Key = LiveCaptionSettings.EngineServer, Label = "서버: ([외부 서버] 탭에서 추가)" });
            items.Add(new Choice { Key = LiveCaptionSettings.EngineWindows, Label = LiveCaptionSettings.EngineLabel(_m, LiveCaptionSettings.EngineWindows) });
            _liveEngine.Items.Clear();
            foreach (var c in items)
                _liveEngine.Items.Add(c);
            _liveEngine.SelectedItem = items.FirstOrDefault(c => c.Key == _wantedEngine && (c.Key != LiveCaptionSettings.EngineServer || c.ServerId == _wantedServer))
                ?? items.FirstOrDefault(c => c.Key == _wantedEngine)
                ?? items[0];
        }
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
            string language = local ? LiveCaptionSettings.LocalLanguageReason(SelectedLanguage) : null;
            _modelState.Text = !local ? ""
                : language != null ? language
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

        private void OpenModelFolder(TextBlock result)
        {
            string folder = LiveCaptionSettings.ModelFolder(_m);
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                result.Text = "모델 폴더를 열지 못했습니다(" + folder + "): " + ex.Message;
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
            var result = _installItems.Any(x => x.Button == button) ? _installResult : _testResult;
            object label = button.Content;
            button.Content = "받기 취소";
            foreach (var b in DownloadButtons())
                if (b != button)
                    b.IsEnabled = false;
            _liveEngine.IsEnabled = _liveRefine.IsEnabled = _test.IsEnabled = false;
            progress.Text = "모델 받는 중…";
            try
            {
                var watch = Stopwatch.StartNew();
                long last = -1000;
                await ModelCatalog.DownloadAsync(SharedHttp.Downloads, folder, missing, (done, total, name) =>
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
                result.Text = "모델을 받았습니다.";
            }
            catch (OperationCanceledException)
            {
                result.Text = "모델 받기를 취소했습니다.";
            }
            catch (Exception ex)
            {
                result.Text = "모델을 받지 못했습니다: " + ex.Message + " — 인터넷이 막혀 있으면 [모델 폴더 열기]로 다른 PC에서 받은 파일을 넣으세요.";
            }
            finally
            {
                _downloading = null;
                _activeDownload = null;
                button.Content = label;
                foreach (var b in DownloadButtons())
                    b.IsEnabled = true;
                _liveEngine.IsEnabled = _test.IsEnabled = true;
                UpdateModelState();
                UpdateInstallList();
            }
        }

        /// <summary>받기 버튼 전부(실시간 자막 탭 + 설치 탭) — 한 번에 하나만 받는다.</summary>
        private IEnumerable<Button> DownloadButtons()
        {
            return new[] { _download, _baseDownload, _refineDownload }.Concat(_installItems.Select(x => x.Button));
        }

        private async void RunTest()
        {
            var cts = _testing = new CancellationTokenSource();
            _test.Content = "테스트 취소";
            foreach (var b in new[] { _download, _baseDownload, _refineDownload })
                b.IsEnabled = false;
            _testResult.Text = "테스트 중…";
            var api = (_servers.FirstOrDefault(x => x.Id == SelectedServerId) ?? new ApiSettings()).Clone();
            try
            {
                _testResult.Text = await LiveCaptionSettings.TestAsync(_m, SelectedEngine, SelectedRefine, api, SelectedLanguage, cts.Token);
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
            // 아무것도 넣지 않은 새 서버는 버린다
            var servers = _servers.Where(x => !(string.IsNullOrWhiteSpace(x.Url) && string.IsNullOrWhiteSpace(x.Name) && string.IsNullOrEmpty(x.ApiKey) && !x.Allowed)).ToList();
            foreach (var x in servers)
            {
                string who = "녹음기 외부 서버 '" + (string.IsNullOrWhiteSpace(x.Name) ? x.Url : x.Name.Trim()) + "': ";
                if (!string.IsNullOrWhiteSpace(x.Url))
                {
                    ApiEndpoint.Normalize(x.Url, out string problem);
                    if (problem != null)
                        throw new InvalidOperationException(who + problem);
                }
                else
                    throw new InvalidOperationException(who + "서버 주소를 입력하세요(쓰지 않을 서버는 [삭제]).");
            }
            ApiServers.Save(_m, servers);
            _m.SetSetting(LiveCaptionPanel.KeyServer, SelectedEngine == LiveCaptionSettings.EngineServer ? SelectedServerId ?? "" : (_m.GetSetting(LiveCaptionPanel.KeyServer) ?? ""));
            _m.SetSetting(LiveCaptionPanel.KeyContextCaptions, Math.Max(0, _context.SelectedIndex).ToString(CultureInfo.InvariantCulture));
            _m.SetSetting(LiveCaptionPanel.KeyWindowsAllowed, _windowsDictation.IsChecked == true ? "true" : "false");
            _m.SetSetting(LiveCaptionPanel.KeyEngine, SelectedEngine);
            _m.SetSetting(LiveCaptionPanel.KeyRefine, SelectedRefine);
            _m.SetSetting(ContentLanguage.SettingKey, SelectedLanguage);
            _m.SetSetting(DiarizationSettings.ThresholdKey, DiarizationSettings.Format(SelectedThreshold));
            // 화자 수는 [자막 만들기] 콤보도 바로 저장하므로, 이 탭에서 바꿨을 때만 쓴다(창을 연 뒤 콤보에서 고른 값을 덮지 않게)
            if (_speakerCount.SelectedIndex != _loadedSpeakerCount)
            {
                _m.SetSetting(DiarizationSettings.SpeakerCountKey, Math.Max(0, _speakerCount.SelectedIndex).ToString(CultureInfo.InvariantCulture));
                _loadedSpeakerCount = _speakerCount.SelectedIndex;
            }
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
