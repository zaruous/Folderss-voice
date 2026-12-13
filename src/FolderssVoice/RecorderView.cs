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
    internal sealed class RecorderView : Grid
    {
        private const string KeyFolder = "folder", KeyGain = "gainDb", KeyMonitor = "monitor", KeyDevice = "device";
        // 시각화 비트맵(늘려서 그림): 왼쪽 위 스펙트로그램(0 ~ SGW), 오른쪽 위 지금 스펙트럼(SPX ~ BW), 아래 파형(WY ~ BH). 위 둘은 주파수 행(SH)을 같이 쓴다.
        private const int BW = 560, BH = 240, SGW = 420, SPX = 426, SH = 176, WY = 184;
        private const double FMin = 50;
        private const double DbFloor = -100, DbRange = 80;     // 색 범위: -100 ~ -20 dBFS
        private const int WaveRing = 24000;
        private static readonly int Bg = unchecked((int)0xFF0E1013);
        private static readonly int HighBandBg = unchecked((int)0xFF191A2A);
        private static readonly int[] Palette = BuildPalette();
        private static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Consolas, Courier New");

        private readonly IPluginManager _m;
        private readonly DispatcherTimer _tick;
        private readonly DispatcherTimer _saveGain;

        // 캡처 스레드와 공유
        private volatile WavRecorder _recorder;
        private volatile bool _vizActive;
        private volatile float _gain = 1f;
        private SpectrumAnalyzer _analyzer;                    // 캡처 스레드 전용(장치를 열 때 새로 만든다)
        private readonly ConcurrentQueue<float[]> _frames = new ConcurrentQueue<float[]>();
        private readonly object _levelLock = new object();
        private float _peakAcc;
        private bool _clipAcc;
        private bool _levelFresh;
        private readonly object _waveLock = new object();
        private readonly float[] _wave = new float[WaveRing];
        private int _wavePos;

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
        private double _fMax = 8000;
        private int[] _rowLo, _rowHi;
        private readonly int[] _pixels = new int[BW * BH];
        private readonly float[] _specSmooth = new float[SH];
        private float[] _lastFrame;
        private readonly WriteableBitmap _bitmap = new WriteableBitmap(BW, BH, 96, 96, PixelFormats.Bgra32, null);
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
        private int _levelToken;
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
        private int _liveTicks;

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
            ClearPixels();
            RenderBitmap();

            _tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _tick.Tick += (s, e) => OnTick();
            _saveGain = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _saveGain.Tick += (s, e) =>
            {
                _saveGain.Stop();
                Save(KeyGain, _gainSlider.Value.ToString(CultureInfo.InvariantCulture));
            };

            Focusable = true;               // Esc로 컨트롤에서 빠져나오면 화면이 포커스를 받아 Space가 녹음 단축키가 된다
            FocusVisualStyle = null;
            Loaded += (s, e) => { LoadDevices(); RefreshFiles(); UpdateCapture(); };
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
            _deviceCombo = Id(new ComboBox { MinWidth = 200, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center }, "DeviceCombo");
            _deviceCombo.SelectionChanged += (s, e) => OnDeviceChanged();
            var refresh = Id(SmallButton("↻", "장치 목록 새로 고침"), "DeviceRefreshButton");
            refresh.Click += (s, e) => LoadDevices();
            _monitorCheck = Id(new CheckBox { Content = "모니터링", IsChecked = _monitorOn, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0),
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
            _clipText = Id(new TextBlock { Text = "CLIP", FontFamily = Mono, FontSize = 11, Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }, "ClipText");
            _clipText.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            DockPanel.SetDock(_clipText, Dock.Right);
            devRow.Children.Add(_clipText);
            _levelText = Id(new TextBlock { FontFamily = Mono, FontSize = 12, Width = 80, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center }, "LevelText");
            _levelText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            DockPanel.SetDock(_levelText, Dock.Right);
            devRow.Children.Add(_levelText);
            _meterFill = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, Fill = Brushes.SeaGreen };
            _meterPeak = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, Width = 2, Visibility = Visibility.Hidden };
            _meterPeak.SetResourceReference(Shape.FillProperty, "PrimaryText");
            var meterGrid = new Grid();
            meterGrid.Children.Add(_meterFill);
            meterGrid.Children.Add(_meterPeak);
            _meterTrack = Id(new Border { Height = 10, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center, Child = meterGrid, MinWidth = 60 }, "LevelMeter");
            _meterTrack.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            _meterTrack.SetResourceReference(Border.BackgroundProperty, "SurfaceBackground");
            devRow.Children.Add(_meterTrack);
            Grid.SetRow(devRow, 0);
            left.Children.Add(devRow);

            // 2. 마이크 볼륨(Windows) + 녹음 게인 + 자동 맞춤
            var levelRows = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var volRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var volLabel = Label("마이크 볼륨");
            volLabel.Width = 76;
            DockPanel.SetDock(volLabel, Dock.Left);
            volRow.Children.Add(volLabel);
            _micVolSlider = Id(new Slider { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, Width = 150, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsEnabled = false,
                ToolTip = "Windows 마이크 입력 볼륨(소리 설정과 같은 값 — 다른 앱에도 적용됩니다). 장치 앞단에서 키우므로 녹음 게인보다 먼저 올리세요." }, "MicVolumeSlider");
            _micVolSlider.ValueChanged += (s, e) => OnMicVolumeSlider();
            DockPanel.SetDock(_micVolSlider, Dock.Left);
            volRow.Children.Add(_micVolSlider);
            _micVolText = Id(new TextBlock { FontFamily = Mono, FontSize = 12, Width = 48, VerticalAlignment = VerticalAlignment.Center, Text = "—" }, "MicVolumeText");
            DockPanel.SetDock(_micVolText, Dock.Left);
            volRow.Children.Add(_micVolText);
            var volNote = new TextBlock { Text = "Windows 설정", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            volNote.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            volRow.Children.Add(volNote);
            levelRows.Children.Add(volRow);

            var gainRow = new DockPanel();
            var gainLabel = Label("녹음 게인");
            gainLabel.Width = 76;
            DockPanel.SetDock(gainLabel, Dock.Left);
            gainRow.Children.Add(gainLabel);
            _gainSlider = Id(new Slider { Minimum = 0, Maximum = 24, SmallChange = 1, LargeChange = 3, IsSnapToTickEnabled = true, TickFrequency = 1, Value = gainDb, Width = 150, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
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
            _gainText = Id(new TextBlock { FontFamily = Mono, FontSize = 12, Width = 48, VerticalAlignment = VerticalAlignment.Center, Text = "+" + gainDb.ToString("0", CultureInfo.InvariantCulture) + " dB" }, "GainText");
            DockPanel.SetDock(_gainText, Dock.Left);
            gainRow.Children.Add(_gainText);
            _autoLevelButton = Id(SmallButton("자동 맞춤", "평소처럼 몇 초 말하면 말소리가 알맞은 크기(약 -22 dB)가 되게 마이크 볼륨과 녹음 게인을 맞춥니다.\n마이크 볼륨(Windows)을 먼저 올리고, 최대면 녹음 게인으로 채웁니다."), "AutoLevelButton");
            _autoLevelButton.Click += (s, e) => StartAutoLevel();
            DockPanel.SetDock(_autoLevelButton, Dock.Left);
            gainRow.Children.Add(_autoLevelButton);
            gainRow.Children.Add(new FrameworkElement());
            levelRows.Children.Add(gainRow);
            Grid.SetRow(levelRows, 1);
            left.Children.Add(levelRows);

            // 3. 시각화
            var viz = new Grid { MinHeight = 90, ClipToBounds = true, Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x13)) };
            var image = Id(new Image { Source = _bitmap, Stretch = Stretch.Fill, Margin = new Thickness(40, 0, 0, 0) }, "VizImage");
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality);
            viz.Children.Add(image);
            _axis = new Canvas { IsHitTestVisible = false };
            viz.Children.Add(_axis);
            viz.SizeChanged += (s, e) => LayoutAxis();
            _vizMessage = Id(new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(56, 12, 16, 12), Visibility = Visibility.Collapsed }, "VizMessage");
            viz.Children.Add(_vizMessage);
            var vizRow = new Grid();
            vizRow.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 120 });
            vizRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            vizRow.Children.Add(viz);
            var health = BuildHealthPanel();
            Grid.SetRow(health, 1);
            vizRow.Children.Add(health);
            Grid.SetRow(vizRow, 2);
            left.Children.Add(vizRow);

            // 4. 녹음 제어
            var ctrl = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            _recordButton = Id(new Button { Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 6, 0), ToolTip = "녹음 시작 (Space)" }, "RecordButton");
            var dot = new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            var recContent = new StackPanel { Orientation = Orientation.Horizontal };
            recContent.Children.Add(dot);
            recContent.Children.Add(new TextBlock { Text = "녹음" });
            _recordButton.Content = recContent;
            _recordButton.Click += (s, e) => StartRecording();
            _pauseButton = Id(new Button { Content = "❚❚ 일시정지", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 6, 0), ToolTip = "일시정지 / 재개 (Space). 일시정지한 구간은 파일에 들어가지 않습니다." }, "PauseButton");
            _pauseButton.Click += (s, e) => TogglePause();
            _stopButton = Id(new Button { Content = "■ 중지", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 12, 0), ToolTip = "중지하고 저장 (Ctrl+.)" }, "StopButton");
            _stopButton.Click += (s, e) => StopRecording(null);
            _stateText = Id(new TextBlock { VerticalAlignment = VerticalAlignment.Center }, "StateText");
            _stateText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            _timerText = Id(new TextBlock { FontFamily = Mono, FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Text = "00:00:00" }, "TimerText");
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

            var keys = Label("Space 녹음·일시정지 · Ctrl+. 중지 · 다른 버튼·목록을 누른 뒤에는 Esc 후 Space");
            keys.TextWrapping = TextWrapping.Wrap;
            keys.FontSize = 11;
            keys.Margin = new Thickness(0, 6, 0, 0);
            keys.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            Grid.SetRow(keys, 4);
            left.Children.Add(keys);

            _statusText = Id(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MinHeight = 18 }, "StatusText");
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
            _countText = Id(Label(""), "FileCount");
            _countText.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(_countText, Dock.Left);
            head.Children.Add(_countText);
            var headButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var refreshFiles = Id(SmallButton("↻", "목록 새로 고침"), "FileRefreshButton");
            refreshFiles.Click += (s, e) => RefreshFiles();
            var explorer = Id(SmallButton("탐색기", "탐색기에서 녹음 폴더 열기"), "ExplorerButton");
            explorer.Click += (s, e) => OpenInExplorer();
            _folderButton = Id(SmallButton("폴더…", "녹음 폴더 바꾸기"), "FolderButton");
            _folderButton.Click += (s, e) => ChooseFolder();
            headButtons.Children.Add(refreshFiles);
            headButtons.Children.Add(explorer);
            headButtons.Children.Add(_folderButton);
            head.Children.Add(headButtons);
            DockPanel.SetDock(head, Dock.Top);
            right.Children.Add(head);

            _folderText = Id(new TextBlock { FontFamily = Mono, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 6) }, "FolderText");
            _folderText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            DockPanel.SetDock(_folderText, Dock.Top);
            right.Children.Add(_folderText);

            var actions = BuildFileActions();
            DockPanel.SetDock(actions, Dock.Bottom);
            right.Children.Add(actions);

            _list = Id(new ListBox { BorderThickness = new Thickness(0, 1, 0, 1), HorizontalContentAlignment = HorizontalAlignment.Stretch }, "FileList");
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

        private FrameworkElement BuildFileActions()
        {
            var panel = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
            var player = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _playButton = Id(SmallButton("▶", "재생 / 일시정지 (파일 더블클릭)"), "PlayButton");
            _playButton.MinWidth = 32;
            _playButton.Click += (s, e) => TogglePlay();
            DockPanel.SetDock(_playButton, Dock.Left);
            player.Children.Add(_playButton);
            _playTime = Id(new TextBlock { FontFamily = Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Text = "00:00 / 00:00" }, "PlayTime");
            _playTime.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            DockPanel.SetDock(_playTime, Dock.Right);
            player.Children.Add(_playTime);
            _seek = Id(new Slider { Minimum = 0, Maximum = 1, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true }, "SeekSlider");
            _seek.ValueChanged += (s, e) => OnSeek();
            player.Children.Add(_seek);
            panel.Children.Add(player);

            var buttons = new WrapPanel();
            _renameButton = Id(SmallButton("이름 변경", "목록에서 바로 이름을 바꿉니다 (F2)"), "RenameButton");
            _renameButton.Click += (s, e) => BeginRename();
            _repairButton = Id(SmallButton("복구", "쓰는 도중 종료된 파일의 헤더 길이를 고칩니다"), "RepairButton");
            _repairButton.Click += (s, e) => RepairSelected();
            _deleteButton = Id(SmallButton("삭제", "휴지통으로 옮깁니다 (Del)"), "DeleteButton");
            _deleteButton.Click += (s, e) => DeleteSelected();
            _normalizeButton = Id(SmallButton("볼륨 맞추기", "말소리가 알맞은 크기(약 -20 dB)가 되게 이 녹음의 볼륨을 키우거나 줄입니다.\n원본은 휴지통에 '(볼륨 맞추기 전)'으로 남습니다. 자막 시각은 그대로입니다."), "NormalizeButton");
            _normalizeButton.Click += (s, e) => NormalizeSelected();
            buttons.Children.Add(_renameButton);
            buttons.Children.Add(_normalizeButton);
            buttons.Children.Add(_repairButton);
            buttons.Children.Add(_deleteButton);
            _fileLevelText = Id(new TextBlock { FontSize = 11, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap }, "FileLevelText");
            _fileLevelText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            panel.Children.Add(_fileLevelText);
            panel.Children.Add(buttons);

            return panel;
        }

        // ───────────────────────── 마이크 볼륨·자동 맞춤·파일 볼륨 ─────────────────────────

        private void OpenMicVolume()
        {
            CloseMicVolume();
            try
            {
                var v = new MicVolume(SelectedDeviceId);
                v.Changed += () => Dispatcher.BeginInvoke(new Action(ShowMicVolume));
                _micVolume = v;
            }
            catch (Exception)
            {
                _micVolume = null;      // 볼륨을 못 여는 장치 — 녹음 게인만 쓴다
            }
            ShowMicVolume();
        }

        private void CloseMicVolume()
        {
            var v = _micVolume;
            _micVolume = null;
            v?.Dispose();
        }

        /// <summary>Windows 볼륨을 슬라이더에 반영(이 앱·Windows 설정 어디서 바꿨든).</summary>
        private void ShowMicVolume()
        {
            if (_micVolSlider == null)
                return;
            float? scalar = null;
            try { scalar = _micVolume?.Scalar; } catch (Exception) { }
            _syncingMicVol = true;
            try
            {
                _micVolSlider.IsEnabled = scalar.HasValue;
                if (scalar.HasValue)
                    _micVolSlider.Value = Math.Round(scalar.Value * 100);
                _micVolText.Text = scalar.HasValue ? Math.Round(scalar.Value * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "—";
            }
            finally
            {
                _syncingMicVol = false;
            }
        }

        private void OnMicVolumeSlider()
        {
            if (_syncingMicVol || _micVolume == null)
                return;
            try
            {
                _micVolume.Scalar = (float)(_micVolSlider.Value / 100);
                _micVolText.Text = _micVolSlider.Value.ToString("0", CultureInfo.InvariantCulture) + "%";
            }
            catch (Exception ex)
            {
                SetStatus("마이크 볼륨을 바꾸지 못했습니다: " + ex.Message);
            }
        }

        private const int AutoSeconds = 5;

        /// <summary>자동 맞춤: 마이크 상태 측정을 비우고 몇 초 말을 들은 뒤 말소리 크기로 볼륨·게인을 정한다.</summary>
        private void StartAutoLevel()
        {
            if (_autoTimer != null)
            {
                StopAutoLevel("자동 맞춤을 취소했습니다.");
                return;
            }
            if (!_monitorOn)
            {
                _monitorOn = true;
                _monitorCheck.IsChecked = true;
                Save(KeyMonitor, "true");
                UpdateCapture();
            }
            if (!_vizActive)
            {
                SetStatus("마이크를 열지 못해 자동 맞춤을 할 수 없습니다.");
                return;
            }
            _health.Clear();
            _autoLeft = AutoSeconds;
            _autoLevelButton.Content = "취소";
            SetStatus("자동 맞춤: 평소처럼 말해 보세요… " + _autoLeft + "초");
            _autoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _autoTimer.Tick += (s, e) =>
            {
                if (--_autoLeft > 0)
                {
                    SetStatus("자동 맞춤: 평소처럼 말해 보세요… " + _autoLeft + "초");
                    return;
                }
                FinishAutoLevel();
            };
            _autoTimer.Start();
        }

        private void StopAutoLevel(string status)
        {
            _autoTimer?.Stop();
            _autoTimer = null;
            if (_autoLevelButton != null)
                _autoLevelButton.Content = "자동 맞춤";
            if (status != null)
                SetStatus(status);
        }

        private void FinishAutoLevel()
        {
            var speech = _health.Evaluate()[0];     // 말소리(게인 적용 후)
            if (!speech.Value.HasValue)
            {
                StopAutoLevel("자동 맞춤: 말소리를 듣지 못했습니다. 마이크에 대고 말하면서 다시 눌러 보세요.");
                return;
            }
            double? winDb = null;
            float minDb = 0, maxDb = 0;
            try
            {
                if (_micVolume != null)
                {
                    winDb = _micVolume.Db;
                    minDb = _micVolume.MinDb;
                    maxDb = _micVolume.MaxDb;
                }
            }
            catch (Exception) { winDb = null; }
            double gainBefore = _gainSlider.Value;
            var plan = AudioLevel.PlanMic(speech.Value.Value, winDb, minDb, maxDb, gainBefore);
            string winText = "";
            try
            {
                if (plan.WindowsDb.HasValue && winDb.HasValue && Math.Abs(plan.WindowsDb.Value - winDb.Value) > 0.2)
                {
                    _micVolume.Db = (float)plan.WindowsDb.Value;
                    winText = "마이크 볼륨 " + Math.Round(_micVolume.Scalar * 100) + "%, ";
                }
            }
            catch (Exception ex)
            {
                winText = "(마이크 볼륨은 못 바꿈: " + ex.Message + ") ";
            }
            _gainSlider.Value = plan.GainDb;
            ShowMicVolume();
            double after = speech.Value.Value + (plan.WindowsDb.HasValue && winDb.HasValue ? plan.WindowsDb.Value - winDb.Value : 0) + (plan.GainDb - gainBefore);
            string tail = after < AudioLevel.MicTargetDb - 6
                ? " 최대로 올려도 작습니다 — 마이크를 입 가까이 두세요."
                : "";
            StopAutoLevel("자동 맞춤: 말소리 " + speech.Value.Value.ToString("0") + " dB → 약 " + after.ToString("0") + " dB (" + winText + "녹음 게인 +" + plan.GainDb.ToString("0") + " dB)." + tail);
            _health.Clear();
        }

        /// <summary>고른 녹음의 크기를 백그라운드에서 재서 보인다.</summary>
        private void MeasureSelected()
        {
            var f = SelectedFile;
            int token = ++_levelToken;
            _fileLevelText.Text = "";
            if (f == null || !f.Valid || f.NeedsRepair || f.ActualDataBytes <= 0)
                return;
            _fileLevelText.Text = "볼륨: 재는 중…";
            string path = f.Path;
            System.Threading.Tasks.Task.Run(() =>
            {
                int rate;
                var samples = WavAudio.ReadMono(path, out rate);
                return AudioLevel.Measure(samples, rate);
            }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (token != _levelToken)
                    return;
                if (t.IsFaulted)
                {
                    _fileLevelText.Text = "볼륨: 읽지 못함";
                    return;
                }
                var l = t.Result;
                string judge = l.SpeechDb < -35 ? " — 작음, [볼륨 맞추기] 권장" : l.SpeechDb > -10 ? " — 큼" : " — 알맞음";
                _fileLevelText.Text = "볼륨: 말소리 " + l.SpeechDb.ToString("0") + " dB · 최고 " + l.PeakDb.ToString("0") + " dB" + judge;
            })));
        }

        /// <summary>고른 녹음의 볼륨 맞추기: 원본은 휴지통에 '(볼륨 맞추기 전)'으로, 같은 이름에 새로 쓴다(자막 시각은 그대로).</summary>
        private void NormalizeSelected()
        {
            var f = SelectedFile;
            if (f == null || (_recorder != null && string.Equals(_recorder.Path, f.Path, StringComparison.OrdinalIgnoreCase)))
                return;
            string path = f.Path;
            StopPlayback();
            _normalizeButton.IsEnabled = false;
            SetStatus("볼륨을 맞추는 중…");
            System.Threading.Tasks.Task.Run(() =>
            {
                int rate;
                var samples = WavAudio.ReadMono(path, out rate);
                var level = AudioLevel.Measure(samples, rate);
                double gain = AudioLevel.FileGainDb(level);
                if (Math.Abs(gain) < 1)
                    return (double?)null;
                string dir = System.IO.Path.GetDirectoryName(path);
                string backup = System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(path) + " (볼륨 맞추기 전)" + System.IO.Path.GetExtension(path));
                System.IO.File.Copy(path, backup, true);
                RecycleBin.Send(backup);
                AudioLevel.ApplyWithLimit(samples, gain);
                WavAudio.WriteMono16(path, samples, rate);
                return (double?)gain;
            }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (t.IsFaulted)
                    SetStatus("볼륨을 맞추지 못했습니다: " + t.Exception.GetBaseException().Message);
                else if (t.Result == null)
                    SetStatus("이미 알맞은 크기입니다 — 바꾸지 않았습니다.");
                else
                    SetStatus("볼륨을 " + (t.Result.Value > 0 ? "+" : "") + t.Result.Value.ToString("0.0") + " dB 맞췄습니다. 원본은 휴지통에 '(볼륨 맞추기 전)'으로 있습니다.");
                RefreshFiles(path);
                MeasureSelected();
                UpdateFileButtons();
            })));
        }

        // ───────────────────────── 자막(실시간 | 녹음 파일) ─────────────────────────

        private RadioButton _liveTab, _fileTab;

        private Border BuildCaptionSection()
        {
            var border = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(6, 4, 6, 6), Margin = new Thickness(0, 8, 0, 0) };
            border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            var root = new DockPanel();
            var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            tabs.Children.Add(new TextBlock { Text = "자막", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
            string group = "captions-" + GetHashCode();
            _liveTab = Id(new RadioButton { Content = "실시간", GroupName = group, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "말하는 동안 바로 받아쓴 글(모니터링 중). 녹음 중에 한 말은 녹음 옆 .live.txt에도 남습니다." }, "CaptionTabLive");
            _fileTab = Id(new RadioButton { Content = "녹음 파일", GroupName = group, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "오른쪽에서 고른 녹음으로 화자별 자막을 만들고 고칩니다." }, "CaptionTabFile");
            foreach (var t in new[] { _liveTab, _fileTab })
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
            _transcriptPanel.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
            _liveTab.Content = _livePanel.Current != null ? "실시간 ●" : "실시간";
        }

        // ───────────────────────── 마이크 상태 ─────────────────────────

        /// <summary>게이지 하나: 색 구간(나쁨·주의·좋음) 막대 위에 지금 값 표시.</summary>
        private sealed class HealthGauge
        {
            public double Min, Max;
            public Ellipse Dot;
            public TextBlock Value;
            public Canvas Marker;
            public Grid Bar;
            public Rectangle Needle;
        }

        private static Brush GradeBrush(HealthGrade g)
        {
            switch (g)
            {
                case HealthGrade.Good: return Brushes.SeaGreen;
                case HealthGrade.Warn: return Brushes.DarkOrange;
                case HealthGrade.Bad: return Brushes.Crimson;
                default: return Brushes.Gray;
            }
        }

        /// <summary>그림 아래 한 줄: [마이크 상태 종합] + 게이지 4개(말소리 크기·고음·잡음·말/잡음 차이), 그 아래 할 일 한 줄.</summary>
        /// <summary>다섯 단계 색: 아주좋음 진초록 · 좋음 초록 · 보통 주황 · 나쁨 빨강 · 아주나쁨 진빨강.</summary>
        private static Brush LevelBrush(HealthItem overall)
        {
            if (!overall.Value.HasValue)
                return Brushes.Gray;
            switch ((int)overall.Value.Value)
            {
                case 0: return Brushes.ForestGreen;
                case 1: return Brushes.SeaGreen;
                case 2: return Brushes.DarkOrange;
                case 3: return Brushes.Crimson;
                default: return Brushes.DarkRed;
            }
        }

        private Border BuildHealthPanel()
        {
            var border = new Border { Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(8, 6, 8, 6), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                ToolTip = "마이크 상태: 최근 몇 초의 소리로 녹음·실시간 자막에 알맞은지 판정합니다(모니터링이 켜져 있을 때). 말을 해야 크기·고음을 잴 수 있습니다." };
            border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            border.SetResourceReference(Border.BackgroundProperty, "SurfaceBackground");
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            for (int i = 0; i < 4; i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 70 });
            var head = new StackPanel { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(new TextBlock { Text = "마이크 상태", FontSize = 11.5, Margin = new Thickness(0, 0, 0, 2) });
            ((TextBlock)head.Children[0]).SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            _healthOverall = Id(new TextBlock { TextWrapping = TextWrapping.Wrap, Padding = new Thickness(8, 3, 8, 3), Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Background = Brushes.Gray }, "MicHealthOverall");
            head.Children.Add(_healthOverall);
            grid.Children.Add(head);
            AddGauge(grid, "MicHealthSpeech", -70, 0, new[] { (-70.0, MicHealth.SpeechBad, HealthGrade.Bad), (MicHealth.SpeechBad, MicHealth.SpeechWarn, HealthGrade.Warn), (MicHealth.SpeechWarn, MicHealth.SpeechLoud, HealthGrade.Good), (MicHealth.SpeechLoud, 0.0, HealthGrade.Warn) },
                "말할 때 소리 크기(dBFS). 너무 작으면 받아쓰기가 비어 나오고, 너무 크면 깨집니다.");
            AddGauge(grid, "MicHealthTilt", -60, -10, new[] { (-60.0, MicHealth.TiltBad, HealthGrade.Bad), (MicHealth.TiltBad, MicHealth.TiltWarn, HealthGrade.Warn), (MicHealth.TiltWarn, -10.0, HealthGrade.Good) },
                "말소리의 고음(4~8kHz) ÷ 저음(1kHz 아래). 낮으면 먹먹한 소리 — 'ㅅ·ㅊ·ㅎ' 같은 자음이 약해 실시간 자막이 크게 틀립니다. 정상 음성 약 -16 ~ -24dB. (스펙트럼에서 살짝 칠한 위쪽이 이 대역)");
            AddGauge(grid, "MicHealthNoise", -90, -30, new[] { (-90.0, MicHealth.NoiseWarn, HealthGrade.Good), (MicHealth.NoiseWarn, MicHealth.NoiseBad, HealthGrade.Warn), (MicHealth.NoiseBad, -30.0, HealthGrade.Bad) },
                "말하지 않을 때의 소리 크기(dBFS). 높으면 주변 소음이나 마이크 잡음이 큽니다.");
            AddGauge(grid, "MicHealthSnr", 0, 50, new[] { (0.0, MicHealth.SnrBad, HealthGrade.Bad), (MicHealth.SnrBad, MicHealth.SnrWarn, HealthGrade.Warn), (MicHealth.SnrWarn, 50.0, HealthGrade.Good) },
                "말소리가 잡음보다 얼마나 큰가(dB). 클수록 좋습니다.");
            border.Child = grid;
            ShowHealthIdle();
            return border;
        }

        private static readonly string[] GaugeNames = { "말소리", "고음", "잡음", "말/잡음" };    // 짧게(자세한 뜻은 툴팁)

        private void AddGauge(Grid host, string id, double min, double max, (double From, double To, HealthGrade Grade)[] zones, string tip)
        {
            var g = new HealthGauge { Min = min, Max = max };
            var cell = new StackPanel { Margin = new Thickness(_gauges.Count == 0 ? 0 : 10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
            Grid.SetColumn(cell, _gauges.Count + 1);
            host.Children.Add(cell);
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            g.Dot = new Ellipse { Width = 8, Height = 8, Fill = Brushes.Gray, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(g.Dot, Dock.Left);
            head.Children.Add(g.Dot);
            g.Value = Id(new TextBlock { FontFamily = Mono, FontSize = 11, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) }, id);
            DockPanel.SetDock(g.Value, Dock.Right);
            head.Children.Add(g.Value);
            head.Children.Add(new TextBlock { Text = GaugeNames[_gauges.Count], FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            cell.Children.Add(head);

            var bar = new Grid { Height = 8 };
            foreach (var z in zones)
            {
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, z.To - z.From), GridUnitType.Star) });
                var r = new Rectangle { Fill = GradeBrush(z.Grade), Opacity = 0.45, RadiusX = 1, RadiusY = 1, Margin = new Thickness(0, 0, 1, 0) };
                Grid.SetColumn(r, bar.ColumnDefinitions.Count - 1);
                bar.Children.Add(r);
            }
            g.Bar = bar;
            g.Marker = new Canvas { IsHitTestVisible = false };
            Grid.SetColumnSpan(g.Marker, zones.Length);
            g.Needle = new Rectangle { Width = 3, Height = 12, Fill = Brushes.White, Stroke = Brushes.Black, StrokeThickness = 0.5, Visibility = Visibility.Hidden };
            Canvas.SetTop(g.Needle, -2);
            g.Marker.Children.Add(g.Needle);
            bar.Children.Add(g.Marker);
            cell.Children.Add(bar);
            _gauges.Add(g);
        }

        private void ShowHealthIdle()
        {
            _healthOverall.Text = _capture == null || !_monitorOn ? "꺼짐" : "재는 중";
            _healthOverall.Background = Brushes.Gray;
            _healthOverall.ToolTip = null;
            foreach (var g in _gauges)
            {
                g.Value.Text = "—";
                g.Dot.Fill = Brushes.Gray;
                g.Needle.Visibility = Visibility.Hidden;
                g.Bar.Opacity = 0.3;        // 측정 전: 색 구간을 흐리게(Codex UX 리뷰 9)
            }
        }

        /// <summary>약 0.5초마다: 쌓인 FFT 프레임으로 판정해 게이지와 종합을 고친다.</summary>
        private void UpdateHealth()
        {
            var items = _health.Evaluate((DateTime.UtcNow - _clipAt).TotalSeconds < 2);
            var overall = MicHealth.Overall(items);
            _healthOverall.Text = overall.Text;
            _healthOverall.Background = LevelBrush(overall);
            _healthOverall.ToolTip = overall.Advice ?? (overall.Grade == HealthGrade.Unknown ? "말을 해 보면 크기·고음을 잽니다." : "녹음·실시간 자막에 알맞습니다.");
            for (int i = 0; i < _gauges.Count && i < items.Count; i++)
            {
                var g = _gauges[i];
                var it = items[i];
                g.Value.Text = it.Value.HasValue ? it.Text : "—";
                g.Bar.Opacity = it.Value.HasValue ? 1 : 0.3;
                g.Dot.Fill = GradeBrush(it.Grade);
                g.Value.ToolTip = it.Advice ?? it.Text;
                if (it.Value.HasValue && g.Marker.ActualWidth > 0)
                {
                    double frac = Math.Max(0, Math.Min(1, (it.Value.Value - g.Min) / (g.Max - g.Min)));
                    Canvas.SetLeft(g.Needle, frac * g.Marker.ActualWidth - 1.5);
                    g.Needle.Visibility = Visibility.Visible;
                }
                else
                    g.Needle.Visibility = Visibility.Hidden;
            }
        }

        private static T Id<T>(T element, string automationId) where T : DependencyObject
        {
            AutomationProperties.SetAutomationId(element, automationId);
            return element;
        }

        private static TextBlock Label(string text)
        {
            var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            return t;
        }

        private static Button SmallButton(string text, string tip)
        {
            return new Button { Content = text, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 4, 0), ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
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
                _deviceCombo.SelectedItem = devices.FirstOrDefault(d => saved.Length > 0 && d.Id == saved) ?? devices.FirstOrDefault();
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

        private void OnDeviceChanged()
        {
            if (_loadingDevices)
                return;
            Save(KeyDevice, SelectedDeviceId ?? "");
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
                _tick.Start();
            else
                _tick.Stop();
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
                capture = new MicCapture(SelectedDeviceId);
                var analyzer = new SpectrumAnalyzer(capture.SampleRate);
                BuildRowMap(analyzer);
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
                LayoutAxis();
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
            lock (_waveLock)
            {
                for (int i = 0; i < count; i++)
                {
                    _wave[_wavePos] = samples[i];
                    if (++_wavePos == WaveRing)
                        _wavePos = 0;
                }
            }
            var analyzer = _analyzer;
            analyzer?.Add(samples, count, frame =>
            {
                if (_frames.Count < 256)
                    _frames.Enqueue(frame);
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
            CloseMicVolume();
            _tick.Stop();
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
            if (_liveTicks % 15 == 0)
                UpdateCaptionTabs();
            if (++_liveTicks % 60 == 0)
                _livePanel.RefreshAvailability();     // 약 2초마다: 설정(엔진·보정·허용)과 모델을 다시 읽는다 — 허용을 풀면 곧 멈추고, 바꾸면 새 설정으로 다시 시작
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
                    : _monitorOn ? "마이크를 열지 못했습니다 — 아래 메시지를 확인하세요"
                    : "모니터링 꺼짐 — 마이크를 닫았습니다";
            else if (!_monitorOn)
                msg = "모니터링 꺼짐 — 녹음은 계속됩니다";
            else if (_muted)
                msg = "장치가 음소거되어 입력이 없습니다 — Windows 소리 설정 또는 마이크 스위치를 확인하세요";
            else if (_silenceWarned)
                msg = "입력이 거의 없습니다 — 장치 음소거, 마이크 스위치, Windows 개인 정보(마이크 접근) 설정을 확인하세요";
            _vizMessage.Text = msg ?? "";
            _vizMessage.Visibility = msg == null ? Visibility.Collapsed : Visibility.Visible;
            if (_capture == null || !_monitorOn)
            {
                ClearPixels();
                RenderBitmap();
                _health.Clear();
                ShowHealthIdle();
            }
        }

        private void UpdateViz()
        {
            float[] frame;
            bool any = false;
            while (_frames.TryDequeue(out frame))
            {
                any = true;
                _lastFrame = frame;
                DrawSpectrogramColumn(frame);
                _health.Add(frame);
            }
            if (_lastFrame != null)
                DrawSpectrum(_lastFrame, any);
            DrawWave();
            RenderBitmap();
            if (++_healthTicks % 15 == 0)
                UpdateHealth();
        }

        /// <summary>비트맵 행 y(0 = 위)마다 담당할 FFT 빈 범위. 세로축은 로그 주파수(FMin ~ fMax).</summary>
        private void BuildRowMap(SpectrumAnalyzer analyzer)
        {
            _fMax = Math.Min(8000, analyzer.SampleRate / 2.0 * 0.95);
            _rowLo = new int[SH];
            _rowHi = new int[SH];
            for (int y = 0; y < SH; y++)
            {
                double fTop = RowFrequency(y - 0.5), fBottom = RowFrequency(y + 0.5);
                int lo = (int)Math.Floor(fBottom / analyzer.BinHz), hi = (int)Math.Ceiling(fTop / analyzer.BinHz);
                lo = Math.Max(1, Math.Min(analyzer.BinCount - 1, lo));
                hi = Math.Max(lo, Math.Min(analyzer.BinCount - 1, hi));
                _rowLo[y] = lo;
                _rowHi[y] = hi;
            }
        }

        private double RowFrequency(double y)
        {
            return FMin * Math.Pow(_fMax / FMin, (SH - 1 - y) / (SH - 1));
        }

        private float RowLevel(float[] frame, int y)
        {
            float max = float.MinValue;
            for (int k = _rowLo[y]; k <= _rowHi[y] && k < frame.Length; k++)
                if (frame[k] > max)
                    max = frame[k];
            return (float)Math.Max(0, Math.Min(1, (max - DbFloor) / DbRange));
        }

        private void DrawSpectrogramColumn(float[] frame)
        {
            if (_rowLo == null)
                return;
            for (int y = 0; y < SH; y++)
            {
                int row = y * BW;
                Array.Copy(_pixels, row + 1, _pixels, row, SGW - 1);
                _pixels[row + SGW - 1] = Palette[(int)(RowLevel(frame, y) * (Palette.Length - 1))];
            }
        }

        private void DrawSpectrum(float[] frame, bool fresh)
        {
            if (_rowLo == null)
                return;
            const int width = BW - SPX;
            for (int y = 0; y < SH; y++)
            {
                float v = RowLevel(frame, y);
                float s = _specSmooth[y];
                s = fresh && v > s ? v : Math.Max(v, s - 0.015f);   // 빨리 오르고 천천히 내려감
                _specSmooth[y] = s;
                int len = (int)(s * width);
                int color = Palette[(int)(Math.Min(1, s * 0.85 + 0.15) * (Palette.Length - 1))];
                int back = RowFrequency(y) >= MicHealth.HfFrom ? HighBandBg : Bg;     // 마이크 상태의 "고음" 대역을 살짝 칠해 둔다
                int row = y * BW + SPX;
                for (int x = 0; x < width; x++)
                    _pixels[row + x] = x < len ? color : back;
            }
        }

        private void DrawWave()
        {
            var copy = new float[WaveRing];
            int pos;
            lock (_waveLock)
            {
                Array.Copy(_wave, copy, WaveRing);
                pos = _wavePos;
            }
            for (int i = WY * BW; i < BH * BW; i++)
                _pixels[i] = Bg;
            int half = (BH - WY) / 2, mid = WY + half;
            int grid = unchecked((int)0xFF2B3037), line = unchecked((int)0xFF4F8CFF);
            for (int x = 0; x < BW; x++)
                _pixels[mid * BW + x] = grid;
            int per = WaveRing / BW;
            for (int x = 0; x < BW; x++)
            {
                float lo = 0, hi = 0;
                for (int k = 0; k < per; k++)
                {
                    float v = copy[(pos + x * per + k) % WaveRing];
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
                int yTop = mid - (int)(hi * (half - 1)), yBottom = mid - (int)(lo * (half - 1));
                for (int y = Math.Max(WY, yTop); y <= Math.Min(BH - 1, yBottom); y++)
                    _pixels[y * BW + x] = line;
            }
        }

        private void ClearPixels()
        {
            for (int i = 0; i < _pixels.Length; i++)
                _pixels[i] = Bg;
        }

        private void RenderBitmap()
        {
            _bitmap.WritePixels(new Int32Rect(0, 0, BW, BH), _pixels, BW * 4, 0);
        }

        private void LayoutAxis()
        {
            _axis.Children.Clear();
            if (_axis.ActualHeight <= 0)
                return;
            double h = _axis.ActualHeight * SH / BH;          // 주파수 축은 위쪽(스펙트로그램·스펙트럼)만
            var fg = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
            foreach (double f in new double[] { 100, 250, 500, 1000, 2000, 4000, 8000 })
            {
                if (f > _fMax)
                    continue;
                double frac = 1 - Math.Log(f / FMin) / Math.Log(_fMax / FMin);
                double y = frac * h;
                var t = new TextBlock { Text = f >= 1000 ? (f / 1000) + "k" : f.ToString(CultureInfo.InvariantCulture), FontFamily = Mono, FontSize = 10, Foreground = fg };
                Canvas.SetLeft(t, 6);
                Canvas.SetTop(t, Math.Max(0, Math.Min(h - 13, y - 7)));
                _axis.Children.Add(t);
                var tick = new Rectangle { Width = 6, Height = 1, Fill = fg };
                Canvas.SetLeft(tick, 33);
                Canvas.SetTop(tick, Math.Max(0, Math.Min(h - 1, y)));
                _axis.Children.Add(tick);
            }
            // 영역 이름: 이미지는 왼쪽 40px 뒤로 늘려 그린다
            double imgW = Math.Max(0, _axis.ActualWidth - 40);
            Caption("스펙트로그램 (시간 →)", 40 + 4, 2);
            Caption("스펙트럼", 40 + imgW * SPX / BW + 4, 2);
            Caption("파형", 40 + 4, _axis.ActualHeight * WY / BH + 1);
        }

        private void Caption(string text, double x, double y)
        {
            var t = new TextBlock { Text = text, FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCD, 0xD6)), Padding = new Thickness(3, 0, 3, 0),
                Background = new SolidColorBrush(Color.FromArgb(0x99, 0x0E, 0x10, 0x13)) };
            Canvas.SetLeft(t, x);
            Canvas.SetTop(t, y);
            _axis.Children.Add(t);
        }

        // ───────────────────────── 파일 목록·재생 ─────────────────────────

        private RecordingInfo SelectedFile
        {
            get { return (_list.SelectedItem as ListBoxItem)?.Tag as RecordingInfo; }
        }

        private void RefreshFiles(string selectPath = null)
        {
            _renameBox = null;      // 목록을 새로 그리면 고치던 이름 상자도 사라진다
            selectPath = selectPath ?? SelectedFile?.Path;
            var rec = _recorder;
            List<RecordingInfo> files;
            try
            {
                files = RecordingFiles.List(_folder, rec?.Path);
            }
            catch (Exception ex)
            {
                files = new List<RecordingInfo>();
                SetStatus("녹음 폴더를 읽지 못했습니다: " + ex.Message);
            }
            _folderText.Text = _folder;
            _list.Items.Clear();
            if (rec != null)
            {
                var item = new ListBoxItem { IsEnabled = false, Content = FileRow("● 녹음 중 — " + System.IO.Path.GetFileNameWithoutExtension(rec.Path), "쓰는 중", null, false) };
                AutomationProperties.SetAutomationId(item, "RecordingItem");
                _list.Items.Add(item);
            }
            ListBoxItem toSelect = null;
            foreach (var f in files)
            {
                string meta = f.Valid ? Format(f.Duration) + " · " + FormatSize(f.SizeBytes) : FormatSize(f.SizeBytes);
                bool warn = !f.Valid || f.NeedsRepair;
                string tag = !f.Valid ? "읽을 수 없음" : f.NeedsRepair ? "복구 필요" : File.Exists(Transcript.SidecarPath(f.Path)) ? "자막" : null;
                var item = new ListBoxItem { Tag = f, Content = FileRow(f.Name, meta, tag, warn), ToolTip = f.Path };
                _list.Items.Add(item);
                if (selectPath != null && string.Equals(f.Path, selectPath, StringComparison.OrdinalIgnoreCase))
                    toSelect = item;
            }
            _countText.Text = "(" + files.Count + ")";
            _list.SelectedItem = toSelect;
            toSelect?.BringIntoView();
            UpdateFileButtons();
        }

        private static FrameworkElement FileRow(string name, string meta, string tag, bool warn)
        {
            var panel = new StackPanel { Margin = new Thickness(2, 3, 2, 3) };
            panel.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.Medium });
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 0) };
            var m = new TextBlock { Text = meta, FontFamily = Mono, FontSize = 11 };
            m.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            line.Children.Add(m);
            if (tag != null)
            {
                var brush = warn ? Brushes.Orange : Brushes.SeaGreen;
                var b = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2), Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(6, 0, 0, 0), BorderBrush = brush };
                b.Child = new TextBlock { Text = tag, FontSize = 10, Foreground = brush };
                line.Children.Add(b);
            }
            panel.Children.Add(line);
            return panel;
        }

        private void OnFileSelected()
        {
            var f = SelectedFile;
            if (_player != null && (f == null || !string.Equals(_player.Path, f.Path, StringComparison.OrdinalIgnoreCase)))
                StopPlayback();
            UpdateFileButtons();
            UpdatePlayer();
            MeasureSelected();
            _transcriptPanel.SetFile(f);
            // 녹음을 고르면 그 자막을 보인다 — 단 실시간 자막이 도는 중이면 읽던 자막을 가리지 않는다(Codex UX 리뷰 5). 탭은 ●로 안다
            if (f != null && _fileTab != null && _livePanel.Current == null)
                _fileTab.IsChecked = true;
        }

        /// <summary>고른 녹음을 그 시각부터 재생한다(자막 줄·화자 들어보기).</summary>
        private void PlayAt(double seconds)
        {
            if (!EnsurePlayer())
                return;
            try
            {
                _player.Position = TimeSpan.FromSeconds(seconds);
                if (!_player.Playing)
                    _player.Play();
            }
            catch (Exception ex)
            {
                SetStatus("재생하지 못했습니다: " + ex.Message);
                StopPlayback();
            }
            UpdatePlayer();
        }

        /// <summary>녹음과 함께 움직여야 하는 파일: 자막 사이드카, 그 백업, 내보낸 SRT. (지금 경로, 새 녹음 경로일 때의 경로)</summary>
        private static IEnumerable<(string From, string To)> Companions(string wavPath, string newWavPath)
        {
            yield return (Transcript.SidecarPath(wavPath), newWavPath == null ? null : Transcript.SidecarPath(newWavPath));
            yield return (Transcript.SidecarPath(wavPath) + ".bak", newWavPath == null ? null : Transcript.SidecarPath(newWavPath) + ".bak");
            yield return (System.IO.Path.ChangeExtension(wavPath, ".srt"), newWavPath == null ? null : System.IO.Path.ChangeExtension(newWavPath, ".srt"));
            yield return (wavPath + LiveCaptionPanel.LiveSuffix, newWavPath == null ? null : newWavPath + LiveCaptionPanel.LiveSuffix);
        }

        private void UpdateFileButtons()
        {
            if (_list == null)
                return;
            var f = SelectedFile;
            bool playable = f != null && f.Valid && !f.NeedsRepair && f.ActualDataBytes > 0;
            _playButton.IsEnabled = playable;
            _seek.IsEnabled = playable;
            int count = SelectedFiles.Count;
            _renameButton.IsEnabled = count == 1 && !IsRecordingFile(f);
            _deleteButton.IsEnabled = count > 0 && !SelectedFiles.Any(IsRecordingFile);
            _normalizeButton.IsEnabled = playable && (_recorder == null || !string.Equals(_recorder.Path, f.Path, StringComparison.OrdinalIgnoreCase));
            _repairButton.IsEnabled = f != null && f.NeedsRepair;
            _repairButton.Visibility = f != null && f.NeedsRepair ? Visibility.Visible : Visibility.Collapsed;
        }

        private bool EnsurePlayer()
        {
            var f = SelectedFile;
            if (f == null || !f.Valid || f.NeedsRepair)
                return false;
            if (_player != null)
                return true;
            try
            {
                _player = new WavPlayer(f.Path);
                _player.Ended += OnPlayEnded;
                return true;
            }
            catch (Exception ex)
            {
                SetStatus("재생하지 못했습니다: " + ex.Message);
                return false;
            }
        }

        private void TogglePlay()
        {
            if (!EnsurePlayer())
                return;
            try
            {
                if (_player.Playing)
                    _player.Pause();
                else
                    _player.Play();
            }
            catch (Exception ex)
            {
                SetStatus("재생하지 못했습니다: " + ex.Message);
                StopPlayback();
            }
            UpdatePlayer();
        }

        private void OnPlayEnded(Exception ex)
        {
            if (ex != null)
                SetStatus("재생이 멈췄습니다: " + ex.Message);
            UpdatePlayer();
        }

        private void StopPlayback()
        {
            var p = _player;
            if (p == null)
                return;
            _player = null;
            p.Ended -= OnPlayEnded;
            p.Dispose();
            UpdatePlayer();
        }

        private void UpdatePlayer()
        {
            var f = SelectedFile;
            TimeSpan length = _player?.Length ?? f?.Duration ?? TimeSpan.Zero;
            TimeSpan pos = _player?.Position ?? TimeSpan.Zero;
            _seekUpdating = true;
            try
            {
                _seek.Maximum = Math.Max(0.001, length.TotalSeconds);
                _seek.Value = Math.Min(_seek.Maximum, pos.TotalSeconds);
            }
            finally
            {
                _seekUpdating = false;
            }
            _playTime.Text = Format(pos) + " / " + Format(length);
            _playButton.Content = _player != null && _player.Playing ? "❚❚" : "▶";
        }

        private void OnSeek()
        {
            if (_seekUpdating || !EnsurePlayer())
                return;
            _player.Position = TimeSpan.FromSeconds(_seek.Value);
            _playTime.Text = Format(_player.Position) + " / " + Format(_player.Length);
        }

        // ───────────────────────── 파일 목록: 키·메뉴·이름 바꾸기·삭제 ─────────────────────────

        /// <summary>고른 녹음들(목록 순서). 녹음 중 줄은 Tag가 없어 빠진다.</summary>
        private List<RecordingInfo> SelectedFiles
        {
            get
            {
                return _list.Items.OfType<ListBoxItem>().Where(i => i.IsSelected && i.Tag is RecordingInfo).Select(i => (RecordingInfo)i.Tag).ToList();
            }
        }

        private bool IsRecordingFile(RecordingInfo f)
        {
            var rec = _recorder;
            return f != null && rec != null && string.Equals(rec.Path, f.Path, StringComparison.OrdinalIgnoreCase);
        }

        private void OnListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.OriginalSource is DependencyObject d && IsInRenameBox(d))
                return;                 // 이름 고치는 중: 글 상자가 처리
            var mods = Keyboard.Modifiers;
            if (e.Key == Key.F2 && mods == ModifierKeys.None) { BeginRename(); e.Handled = true; }
            else if (e.Key == Key.Delete && mods == ModifierKeys.None) { DeleteSelected(); e.Handled = true; }
            else if (e.Key == Key.C && mods == ModifierKeys.Control) { CopyNames(false); e.Handled = true; }
            else if (e.Key == Key.C && mods == (ModifierKeys.Control | ModifierKeys.Shift)) { CopyNames(true); e.Handled = true; }
            else if (e.Key == Key.Enter && mods == ModifierKeys.None && SelectedFile != null) { TogglePlay(); e.Handled = true; }
        }

        private ContextMenu BuildFileMenu()
        {
            var menu = new ContextMenu();
            MenuItem Add(string header, string gesture, string id, Action run)
            {
                var item = Id(new MenuItem { Header = header, InputGestureText = gesture }, id);
                item.Click += (s, e) => run();
                menu.Items.Add(item);
                return item;
            }
            var play = Add("재생 / 일시정지", "Enter", "FileMenuPlay", TogglePlay);
            menu.Items.Add(new Separator());
            var rename = Add("이름 바꾸기", "F2", "FileMenuRename", BeginRename);
            var copyName = Add("이름 복사", "Ctrl+C", "FileMenuCopyName", () => CopyNames(false));
            var copyPath = Add("경로 복사", "Ctrl+Shift+C", "FileMenuCopyPath", () => CopyNames(true));
            var reveal = Add("탐색기에서 보기", null, "FileMenuReveal", RevealSelected);
            menu.Items.Add(new Separator());
            var normalize = Add("볼륨 맞추기", null, "FileMenuNormalize", NormalizeSelected);
            var repair = Add("복구", null, "FileMenuRepair", RepairSelected);
            menu.Items.Add(new Separator());
            var delete = Add("휴지통으로 옮기기", "Del", "FileMenuDelete", DeleteSelected);
            menu.Opened += (s, e) =>
            {
                var files = SelectedFiles;
                var f = files.Count == 1 ? files[0] : null;
                play.IsEnabled = _playButton.IsEnabled && f != null;
                rename.IsEnabled = _renameButton.IsEnabled;
                copyName.IsEnabled = copyPath.IsEnabled = reveal.IsEnabled = files.Count > 0;
                normalize.IsEnabled = f != null && _normalizeButton.IsEnabled;
                repair.Visibility = f != null && f.NeedsRepair ? Visibility.Visible : Visibility.Collapsed;
                delete.IsEnabled = _deleteButton.IsEnabled;
                delete.Header = files.Count > 1 ? "휴지통으로 옮기기 (" + files.Count + "개)" : "휴지통으로 옮기기";
            };
            return menu;
        }

        private void CopyNames(bool fullPath)
        {
            var files = SelectedFiles;
            if (files.Count == 0)
                return;
            string text = string.Join(Environment.NewLine, files.Select(f => fullPath ? f.Path : System.IO.Path.GetFileName(f.Path)));
            try
            {
                Clipboard.SetText(text);
                SetStatus((fullPath ? "경로를" : "이름을") + " 복사했습니다" + (files.Count > 1 ? " (" + files.Count + "개)" : ": " + text));
            }
            catch (Exception ex)
            {
                SetStatus("클립보드에 복사하지 못했습니다(다른 프로그램이 쓰는 중일 수 있음): " + ex.Message);
            }
        }

        private void RevealSelected()
        {
            var f = SelectedFiles.FirstOrDefault();
            if (f == null)
                return;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + f.Path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetStatus("탐색기를 열지 못했습니다: " + ex.Message);
            }
        }

        // ── 이름 바꾸기: 목록 줄의 이름 자리에서 바로(F2). Enter·다른 곳 누르기 = 적용, Esc = 취소 ──

        private TextBox _renameBox;

        private static bool IsInRenameBox(DependencyObject d)
        {
            return ElementTreeFind<TextBox>(d) != null;
        }

        private static T ElementTreeFind<T>(DependencyObject d) where T : DependencyObject
        {
            while (d != null && !(d is T))
                d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as T;
        }

        private void BeginRename()
        {
            var files = SelectedFiles;
            if (files.Count != 1 || IsRecordingFile(files[0]) || _renameBox != null)
                return;
            var f = files[0];
            var item = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag == f);
            if (!(item?.Content is StackPanel row) || !(row.Children[0] is TextBlock nameText))
                return;
            var box = Id(new TextBox { Text = f.Name, Margin = new Thickness(-2, -1, 0, -1), Padding = new Thickness(1, 0, 1, 0) }, "RenameBox");
            box.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            box.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            box.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
            nameText.Visibility = Visibility.Collapsed;
            row.Children.Insert(1, box);
            _renameBox = box;
            bool done = false;
            Action<bool> finish = apply =>
            {
                if (done)
                    return;
                if (apply)
                {
                    string problem = RenameFile(f, box.Text);
                    if (problem != null)
                    {
                        SetStatus(problem);
                        box.BorderBrush = Brushes.IndianRed;
                        box.ToolTip = problem;
                        if (box.IsKeyboardFocusWithin)
                            return;             // Enter: 계속 고치게
                    }
                }
                done = true;
                _renameBox = null;
                row.Children.Remove(box);
                nameText.Visibility = Visibility.Visible;
                if (apply && box.ToolTip == null)
                    return;                     // 바뀜: RenameFile이 목록을 새로 그렸다
                _list.Focus();
                item.Focus();
            };
            box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { box.ToolTip = null; finish(true); e.Handled = true; }
                else if (e.Key == Key.Escape) { finish(false); e.Handled = true; }
            };
            box.LostKeyboardFocus += (s, e) => { box.ToolTip = null; finish(true); };
            box.Focus();
            box.SelectAll();
            SetStatus("이름 바꾸기: Enter 저장 · Esc 취소 · 다른 곳을 누르면 저장");
        }

        /// <summary>녹음과 동반 파일(.voice.json·.srt·.live.txt)의 이름을 함께 바꾼다. 문제가 있으면 그 설명, 성공·그대로면 null.</summary>
        private string RenameFile(RecordingInfo f, string newName)
        {
            string problem = RecordingFiles.ValidateNewName(_folder, f.Path, newName);
            if (problem != null)
                return problem;
            string target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f.Path), newName.Trim() + RecordingFiles.Extension);
            if (string.Equals(target, f.Path, StringComparison.Ordinal))
                return null;
            StopPlayback();
            try
            {
                foreach (var c in Companions(f.Path, target))
                    if (File.Exists(c.From) && File.Exists(c.To))
                        return "같은 이름의 자막 파일이 이미 있습니다: " + System.IO.Path.GetFileName(c.To);
                File.Move(f.Path, target);
                foreach (var c in Companions(f.Path, target))
                    if (File.Exists(c.From))
                        File.Move(c.From, c.To);
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() => RefreshFiles(File.Exists(target) ? target : f.Path)));
                return "이름을 바꾸지 못했습니다: " + ex.Message;
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshFiles(target);
                (_list.SelectedItem as ListBoxItem)?.Focus();
            }));
            SetStatus("이름을 바꿨습니다: " + System.IO.Path.GetFileName(target));
            return null;
        }

        // ── 삭제: 확인 창(휴지통으로) ──

        private void DeleteSelected()
        {
            var files = SelectedFiles.Where(f => !IsRecordingFile(f)).ToList();
            if (files.Count == 0)
                return;
            var withCompanions = files.Select(f => new { File = f, Extra = Companions(f.Path, null).Select(c => c.From).Where(File.Exists).ToList() }).ToList();
            int extra = withCompanions.Sum(x => x.Extra.Count);
            string title = files.Count == 1 ? "'" + System.IO.Path.GetFileName(files[0].Path) + "'을(를) 휴지통으로 옮길까요?" : "녹음 " + files.Count + "개를 휴지통으로 옮길까요?";
            string detail = (extra > 0 ? "자막 등 딸린 파일 " + extra + "개도 함께 옮깁니다. " : "") + "휴지통에서 되살릴 수 있습니다.";
            // 여러 개는 실수로 Enter를 눌러도 옮기지 않게 첫 포커스를 [취소]에(Codex UX 리뷰 8)
            if (!ConfirmDialog.Show(Window.GetWindow(this), "휴지통으로 옮기기", title, detail, "휴지통으로", focusCancel: files.Count > 1))
            {
                (_list.SelectedItem as ListBoxItem)?.Focus();
                return;
            }
            int index = _list.SelectedIndex;
            StopPlayback();
            try
            {
                RecycleBin.Send(withCompanions.SelectMany(x => new[] { x.File.Path }.Concat(x.Extra)).ToArray());
            }
            catch (Exception ex)
            {
                SetStatus("휴지통으로 옮기지 못했습니다: " + ex.Message);
                RefreshFiles();
                return;
            }
            RefreshFiles();
            // 지운 자리의 다음 파일을 골라 Del을 이어 누를 수 있게
            var items = _list.Items.OfType<ListBoxItem>().Where(i => i.Tag is RecordingInfo).ToList();
            if (items.Count > 0)
            {
                var next = items[Math.Max(0, Math.Min(items.Count - 1, index))];
                _list.SelectedItem = next;
                next.Focus();
            }
            SetStatus("휴지통으로 옮겼습니다: " + (files.Count == 1 ? System.IO.Path.GetFileName(files[0].Path) : files.Count + "개"));
        }

        private void RepairSelected()
        {
            var f = SelectedFile;
            if (f == null)
                return;
            try
            {
                RecordingFiles.Repair(f.Path);
                RefreshFiles(f.Path);
                SetStatus("복구했습니다: " + System.IO.Path.GetFileName(f.Path));
            }
            catch (Exception ex)
            {
                SetStatus("복구하지 못했습니다: " + ex.Message);
            }
        }

        private void ChooseFolder()
        {
            if (_recorder != null)
                return;
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "녹음 폴더 선택" };
            if (Directory.Exists(_folder))
                dialog.InitialDirectory = _folder;
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                return;
            StopPlayback();
            _folder = dialog.FolderName;
            Save(KeyFolder, _folder);
            RefreshFiles();
        }

        private void OpenInExplorer()
        {
            try
            {
                var f = SelectedFile;
                string args;
                if (f != null && File.Exists(f.Path))
                    args = "/select,\"" + f.Path + "\"";
                else
                {
                    Directory.CreateDirectory(_folder);
                    args = "\"" + _folder + "\"";
                }
                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetStatus("탐색기를 열지 못했습니다: " + ex.Message);
            }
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
        private static int[] BuildPalette()
        {
            var stops = new[] { new[] { 14, 16, 19 }, new[] { 29, 52, 110 }, new[] { 34, 140, 170 }, new[] { 120, 200, 120 }, new[] { 250, 220, 80 }, new[] { 255, 250, 220 } };
            var p = new int[256];
            for (int i = 0; i < 256; i++)
            {
                double x = i / 255.0 * (stops.Length - 1);
                int a = (int)Math.Floor(x), b = Math.Min(a + 1, stops.Length - 1);
                double t = x - a;
                int r = (int)(stops[a][0] + (stops[b][0] - stops[a][0]) * t);
                int g = (int)(stops[a][1] + (stops[b][1] - stops[a][1]) * t);
                int bl = (int)(stops[a][2] + (stops[b][2] - stops[a][2]) * t);
                p[i] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | bl;
            }
            return p;
        }
    }
}
