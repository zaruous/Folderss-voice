using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 녹음기 화면: 장치·레벨·게인 / 시각화(스펙트로그램·지금 스펙트럼·파형을 한 그림에) + 마이크 상태 게이지 / 녹음 제어 / 오른쪽 녹음 파일 목록·재생.
    /// 마이크는 "녹음 중이거나, 모니터링이 켜져 있고 화면이 보일 때"만 연다(<see cref="UpdateCapture"/>).
    /// 퍼스펙티브에서 다른 화면으로 전환하면 Unloaded 없이 숨겨지기만 하므로 IsVisibleChanged로 판단한다.
    /// </summary>
    internal sealed partial class RecorderView : Grid
    {
        private const string KeyFolder = "folder", KeyGain = "gainDb", KeyMonitor = "monitor", KeyDevice = "device";
        private static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Consolas, Courier New");

        private readonly IPluginManager _m;
        private readonly DispatcherTimer _tick;
        private readonly DispatcherTimer _saveGain;

        // 캡처 스레드와 공유
        private volatile WavRecorder _recorder;
        private volatile bool _vizActive;
        private volatile float _gain = 1f;
        private SpectrumAnalyzer _analyzer;                    // 캡처 스레드 전용(장치를 열 때 새로 만든다)
        private readonly ConcurrentQueue<(float[] Frame, float PeakDb, float RmsDb)> _frames = new ConcurrentQueue<(float[] Frame, float PeakDb, float RmsDb)>();
        private readonly object _levelLock = new object();
        private float _peakAcc;
        private bool _clipAcc;
        private bool _levelFresh;
        private readonly VizRenderer _viz = new VizRenderer();      // PushSamples만 캡처 스레드

        // UI 스레드 전용
        private MicCapture _capture;
        private bool _monitorOn;
        private readonly MicHealth _health = new MicHealth();
        private int _healthTicks;
        private string _folder;
        private int _pauseCount;
        private bool _muted;
        private DateTime _lastSound;
        private bool _silenceWarned;
        private double _peakHoldDb = AudioMath.SilenceDb;
        private DateTime _peakHoldAt, _clipAt;
        private WavPlayer _player;
        private bool _seekUpdating;
        private bool _loadingDevices;

        // 화면 요소
        private ComboBox _deviceCombo;
        private CheckBox _monitorCheck;
        private Border _meterTrack;
        private Rectangle _meterFill, _meterPeak;
        private TextBlock _levelText, _clipText;
        private Slider _gainSlider, _micVolSlider;
        private TextBlock _micVolText, _fileLevelText;
        private Button _autoLevelButton, _normalizeButton;
        private MicVolume _micVolume;
        private bool _syncingMicVol;
        private DispatcherTimer _autoTimer;
        private int _autoLeft;
        private TextBlock _gainText;
        private TextBlock _healthOverall;
        private readonly List<HealthGauge> _gauges = new List<HealthGauge>();
        private Canvas _axis;
        private TextBlock _vizMessage;
        private Button _recordButton, _pauseButton, _stopButton;
        private TextBlock _stateText, _timerText, _statusText;
        private TextBlock _countText, _folderText;
        private Button _folderButton;
        private ListBox _list;
        private Button _playButton, _renameButton, _repairButton, _deleteButton;
        private Slider _seek;
        private TextBlock _playTime;
        private TranscriptPanel _transcriptPanel;
        private LiveCaptionPanel _livePanel;
        private DispatcherTimer _slowTick;
        private FrameworkElement _micVolRow, _healthPanel;

        public RecorderView(IPluginManager manager)
        {
            _m = manager;
            _folder = Setting(KeyFolder) ?? RecordingFiles.DefaultFolder();
            _monitorOn = Setting(KeyMonitor) != "false";
            double gainDb;
            if (!double.TryParse(Setting(KeyGain), NumberStyles.Float, CultureInfo.InvariantCulture, out gainDb))
                gainDb = 0;
            gainDb = Math.Max(0, Math.Min(24, gainDb));
            _gain = AudioMath.DbToGain(gainDb);

            Build(gainDb);

            _tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _tick.Tick += (s, e) => OnTick();
            _slowTick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _slowTick.Tick += (s, e) => OnSlowTick();
            _saveGain = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _saveGain.Tick += (s, e) =>
            {
                _saveGain.Stop();
                Save(KeyGain, _gainSlider.Value.ToString(CultureInfo.InvariantCulture));
            };

            Focusable = true;               // Esc로 컨트롤에서 빠져나오면 화면이 포커스를 받아 Space가 녹음 단축키가 된다
            FocusVisualStyle = null;
            Loaded += (s, e) => { LoadDevices(); ApplyInputKind(); RefreshFiles(); UpdateCapture(); };
            Unloaded += (s, e) => OnUnloaded();
            IsVisibleChanged += (s, e) => UpdateCapture();
            PreviewKeyDown += OnPreviewKeyDown;
            UpdateControls();
        }

        // ───────────────────────── 화면 구성 ─────────────────────────

        private void Build(double gainDb)
        {
            Margin = new Thickness(0);
            // 담기는 곳(팝업·퍼스펙티브)이 글자색을 물려주지 않아도 테마 색이 되게 한다
            SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "PrimaryText");
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });

            var left = new Grid { Margin = new Thickness(12, 10, 12, 10) };
            // 0 장치 / 1 게인 / 2 시각화 + 마이크 상태 / 3 녹음 제어 / 4 단축키 안내 / 5 상태 / 6 (비움) / 7 자막(실시간 | 녹음 파일)
            for (int i = 0; i < 8; i++)
                left.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : i == 7 ? new GridLength(1.5, GridUnitType.Star) : GridLength.Auto,
                    MinHeight = i == 2 ? 230 : 0 });      // 시각화 + 마이크 상태 줄이 잘리지 않게
            Children.Add(left);

            // 1. 장치·모니터링·레벨
            var devRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            _deviceCombo = UiKit.Id(new ComboBox { MinWidth = 200, MaxWidth = 320, Height = UiKit.FieldHeight, Padding = UiKit.ComboPadding, VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, "DeviceCombo");
            _deviceCombo.SelectionChanged += (s, e) => OnDeviceChanged();
            var refresh = UiKit.Id(UiKit.SmallButton("↻", "장치 목록 새로 고침"), "DeviceRefreshButton");
            refresh.Margin = new Thickness(6, 0, 0, 0);      // 장치 칸에 붙지 않게
            refresh.Click += (s, e) => LoadDevices();
            _monitorCheck = UiKit.Id(new CheckBox { Content = "모니터링", IsChecked = _monitorOn, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0),
                ToolTip = "녹음하지 않을 때도 마이크를 열어 레벨과 주파수를 보여 줍니다. 화면이 보일 때만 열립니다." }, "MonitorCheck");
            _monitorCheck.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _monitorCheck.Click += (s, e) =>
            {
                _monitorOn = _monitorCheck.IsChecked == true;
                Save(KeyMonitor, _monitorOn ? "true" : "false");
                UpdateCapture();
            };
            foreach (var el in new FrameworkElement[] { _deviceCombo, refresh, _monitorCheck })
            {
                DockPanel.SetDock(el, Dock.Left);
                devRow.Children.Add(el);
            }
            _clipText = UiKit.Id(new TextBlock { Text = "CLIP", FontFamily = Mono, FontSize = 11, Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }, "ClipText");
            _clipText.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            DockPanel.SetDock(_clipText, Dock.Right);
            devRow.Children.Add(_clipText);
            _levelText = UiKit.Id(new TextBlock { FontFamily = Mono, FontSize = 12, Width = 80, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center }, "LevelText");
            _levelText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            DockPanel.SetDock(_levelText, Dock.Right);
            devRow.Children.Add(_levelText);
            _meterFill = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, Fill = Brushes.SeaGreen };
            _meterPeak = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, Width = 2, Visibility = Visibility.Hidden };
            _meterPeak.SetResourceReference(Shape.FillProperty, "PrimaryText");
            var meterGrid = new Grid();
            meterGrid.Children.Add(_meterFill);
            meterGrid.Children.Add(_meterPeak);
            _meterTrack = UiKit.Id(new Border { Height = 10, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center, Child = meterGrid, MinWidth = 60 }, "LevelMeter");
            _meterTrack.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            _meterTrack.SetResourceReference(Border.BackgroundProperty, "SurfaceBackground");
            devRow.Children.Add(_meterTrack);
            Grid.SetRow(devRow, 0);
            left.Children.Add(devRow);

            // 2. 마이크 볼륨(Windows) + 녹음 게인 + 자동 맞춤
            var levelRows = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var volRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var volLabel = UiKit.FieldLabel("마이크 볼륨");
            volLabel.Width = 76;
            DockPanel.SetDock(volLabel, Dock.Left);
            volRow.Children.Add(volLabel);
            _micVolSlider = UiKit.Id(new Slider { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, Width = 150, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsEnabled = false,
                ToolTip = "Windows 마이크 입력 볼륨(소리 설정과 같은 값 — 다른 앱에도 적용됩니다). 장치 앞단에서 키우므로 녹음 게인보다 먼저 올리세요." }, "MicVolumeSlider");
            _micVolSlider.ValueChanged += (s, e) => OnMicVolumeSlider();
            DockPanel.SetDock(_micVolSlider, Dock.Left);
            volRow.Children.Add(_micVolSlider);
            _micVolText = UiKit.Id(new TextBlock { FontFamily = Mono, FontSize = 12, Width = 48, VerticalAlignment = VerticalAlignment.Center, Text = "—" }, "MicVolumeText");
            DockPanel.SetDock(_micVolText, Dock.Left);
            volRow.Children.Add(_micVolText);
            var volNote = new TextBlock { Text = "Windows 설정", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            volNote.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            volRow.Children.Add(volNote);
            levelRows.Children.Add(volRow);
            _micVolRow = volRow;

            var gainRow = new DockPanel();
            var gainLabel = UiKit.FieldLabel("녹음 게인");
            gainLabel.Width = 76;
            DockPanel.SetDock(gainLabel, Dock.Left);
            gainRow.Children.Add(gainLabel);
            _gainSlider = UiKit.Id(new Slider { Minimum = 0, Maximum = 24, SmallChange = 1, LargeChange = 3, IsSnapToTickEnabled = true, TickFrequency = 1, Value = gainDb, Width = 150, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "녹음 파일·레벨·실시간 자막에만 적용되는 디지털 게인입니다. 마이크 볼륨(Windows)이 최대인데도 작을 때 올리세요." }, "GainSlider");
            _gainSlider.ValueChanged += (s, e) =>
            {
                _gain = AudioMath.DbToGain(_gainSlider.Value);
                _gainText.Text = "+" + _gainSlider.Value.ToString("0", CultureInfo.InvariantCulture) + " dB";
                _saveGain.Stop();
                _saveGain.Start();
            };
            DockPanel.SetDock(_gainSlider, Dock.Left);
            gainRow.Children.Add(_gainSlider);
            _gainText = UiKit.Id(new TextBlock { FontFamily = Mono, FontSize = 12, Width = 48, VerticalAlignment = VerticalAlignment.Center, Text = "+" + gainDb.ToString("0", CultureInfo.InvariantCulture) + " dB" }, "GainText");
            DockPanel.SetDock(_gainText, Dock.Left);
            gainRow.Children.Add(_gainText);
            _autoLevelButton = UiKit.Id(UiKit.SmallButton("자동 맞춤", "평소처럼 몇 초 말하면 말소리가 알맞은 크기(약 -22 dB)가 되게 마이크 볼륨과 녹음 게인을 맞춥니다.\n마이크 볼륨(Windows)을 먼저 올리고, 최대면 녹음 게인으로 채웁니다."), "AutoLevelButton");
            _autoLevelButton.Click += (s, e) => StartAutoLevel();
            DockPanel.SetDock(_autoLevelButton, Dock.Left);
            gainRow.Children.Add(_autoLevelButton);
            gainRow.Children.Add(new FrameworkElement());
            levelRows.Children.Add(gainRow);
            Grid.SetRow(levelRows, 1);
            left.Children.Add(levelRows);

            // 3. 시각화
            var viz = new Grid { MinHeight = 90, ClipToBounds = true, Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x13)) };
            var image = UiKit.Id(new Image { Source = _viz.Bitmap, Stretch = Stretch.Fill, Margin = new Thickness(40, 0, 0, 0) }, "VizImage");
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality);
            viz.Children.Add(image);
            _axis = new Canvas { IsHitTestVisible = false };
            viz.Children.Add(_axis);
            viz.SizeChanged += (s, e) => _viz.LayoutAxis(_axis);
            _vizMessage = UiKit.Id(new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(56, 12, 16, 12), Visibility = Visibility.Collapsed }, "VizMessage");
            viz.Children.Add(_vizMessage);
            var vizRow = new Grid();
            vizRow.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 120 });
            vizRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            vizRow.Children.Add(viz);
            var health = _healthPanel = BuildHealthPanel();
            Grid.SetRow(health, 1);
            vizRow.Children.Add(health);
            Grid.SetRow(vizRow, 2);
            left.Children.Add(vizRow);

            // 4. 녹음 제어
            var ctrl = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            _recordButton = UiKit.Id(new Button { Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0), ToolTip = "녹음 시작 (Space)" }, "RecordButton");
            var dot = new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            var recContent = new StackPanel { Orientation = Orientation.Horizontal };
            recContent.Children.Add(dot);
            recContent.Children.Add(new TextBlock { Text = "녹음" });
            _recordButton.Content = recContent;
            _recordButton.Click += (s, e) => StartRecording();
            _pauseButton = UiKit.Id(new Button { Content = "❚❚ 일시정지", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0), ToolTip = "일시정지 / 재개 (Space). 일시정지한 구간은 파일에 들어가지 않습니다." }, "PauseButton");
            _pauseButton.Click += (s, e) => TogglePause();
            _stopButton = UiKit.Id(new Button { Content = "■ 중지", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 12, 0), ToolTip = "중지하고 저장 (Ctrl+.)" }, "StopButton");
            _stopButton.Click += (s, e) => StopRecording(null);
            _stateText = UiKit.Id(new TextBlock { VerticalAlignment = VerticalAlignment.Center }, "StateText");
            _stateText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            _timerText = UiKit.Id(new TextBlock { FontFamily = Mono, FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Text = "00:00:00" }, "TimerText");
            DockPanel.SetDock(_timerText, Dock.Right);
            ctrl.Children.Add(_timerText);
            foreach (var el in new FrameworkElement[] { _recordButton, _pauseButton, _stopButton })
            {
                DockPanel.SetDock(el, Dock.Left);
                ctrl.Children.Add(el);
            }
            ctrl.Children.Add(_stateText);
            Grid.SetRow(ctrl, 3);
            left.Children.Add(ctrl);

            var keys = UiKit.FieldLabel("Space 녹음·일시정지 · Ctrl+. 중지 · 다른 버튼·목록을 누른 뒤에는 Esc 후 Space");
            keys.TextWrapping = TextWrapping.Wrap;
            keys.FontSize = 11;
            keys.Margin = new Thickness(0, 6, 0, 0);
            keys.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            Grid.SetRow(keys, 4);
            left.Children.Add(keys);

            _statusText = UiKit.Id(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MinHeight = 18 }, "StatusText");
            _statusText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            Grid.SetRow(_statusText, 5);
            left.Children.Add(_statusText);

            // 자막: 한 섹션에 [실시간 | 녹음 파일] — 한 번에 하나만 보인다(사용자 요청: 두 섹션을 하나로)
            _livePanel = new LiveCaptionPanel(_m, SetStatus) { BorderThickness = new Thickness(0), Margin = new Thickness(0), Padding = new Thickness(0) };
            _livePanel.Changed += () => { UpdateLiveCaption(); UpdateCaptionTabs(); };
            _livePanel.RecordingCaptionsSaved += path => _transcriptPanel?.RefreshLive(path);
            _livePanel.MonitorOn = () => _monitorOn;
            _livePanel.TurnOnMonitor = () =>
            {
                _monitorOn = true;
                _monitorCheck.IsChecked = true;
                Save(KeyMonitor, "true");
                UpdateCapture();
            };
            _transcriptPanel = new TranscriptPanel(_m, PlayAt, SetStatus, path => RefreshFiles(path)) { Margin = new Thickness(0), MinHeight = 120 };
            var captions = BuildCaptionSection();
            Grid.SetRow(captions, 7);
            left.Children.Add(captions);

            // 오른쪽: 녹음 파일
            var right = new DockPanel();
            right.SetResourceReference(Panel.BackgroundProperty, "SurfaceBackground");
            var rightBorder = new Border { BorderThickness = new Thickness(1, 0, 0, 0), Child = right };
            rightBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            Grid.SetColumn(rightBorder, 1);
            Children.Add(rightBorder);

            var head = new DockPanel { Margin = new Thickness(10, 10, 6, 4) };
            var title = new TextBlock { Text = "녹음 파일", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(title, Dock.Left);
            head.Children.Add(title);
            _countText = UiKit.Id(UiKit.FieldLabel(""), "FileCount");
            _countText.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(_countText, Dock.Left);
            head.Children.Add(_countText);
            var headButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var refreshFiles = UiKit.Id(UiKit.SmallButton("↻", "목록 새로 고침"), "FileRefreshButton");
            refreshFiles.Click += (s, e) => RefreshFiles();
            var explorer = UiKit.Id(UiKit.SmallButton("탐색기", "탐색기에서 녹음 폴더 열기"), "ExplorerButton");
            explorer.Click += (s, e) => OpenInExplorer();
            _folderButton = UiKit.Id(UiKit.SmallButton("폴더…", "녹음 폴더 바꾸기"), "FolderButton");
            _folderButton.Click += (s, e) => ChooseFolder();
            headButtons.Children.Add(refreshFiles);
            headButtons.Children.Add(explorer);
            headButtons.Children.Add(_folderButton);
            head.Children.Add(headButtons);
            DockPanel.SetDock(head, Dock.Top);
            right.Children.Add(head);

            _folderText = UiKit.Id(new TextBlock { FontFamily = Mono, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 6) }, "FolderText");
            _folderText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            DockPanel.SetDock(_folderText, Dock.Top);
            right.Children.Add(_folderText);

            var actions = BuildFileActions();
            DockPanel.SetDock(actions, Dock.Bottom);
            right.Children.Add(actions);

            _list = UiKit.Id(new ListBox { BorderThickness = new Thickness(0, 1, 0, 1), HorizontalContentAlignment = HorizontalAlignment.Stretch }, "FileList");
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            _list.SetResourceReference(Control.BackgroundProperty, "SurfaceBackground");
            _list.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            _list.SelectionChanged += (s, e) => OnFileSelected();
            _list.MouseDoubleClick += (s, e) => { if (SelectedFile != null && !(e.OriginalSource is DependencyObject d && IsInRenameBox(d))) TogglePlay(); };
            _list.SelectionMode = SelectionMode.Extended;
            _list.PreviewKeyDown += OnListKeyDown;
            _list.ContextMenu = BuildFileMenu();
            right.Children.Add(_list);
        }

        // ───────────────────────── 자막(실시간 | 녹음 파일) ─────────────────────────

        private RadioButton _liveTab, _fileTab, _makeTab;

        private Border BuildCaptionSection()
        {
            var border = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(6, 4, 6, 6), Margin = new Thickness(0, 8, 0, 0) };
            border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            var root = new DockPanel();
            var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            tabs.Children.Add(new TextBlock { Text = "자막", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
            string group = "captions-" + GetHashCode();
            _liveTab = UiKit.Id(new RadioButton { Content = "실시간", GroupName = group, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "말하는 동안 바로 받아쓴 글(모니터링 중). 녹음 중에 한 말은 녹음 옆 .live.txt에도 남습니다." }, "CaptionTabLive");
            _fileTab = UiKit.Id(new RadioButton { Content = "녹음 파일", GroupName = group, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "오른쪽에서 고른 녹음의 자막(실시간 자막 또는 만든 자막): 줄 눌러 재생, 고치기, SRT 내보내기." }, "CaptionTabFile");
            _makeTab = UiKit.Id(new RadioButton { Content = "자막 만들기", GroupName = group, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "고른 녹음 전체를 다시 받아써 화자별 자막을 만듭니다(모델·서버·화자 수 선택)." }, "CaptionTabMake");
            foreach (var t in new[] { _liveTab, _fileTab, _makeTab })
            {
                t.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
                t.Checked += (s, e) => UpdateCaptionTabs();
                tabs.Children.Add(t);
            }
            DockPanel.SetDock(tabs, Dock.Top);
            root.Children.Add(tabs);
            var body = new Grid();
            body.Children.Add(_livePanel);
            body.Children.Add(_transcriptPanel);
            body.Children.Add(_transcriptPanel.MakeView);
            _transcriptPanel.TranscriptMade += () => _fileTab.IsChecked = true;
            root.Children.Add(body);
            border.Child = root;
            (_livePanel.IsOn ? _liveTab : _fileTab).IsChecked = true;
            return border;
        }

        /// <summary>고른 탭만 보인다. 실시간 자막이 도는 중이면 탭에 ● 표시(녹음 파일 탭을 보고 있어도 알 수 있게).</summary>
        private void UpdateCaptionTabs()
        {
            if (_liveTab == null)
                return;
            bool live = _liveTab.IsChecked == true;
            _livePanel.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
            _transcriptPanel.Visibility = _fileTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            _transcriptPanel.MakeView.Visibility = _makeTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            _liveTab.Content = _livePanel.Current != null ? "실시간 ●" : "실시간";
        }

        // ───────────────────────── 장치·캡처 ─────────────────────────

        private void LoadDevices()
        {
            List<CaptureDevice> devices;
            try
            {
                devices = MicCapture.ListDevices();
            }
            catch (Exception ex)
            {
                devices = new List<CaptureDevice>();
                SetStatus("녹음 장치 목록을 읽지 못했습니다: " + ex.Message);
            }
            string saved = Setting(KeyDevice) ?? "";
            _loadingDevices = true;
            try
            {
                _deviceCombo.ItemsSource = devices;
                _deviceCombo.SelectedItem = (saved == CaptureDevice.LoopbackPrefix ? devices.FirstOrDefault(d => d.IsLoopback && d.IsDefault) : null)
                    ?? devices.FirstOrDefault(d => saved.Length > 0 && d.SettingValue == saved)
                    ?? devices.FirstOrDefault();
            }
            finally
            {
                _loadingDevices = false;
            }
            OpenMicVolume();
            if (devices.Count == 0)
                SetStatus("녹음 장치가 없습니다. 마이크를 연결한 뒤 ↻를 누르세요.");
            if (_capture != null && _recorder == null)
                ReopenCapture();
        }

        /// <summary>선택한 장치 ID. 기본 장치를 골랐으면 null(Windows 기본 장치를 따라감).</summary>
        private string SelectedDeviceId
        {
            get
            {
                var d = _deviceCombo.SelectedItem as CaptureDevice;
                return d == null || d.IsDefault ? null : d.Id;
            }
        }

        /// <summary>입력이 "PC 소리"(출력 장치 루프백)인가 — 넷플릭스·유튜브 자막용. 녹음·마이크 볼륨·마이크 상태는 쓰지 않는다.</summary>
        private bool SelectedIsLoopback { get { return (_deviceCombo.SelectedItem as CaptureDevice)?.IsLoopback == true; } }

        /// <summary>설정에 저장할 장치 값: 기본 마이크 = "", 기본 출력의 PC 소리 = "loopback:", 그 밖은 장치 ID(PC 소리면 앞에 loopback:).</summary>
        private string SelectedDeviceSetting
        {
            get
            {
                var d = _deviceCombo.SelectedItem as CaptureDevice;
                return d == null ? "" : d.IsDefault ? (d.IsLoopback ? CaptureDevice.LoopbackPrefix : "") : d.SettingValue;
            }
        }

        private void OnDeviceChanged()
        {
            if (_loadingDevices)
                return;
            Save(KeyDevice, SelectedDeviceSetting);
            ApplyInputKind();
            OpenMicVolume();
            ReopenCapture();
        }

        private void ReopenCapture()
        {
            CloseCapture();
            UpdateCapture();
        }

        /// <summary>녹음 중이거나(화면과 무관) 모니터링이 켜져 있고 화면이 보이면 마이크를 열고, 아니면 닫는다.</summary>
        private void UpdateCapture()
        {
            bool visible = IsVisible && IsLoaded;
            bool need = _recorder != null || (_monitorOn && visible);
            if (need && _capture == null)
                OpenCapture();
            else if (!need && _capture != null)
                CloseCapture();
            _vizActive = _capture != null && _monitorOn && visible;
            if (visible)
            {
                _tick.Start();
                _slowTick.Start();
            }
            else
            {
                _tick.Stop();
                _slowTick.Stop();
            }
            if (visible)
                _livePanel.RefreshAvailability();     // 설정 창에서 서버를 바꿨을 수 있다
            UpdateLiveCaption();
            UpdateVizMessage();
            UpdateControls();
        }

        /// <summary>
        /// 실시간 자막은 모니터링이 실제로 마이크를 듣는 동안(화면이 보이고 모니터링 체크)만 돈다 — 녹음만 하는 중이거나
        /// 화면이 가려지면 멈추고 대기 중인 요청을 취소한다. 녹음 중이면 줄 시각이 녹음 기준이 된다.
        /// </summary>
        private void UpdateLiveCaption()
        {
            _livePanel.Update(_vizActive && _capture != null ? _capture.SampleRate : 0);
        }

        private bool OpenCapture()
        {
            if (_deviceCombo.Items.Count == 0)
                return false;
            MicCapture capture = null;
            try
            {
                capture = new MicCapture(SelectedDeviceId, SelectedIsLoopback);
                var analyzer = new SpectrumAnalyzer(capture.SampleRate);
                _viz.Reset(analyzer);
                _health.Reset(analyzer.SampleRate, analyzer.FftSize);
                _analyzer = analyzer;
                while (_frames.TryDequeue(out _)) { }
                capture.Samples += OnSamples;
                capture.Faulted += OnCaptureFaulted;
                capture.Start();
                _capture = capture;
                _muted = capture.DeviceMuted;
                _lastSound = DateTime.UtcNow;
                _silenceWarned = false;
                _viz.LayoutAxis(_axis);
                return true;
            }
            catch (Exception ex)
            {
                capture?.Dispose();
                SetStatus("마이크를 열지 못했습니다. " + Describe(ex));
                return false;
            }
        }

        private void CloseCapture()
        {
            var capture = _capture;
            if (capture == null)
                return;
            _capture = null;
            _vizActive = false;
            _livePanel.Stop();
            capture.Samples -= OnSamples;
            capture.Faulted -= OnCaptureFaulted;
            capture.Dispose();
            lock (_levelLock)
            {
                _peakAcc = 0;
                _levelFresh = false;
            }
        }

        private static string Describe(Exception ex)
        {
            var com = ex as COMException;
            int hr = com != null ? com.HResult : ex.HResult;
            if (hr == unchecked((int)0x80070005))
                return "Windows 설정 > 개인 정보 > 마이크에서 '데스크톱 앱이 마이크에 액세스하도록 허용'을 켜세요.";
            if (hr == unchecked((int)0x80070490) || hr == unchecked((int)0x88890004))
                return "장치를 찾을 수 없습니다. 연결을 확인하고 ↻를 누르세요.";
            if (hr == unchecked((int)0x8889000A))
                return "다른 프로그램이 장치를 독점 모드로 쓰고 있습니다.";
            return ex.Message;
        }

        /// <summary>캡처 스레드. 여기서 던진 예외는 MicCapture가 잡아 Faulted로 넘긴다.</summary>
        private void OnSamples(float[] samples, int count)
        {
            bool clipped;
            float peak = AudioMath.ApplyGain(samples, count, _gain, out clipped);
            lock (_levelLock)
            {
                if (peak > _peakAcc)
                    _peakAcc = peak;
                _clipAcc |= clipped;
                _levelFresh = true;
            }
            // 실시간 자막: 녹음 파일과 같은 소리(게인 적용 후). 녹음 중이면 이 블록이 파일의 몇 초에 들어가는지 함께 넘긴다
            var rec = _recorder;
            var live = _livePanel.Current;
            if (live != null)
            {
                bool recording = rec != null && !rec.Paused;
                live.Push(samples, count, recording ? rec.Path : null, recording ? (double?)((double)rec.SamplesWritten / rec.SampleRate) : null);
            }
            rec?.Write(samples, count);

            if (!_vizActive)
                return;
            _viz.PushSamples(samples, count);
            var analyzer = _analyzer;
            analyzer?.Add(samples, count, frame =>
            {
                var level = _viz.TakeLevel();
                if (_frames.Count < 256)
                    _frames.Enqueue((frame, level.PeakDb, level.RmsDb));
            });
        }

        private void OnCaptureFaulted(Exception ex)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                bool wasRecording = _recorder != null;
                if (wasRecording)
                    StopRecording("장치 연결이 끊겨 녹음을 멈추고 저장했습니다");
                CloseCapture();
                UpdateCapture();
                if (!wasRecording)
                    SetStatus("마이크가 멈췄습니다. " + Describe(ex));
            }));
        }

        // ───────────────────────── 녹음 ─────────────────────────

        private void StartRecording()
        {
            if (_recorder != null)
                return;
            StopPlayback();
            try
            {
                Directory.CreateDirectory(_folder);
            }
            catch (Exception ex)
            {
                SetStatus("녹음 폴더를 만들지 못했습니다: " + ex.Message);
                return;
            }
            if (_capture == null && !OpenCapture())
                return;
            string path = RecordingFiles.NewPath(_folder, DateTime.Now);
            try
            {
                _recorder = new WavRecorder(path, _capture.SampleRate);
            }
            catch (Exception ex)
            {
                SetStatus("녹음 파일을 만들지 못했습니다: " + ex.Message);
                UpdateCapture();
                return;
            }
            _pauseCount = 0;
            SetStatus(_muted ? "장치가 음소거되어 있습니다. 무음으로 녹음될 수 있습니다 — Windows 소리 설정을 확인하세요." : "녹음 중: " + System.IO.Path.GetFileName(path));
            UpdateCapture();
            RefreshFiles();
        }

        private void TogglePause()
        {
            var rec = _recorder;
            if (rec == null)
                return;
            rec.Paused = !rec.Paused;
            if (rec.Paused)
                _pauseCount++;
            UpdateControls();
        }

        private void StopRecording(string note)
        {
            var rec = _recorder;
            if (rec == null)
                return;
            _recorder = null;
            string error = null;
            try
            {
                rec.Dispose();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            UpdateCapture();
            RefreshFiles(rec.Path);
            string name = System.IO.Path.GetFileName(rec.Path);
            if (error != null)
                SetStatus("녹음을 마무리하지 못했습니다(" + error + "). 목록에서 '복구'를 시도하세요: " + name);
            else
                SetStatus((note ?? "저장했습니다") + ": " + name + " (" + Format(rec.Duration) + ")");
        }

        private void OnUnloaded()
        {
            // 팝업을 닫거나 퍼스펙티브를 닫음 → 녹음을 저장하고 장치를 놓는다(플러그인 종료 알림이 없으므로 여기서 마무리)
            StopRecording("창을 닫아 녹음을 저장했습니다");
            _livePanel.Stop();
            _transcriptPanel.Shutdown();
            CloseCapture();
            StopPlayback();
            StopAutoLevel(null);
            _measureCancel?.Cancel();
            CloseMicVolume();
            _tick.Stop();
            _slowTick.Stop();
            if (_saveGain.IsEnabled)
            {
                _saveGain.Stop();
                Save(KeyGain, _gainSlider.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            // 글 입력 중이거나 자막 패널·콤보 상자에 포커스가 있으면 키를 가로채지 않는다
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (focused is TextBox || focused is ComboBox || focused is ComboBoxItem || (focused is Visual && _transcriptPanel.IsAncestorOf(focused)))
                return;
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && focused != this)
            {
                Keyboard.Focus(this);       // 컨트롤에서 빠져나와 Space를 다시 녹음 단축키로
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && !SpaceBelongsTo(focused))
            {
                if (_recorder == null)
                    StartRecording();
                else
                    TogglePause();
                e.Handled = true;
            }
            else if (e.Key == Key.OemPeriod && Keyboard.Modifiers == ModifierKeys.Control)
            {
                StopRecording(null);
                e.Handled = true;
            }
        }

        /// <summary>
        /// Space를 그 컨트롤에 맡길지: 체크 상자·버튼·라디오·목록·슬라이더·메뉴는 Space가 제 동작이다(체크 상자를 Space로 켜다 녹음이 시작되던 문제, Codex UX 리뷰 2).
        /// 녹음 제어 버튼(녹음·일시정지·중지)은 예외 — 누른 뒤에도 Space로 일시정지할 수 있게.
        /// </summary>
        /// <summary>
        /// 입력 종류에 맞게 화면을 바꾼다. PC 소리(루프백)면: 녹음은 된다(실시간 자막과 함께 저장해 들으며 확인 — 사용자 요청, 2026-12-13), Windows 마이크 볼륨·자동 맞춤·마이크 상태 숨김(출력 장치 볼륨을 건드리면 안 되고,
        /// 마이크 품질 판정 기준이 맞지 않는다). 실시간 자막의 소리 크기 맞춤(AGC)은 켜 둔다 — PC 소리는 원본보다 13 dB쯤 작게 들어와
        /// 끄면 글자 오류율이 17.6% → 33.3%로 나빠졌다(docs/기획/시스템-소리-자막.md 측정). 장치 목록에서 "PC 소리 — …"를 고르면 된다.
        /// </summary>
        private void ApplyInputKind()
        {
            bool loopback = SelectedIsLoopback;
            var mic = loopback ? Visibility.Collapsed : Visibility.Visible;
            if (_micVolRow != null) _micVolRow.Visibility = mic;
            if (_autoLevelButton != null) _autoLevelButton.Visibility = mic;
            if (_healthPanel != null) _healthPanel.Visibility = mic;
            _recordButton.ToolTip = loopback
                ? "PC 소리 녹음 시작 (Space) — 자막이 맞는지 들으며 확인하는 개인 용도로만 쓰세요(스트리밍 콘텐츠를 공유·배포하면 약관·저작권 문제)"
                : "녹음 시작 (Space)";
            if (loopback)
                OpenMicVolumeNone();
            else
                OpenMicVolume();
            UpdateControls();
        }

        private bool SpaceBelongsTo(DependencyObject focused)
        {
            if (focused == _recordButton || focused == _pauseButton || focused == _stopButton)
                return false;
            return focused is ButtonBase || focused is ListBoxItem || focused is Selector || focused is Slider || focused is MenuItem || focused is ScrollBar;
        }

        private void UpdateControls()
        {
            var rec = _recorder;
            bool recording = rec != null;
            _recordButton.IsEnabled = !recording;
            _pauseButton.IsEnabled = recording;
            _stopButton.IsEnabled = recording;
            _pauseButton.Content = recording && rec.Paused ? "▶ 재개" : "❚❚ 일시정지";
            _deviceCombo.IsEnabled = !recording;
            _folderButton.IsEnabled = !recording;
            if (!recording)
                _stateText.Text = _capture != null ? "대기 · " + _capture.DeviceName : "대기";
            else if (rec.Paused)
                _stateText.Text = "일시정지 (" + _pauseCount + "회)";
            else
                _stateText.Text = "● 녹음 중";
            if (!recording)
                _timerText.Text = "00:00:00";
            UpdateFileButtons();
        }

        // ───────────────────────── 화면 갱신(타이머) ─────────────────────────

        private void OnTick()
        {
            UpdateLevel();
            if (_vizActive)
                UpdateViz();
            var rec = _recorder;
            if (rec != null)
                _timerText.Text = Format(rec.Duration, true);
            UpdatePlayer();
            if (_player != null)
                _transcriptPanel.SetPlayPosition(_player.Position.TotalSeconds);
            _livePanel.Tick();
        }

        /// <summary>
        /// 약 2초마다(렌더 타이머와 따로, 낮은 우선순위): 설정(엔진·보정·허용)과 모델 파일을 다시 읽는다 — 설정 창에서 허용을 풀면 곧 멈추고,
        /// 바꾸면 새 설정으로 다시 시작. 실시간 자막 탭의 ● 표시도 여기서. 디스크를 읽으므로 33ms 렌더 타이머에 두지 않는다.
        /// </summary>
        private void OnSlowTick()
        {
            _livePanel.RefreshAvailability();
            _transcriptPanel?.RefreshSettings();     // 설정 > [화자 분리]에서 바꾼 기본 화자 수
            UpdateCaptionTabs();
        }

        private void UpdateLevel()
        {
            float peak;
            bool clip, fresh;
            lock (_levelLock)
            {
                peak = _peakAcc;
                clip = _clipAcc;
                fresh = _levelFresh;
                _peakAcc = 0;
                _clipAcc = false;
                _levelFresh = false;
            }
            var now = DateTime.UtcNow;
            if (_capture == null)
            {
                _meterFill.Width = 0;
                _meterPeak.Visibility = Visibility.Hidden;
                _levelText.Text = "—";
                SetClip(false);
                return;
            }
            if (!fresh)
                return;
            double db = AudioMath.ToDb(peak);
            double width = Math.Max(0, _meterTrack.ActualWidth - 2);
            double frac = Math.Max(0, Math.Min(1, (db + 60) / 60));
            _meterFill.Width = width * frac;
            _meterFill.Fill = db >= -3 ? Brushes.Crimson : db >= -12 ? Brushes.Orange : Brushes.SeaGreen;
            if (db >= _peakHoldDb || (now - _peakHoldAt).TotalSeconds > 1.5)
            {
                _peakHoldDb = db;
                _peakHoldAt = now;
            }
            _meterPeak.Visibility = _peakHoldDb > -60 ? Visibility.Visible : Visibility.Hidden;
            _meterPeak.Margin = new Thickness(Math.Max(0, width * Math.Max(0, Math.Min(1, (_peakHoldDb + 60) / 60)) - 2), 0, 0, 0);
            _levelText.Text = db <= -90 ? "-∞ dBFS" : db.ToString("0.0", CultureInfo.InvariantCulture) + " dBFS";
            if (clip)
                _clipAt = now;
            SetClip((now - _clipAt).TotalSeconds < 2);

            // 입력 없음 안내: 5초 넘게 거의 무음
            if (db > -75)
            {
                _lastSound = now;
                if (_silenceWarned)
                {
                    _silenceWarned = false;
                    UpdateVizMessage();
                }
            }
            else if (!_silenceWarned && (now - _lastSound).TotalSeconds > 5)
            {
                _silenceWarned = true;
                UpdateVizMessage();
            }
        }

        private void SetClip(bool on)
        {
            if (on)
            {
                _clipText.Background = Brushes.Crimson;
                _clipText.Foreground = Brushes.White;
            }
            else
            {
                _clipText.Background = null;
                _clipText.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            }
        }

        private void UpdateVizMessage()
        {
            string msg = null;
            if (_capture == null)
                msg = _deviceCombo.Items.Count == 0 ? "녹음 장치가 없습니다"
                    : _monitorOn ? (SelectedIsLoopback ? "PC 소리를 받지 못했습니다" : "마이크를 열지 못했습니다") + " — 아래 메시지를 확인하세요"
                    : SelectedIsLoopback ? "모니터링 꺼짐 — 켜면 PC에서 나오는 소리로 실시간 자막을 만듭니다" : "모니터링 꺼짐 — 마이크를 닫았습니다";
            else if (!_monitorOn)
                msg = "모니터링 꺼짐 — 녹음은 계속됩니다";
            else if (_muted)
                msg = "장치가 음소거되어 입력이 없습니다 — Windows 소리 설정 또는 마이크 스위치를 확인하세요";
            else if (_silenceWarned)
                msg = _capture.IsLoopback ? "재생 중인 소리가 없습니다 — 영상·음악을 재생하면 자막이 나옵니다(" + _capture.DeviceName + "로 나가는 소리)"
                    : "입력이 거의 없습니다 — 장치 음소거, 마이크 스위치, Windows 개인 정보(마이크 접근) 설정을 확인하세요";
            _vizMessage.Text = msg ?? "";
            _vizMessage.Visibility = msg == null ? Visibility.Collapsed : Visibility.Visible;
            if (_capture == null || !_monitorOn)
            {
                _viz.Clear();
                _health.Clear();
                ShowHealthIdle();
            }
        }

        private void UpdateViz()
        {
            bool any = false;
            while (_frames.TryDequeue(out var item))
            {
                any = true;
                _viz.AddFrame(item.Frame, item.PeakDb, item.RmsDb);
                _health.Add(item.Frame);
            }
            _viz.Present(any);
            if (++_healthTicks % 15 == 0)
                UpdateHealth();
        }

        // ───────────────────────── 공통 ─────────────────────────

        private string Setting(string key)
        {
            try { return _m.GetSetting(key); }
            catch (Exception) { return null; }
        }

        private void Save(string key, string value)
        {
            try
            {
                _m.SetSetting(key, value);
            }
            catch (Exception ex)
            {
                SetStatus("설정을 저장하지 못했습니다: " + ex.Message);
            }
        }

        private void SetStatus(string text)
        {
            _statusText.Text = text ?? "";
        }

        private static string Format(TimeSpan t, bool hours = false)
        {
            int total = (int)Math.Floor(t.TotalSeconds);
            int h = total / 3600, m = total / 60 % 60, s = total % 60;
            return hours || h > 0
                ? h.ToString("00") + ":" + m.ToString("00") + ":" + s.ToString("00")
                : m.ToString("00") + ":" + s.ToString("00");
        }

        private static string FormatSize(long bytes)
        {
            return bytes >= 1024 * 1024
                ? (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
                : (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
        }

        /// <summary>어두운 남색 → 파랑 → 청록 → 초록 → 노랑 → 흰색(256단계, BGRA int).</summary>
    }
}
