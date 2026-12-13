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
    /// 녹음기 화면: 장치·레벨·게인 / 시각화(스펙트로그램·스펙트럼·파형) / 녹음 제어 / 오른쪽 녹음 파일 목록·재생.
    /// 마이크는 "녹음 중이거나, 모니터링이 켜져 있고 화면이 보일 때"만 연다(<see cref="UpdateCapture"/>).
    /// 퍼스펙티브에서 다른 화면으로 전환하면 Unloaded 없이 숨겨지기만 하므로 IsVisibleChanged로 판단한다.
    /// </summary>
    internal sealed class RecorderView : Grid
    {
        private enum VizMode { Spectrogram, Spectrum, Wave }

        private const string KeyFolder = "folder", KeyGain = "gainDb", KeyMonitor = "monitor", KeyViz = "viz", KeyDevice = "device";
        private const int BW = 480, BH = 240;                 // 시각화 비트맵 크기(늘려서 그림)
        private const double FMin = 50;
        private const double DbFloor = -100, DbRange = 80;     // 색 범위: -100 ~ -20 dBFS
        private const int WaveRing = 24000;
        private static readonly int Bg = unchecked((int)0xFF0E1013);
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
        private VizMode _mode;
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
        private readonly float[] _specSmooth = new float[BH];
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
        private Slider _gainSlider;
        private TextBlock _gainText;
        private readonly Dictionary<VizMode, RadioButton> _modeButtons = new Dictionary<VizMode, RadioButton>();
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
        private StackPanel _inlinePanel;
        private TranscriptPanel _transcriptPanel;
        private LiveCaptionPanel _livePanel;
        private int _liveTicks;

        public RecorderView(IPluginManager manager)
        {
            _m = manager;
            _folder = Setting(KeyFolder) ?? RecordingFiles.DefaultFolder();
            _monitorOn = Setting(KeyMonitor) != "false";
            Enum.TryParse(Setting(KeyViz), out _mode);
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
            // 0 장치 / 1 게인 / 2 시각화 / 3 녹음 제어 / 4 단축키 안내 / 5 상태 / 6 실시간 자막 / 7 자막
            for (int i = 0; i < 8; i++)
                left.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : i == 7 ? new GridLength(1.5, GridUnitType.Star) : GridLength.Auto });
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

            // 2. 게인·시각화 방식
            var gainRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var gainLabel = Label("녹음 게인");
            DockPanel.SetDock(gainLabel, Dock.Left);
            gainRow.Children.Add(gainLabel);
            _gainSlider = Id(new Slider { Minimum = 0, Maximum = 24, SmallChange = 1, LargeChange = 3, IsSnapToTickEnabled = true, TickFrequency = 1, Value = gainDb, Width = 150, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "녹음 파일과 레벨에만 적용됩니다. Windows 마이크 볼륨(다른 앱에도 적용되는 설정)은 바꾸지 않습니다." }, "GainSlider");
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
            var modes = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            AddMode(modes, VizMode.Spectrogram, "스펙트로그램", "VizSpectrogram");
            AddMode(modes, VizMode.Spectrum, "스펙트럼", "VizSpectrum");
            AddMode(modes, VizMode.Wave, "파형", "VizWave");
            gainRow.Children.Add(modes);
            Grid.SetRow(gainRow, 1);
            left.Children.Add(gainRow);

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
            Grid.SetRow(viz, 2);
            left.Children.Add(viz);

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

            var keys = Label("Space 녹음·일시정지 · Ctrl+. 중지 · 일시정지 구간은 파일에 들어가지 않습니다");
            keys.FontSize = 11;
            keys.Margin = new Thickness(0, 6, 0, 0);
            keys.SetResourceReference(TextBlock.ForegroundProperty, "DisabledTextBrush");
            Grid.SetRow(keys, 4);
            left.Children.Add(keys);

            _statusText = Id(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MinHeight = 18 }, "StatusText");
            _statusText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            Grid.SetRow(_statusText, 5);
            left.Children.Add(_statusText);

            _livePanel = new LiveCaptionPanel(_m, SetStatus);
            _livePanel.Changed += UpdateLiveCaption;
            Grid.SetRow(_livePanel, 6);
            left.Children.Add(_livePanel);

            _transcriptPanel = new TranscriptPanel(_m, PlayAt, SetStatus, path => RefreshFiles(path)) { Margin = new Thickness(0, 8, 0, 0), MinHeight = 120 };
            Grid.SetRow(_transcriptPanel, 7);
            left.Children.Add(_transcriptPanel);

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
            _list.MouseDoubleClick += (s, e) => { if (SelectedFile != null) TogglePlay(); };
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
            _renameButton = Id(SmallButton("이름 변경", null), "RenameButton");
            _renameButton.Click += (s, e) => ShowRename();
            _repairButton = Id(SmallButton("복구", "쓰는 도중 종료된 파일의 헤더 길이를 고칩니다"), "RepairButton");
            _repairButton.Click += (s, e) => RepairSelected();
            _deleteButton = Id(SmallButton("삭제", "휴지통으로 옮깁니다"), "DeleteButton");
            _deleteButton.Click += (s, e) => ShowDeleteConfirm();
            buttons.Children.Add(_renameButton);
            buttons.Children.Add(_repairButton);
            buttons.Children.Add(_deleteButton);
            panel.Children.Add(buttons);

            _inlinePanel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            panel.Children.Add(_inlinePanel);
            return panel;
        }

        private void AddMode(Panel host, VizMode mode, string text, string id)
        {
            var rb = Id(new RadioButton { Content = text, GroupName = "viz-" + GetHashCode(), IsChecked = _mode == mode, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }, id);
            rb.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            rb.Checked += (s, e) =>
            {
                _mode = mode;
                Save(KeyViz, mode.ToString());
                ClearPixels();
                Array.Clear(_specSmooth, 0, _specSmooth.Length);
                LayoutAxis();
                RenderBitmap();
            };
            _modeButtons[mode] = rb;
            host.Children.Add(rb);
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
            _tick.Stop();
            if (_saveGain.IsEnabled)
            {
                _saveGain.Stop();
                Save(KeyGain, _gainSlider.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            // 글 입력 중이거나 자막 패널·콤보 상자에 포커스가 있으면 Space를 가로채지 않는다
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (focused is TextBox || focused is ComboBox || focused is ComboBoxItem || (focused is Visual && _transcriptPanel.IsAncestorOf(focused)))
                return;
            if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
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
                if (_mode == VizMode.Spectrogram)
                    DrawSpectrogramColumn(frame);
            }
            if (_mode == VizMode.Spectrum && _lastFrame != null)
                DrawSpectrum(_lastFrame, any);
            else if (_mode == VizMode.Wave)
                DrawWave();
            else if (!any)
                return;
            RenderBitmap();
        }

        /// <summary>비트맵 행 y(0 = 위)마다 담당할 FFT 빈 범위. 세로축은 로그 주파수(FMin ~ fMax).</summary>
        private void BuildRowMap(SpectrumAnalyzer analyzer)
        {
            _fMax = Math.Min(8000, analyzer.SampleRate / 2.0 * 0.95);
            _rowLo = new int[BH];
            _rowHi = new int[BH];
            for (int y = 0; y < BH; y++)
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
            return FMin * Math.Pow(_fMax / FMin, (BH - 1 - y) / (BH - 1));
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
            for (int y = 0; y < BH; y++)
            {
                int row = y * BW;
                Array.Copy(_pixels, row + 1, _pixels, row, BW - 1);
                _pixels[row + BW - 1] = Palette[(int)(RowLevel(frame, y) * (Palette.Length - 1))];
            }
        }

        private void DrawSpectrum(float[] frame, bool fresh)
        {
            if (_rowLo == null)
                return;
            for (int y = 0; y < BH; y++)
            {
                float v = RowLevel(frame, y);
                float s = _specSmooth[y];
                s = fresh && v > s ? v : Math.Max(v, s - 0.015f);   // 빨리 오르고 천천히 내려감
                _specSmooth[y] = s;
                int len = (int)(s * BW);
                int color = Palette[(int)(Math.Min(1, s * 0.85 + 0.15) * (Palette.Length - 1))];
                int row = y * BW;
                for (int x = 0; x < BW; x++)
                    _pixels[row + x] = x < len ? color : Bg;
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
            ClearPixels();
            int mid = BH / 2;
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
                int yTop = mid - (int)(hi * (mid - 2)), yBottom = mid - (int)(lo * (mid - 2));
                for (int y = Math.Max(0, yTop); y <= Math.Min(BH - 1, yBottom); y++)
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
            if (_mode == VizMode.Wave || _axis.ActualHeight <= 0)
                return;
            var fg = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
            foreach (double f in new double[] { 100, 250, 500, 1000, 2000, 4000, 8000 })
            {
                if (f > _fMax)
                    continue;
                double frac = 1 - Math.Log(f / FMin) / Math.Log(_fMax / FMin);
                double y = frac * _axis.ActualHeight;
                var t = new TextBlock { Text = f >= 1000 ? (f / 1000) + "k" : f.ToString(CultureInfo.InvariantCulture), FontFamily = Mono, FontSize = 10, Foreground = fg };
                Canvas.SetLeft(t, 6);
                Canvas.SetTop(t, Math.Max(0, Math.Min(_axis.ActualHeight - 13, y - 7)));
                _axis.Children.Add(t);
                var tick = new Rectangle { Width = 6, Height = 1, Fill = fg };
                Canvas.SetLeft(tick, 33);
                Canvas.SetTop(tick, Math.Max(0, Math.Min(_axis.ActualHeight - 1, y)));
                _axis.Children.Add(tick);
            }
            var unit = new TextBlock { Text = "Hz", FontFamily = Mono, FontSize = 10, Foreground = fg };
            Canvas.SetLeft(unit, 6);
            Canvas.SetTop(unit, _axis.ActualHeight - 14);
            if (_fMax < 1000)
                _axis.Children.Add(unit);
        }

        // ───────────────────────── 파일 목록·재생 ─────────────────────────

        private RecordingInfo SelectedFile
        {
            get { return (_list.SelectedItem as ListBoxItem)?.Tag as RecordingInfo; }
        }

        private void RefreshFiles(string selectPath = null)
        {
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
            _inlinePanel.Children.Clear();
            UpdateFileButtons();
            UpdatePlayer();
            _transcriptPanel.SetFile(f);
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
            _renameButton.IsEnabled = f != null;
            _deleteButton.IsEnabled = f != null;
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

        private void ShowRename()
        {
            var f = SelectedFile;
            if (f == null)
                return;
            _inlinePanel.Children.Clear();
            var box = Id(new TextBox { Text = f.Name, Margin = new Thickness(0, 0, 0, 4) }, "RenameBox");
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed, FontSize = 11 };
            var ok = Id(SmallButton("바꾸기", null), "RenameOkButton");
            var cancel = SmallButton("취소", null);
            Action apply = () =>
            {
                string problem = RecordingFiles.ValidateNewName(_folder, f.Path, box.Text);
                if (problem != null)
                {
                    error.Text = problem;
                    return;
                }
                string target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f.Path), box.Text.Trim() + RecordingFiles.Extension);
                if (string.Equals(target, f.Path, StringComparison.Ordinal))
                {
                    _inlinePanel.Children.Clear();
                    return;
                }
                StopPlayback();
                try
                {
                    foreach (var c in Companions(f.Path, target))
                        if (File.Exists(c.From) && File.Exists(c.To))
                            throw new IOException("같은 이름의 자막 파일이 이미 있습니다: " + System.IO.Path.GetFileName(c.To));
                    File.Move(f.Path, target);
                    foreach (var c in Companions(f.Path, target))
                        if (File.Exists(c.From))
                            File.Move(c.From, c.To);
                }
                catch (Exception ex)
                {
                    error.Text = "이름을 바꾸지 못했습니다: " + ex.Message;
                    RefreshFiles(File.Exists(target) ? target : f.Path);
                    return;
                }
                _inlinePanel.Children.Clear();
                RefreshFiles(target);
                SetStatus("이름을 바꿨습니다: " + System.IO.Path.GetFileName(target));
            };
            ok.Click += (s, e) => apply();
            cancel.Click += (s, e) => _inlinePanel.Children.Clear();
            box.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { apply(); e.Handled = true; }
                else if (e.Key == Key.Escape) { _inlinePanel.Children.Clear(); e.Handled = true; }
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(ok);
            row.Children.Add(cancel);
            _inlinePanel.Children.Add(Label("새 이름"));
            _inlinePanel.Children.Add(box);
            _inlinePanel.Children.Add(error);
            _inlinePanel.Children.Add(row);
            box.Focus();
            box.SelectAll();
        }

        private void ShowDeleteConfirm()
        {
            var f = SelectedFile;
            if (f == null)
                return;
            _inlinePanel.Children.Clear();
            var text = new TextBlock { Text = System.IO.Path.GetFileName(f.Path) + (File.Exists(Transcript.SidecarPath(f.Path)) ? "과(와) 그 자막" : "") + "을(를) 휴지통으로 옮깁니다.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            var ok = Id(SmallButton("휴지통으로", null), "DeleteOkButton");
            ok.Foreground = Brushes.IndianRed;
            var cancel = SmallButton("취소", null);
            ok.Click += (s, e) =>
            {
                StopPlayback();
                try
                {
                    RecycleBin.Send(new[] { f.Path }.Concat(Companions(f.Path, null).Select(c => c.From).Where(File.Exists)).ToArray());
                }
                catch (Exception ex)
                {
                    SetStatus(ex.Message);
                    return;
                }
                _inlinePanel.Children.Clear();
                RefreshFiles();
                SetStatus("휴지통으로 옮겼습니다: " + System.IO.Path.GetFileName(f.Path));
            };
            cancel.Click += (s, e) => _inlinePanel.Children.Clear();
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(ok);
            row.Children.Add(cancel);
            _inlinePanel.Children.Add(text);
            _inlinePanel.Children.Add(row);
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
