using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Folderss.Plugins;
using FolderssVoice.Core;

namespace FolderssVoice
{
    /// <summary>
    /// 실시간 자막(비동기, 말 단위, 화자 구분 없음). 외부 인식 서버로만 받아쓴다.
    /// - 켤 수 있는 조건: 설정 > 녹음기에서 서버 주소를 넣고 전송을 허용했을 때. 아니면 스위치가 꺼진 채 비활성.
    /// - 보내는 때: 스위치가 켜져 있고 모니터링이 실제로 마이크를 듣는 동안(화면이 보이고 모니터링 체크)뿐. 모니터링 체크만으로는 보내지 않는다.
    /// - 녹음 중에 시작한 말은 녹음 기준 시각으로 <c>녹음.wav.live.txt</c>에 남긴다(.voice.json은 건드리지 않음).
    /// 캡처 스레드는 <see cref="Current"/>.Push만 부른다. 인식·HTTP는 <see cref="LiveCaptioner"/>의 백그라운드 작업에서.
    /// </summary>
    internal sealed class LiveCaptionPanel : Border
    {
        public const string KeyLiveCaption = "liveCaption";
        /// <summary>실시간 자막 문맥: 앞에서 받아쓴 글 몇 개를 다음 요청의 prompt로 넘길지("0"~"5", 없으면 0). 설정 > 녹음기 탭에서 고른다.</summary>
        public const string KeyContextCaptions = "liveCaption.contextCaptions";
        public const string LiveSuffix = LiveCaptionText.Suffix;
        private const int MaxLines = 300;
        private static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Consolas, Courier New");
        private static HttpClient _http;

        private readonly IPluginManager _m;
        private readonly Action<string> _status;
        private readonly Dictionary<string, List<LiveCaption>> _byRecording = new Dictionary<string, List<LiveCaption>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<LiveCaption> _lines = new List<LiveCaption>();

        private CheckBox _toggle;
        private TextBlock _state;
        private ListBox _list;
        private Button _clear, _copy;
        private LiveCaptioner _live;
        private int _rate;
        private string _problem;
        private bool _syncing;

        public LiveCaptionPanel(IPluginManager manager, Action<string> status)
        {
            _m = manager;
            _status = status;
            Build();
            RefreshAvailability();
        }

        /// <summary>지금 소리를 받는 실시간 자막(없으면 null). 캡처 스레드에서 읽는다.</summary>
        public LiveCaptioner Current { get { return Volatile.Read(ref _live); } }

        private void Build()
        {
            BorderThickness = new Thickness(1);
            Padding = new Thickness(6, 4, 6, 6);
            Margin = new Thickness(0, 8, 0, 0);
            SetResourceReference(BorderBrushProperty, "BorderBrush");
            SetResourceReference(BackgroundProperty, "PanelBackground");

            var root = new DockPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            _toggle = new CheckBox { Content = "실시간 자막", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
            AutomationProperties.SetAutomationId(_toggle, "LiveCaptionToggle");
            _toggle.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            ToolTipService.SetShowOnDisabled(_toggle, true);
            _toggle.Click += (s, e) => OnToggleClicked();
            DockPanel.SetDock(_toggle, Dock.Left);
            head.Children.Add(_toggle);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            _clear = SmallButton("지우기", "LiveCaptionClear", "화면의 실시간 자막을 지웁니다(저장한 .live.txt는 그대로)");
            _clear.Click += (s, e) => { _lines.Clear(); _list.Items.Clear(); UpdateButtons(); };
            _copy = SmallButton("복사", "LiveCaptionCopy", "실시간 자막 전체를 클립보드로 복사");
            _copy.Click += (s, e) => Copy();
            buttons.Children.Add(_clear);
            buttons.Children.Add(_copy);
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);

            _state = new TextBlock { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
            AutomationProperties.SetAutomationId(_state, "LiveCaptionState");
            _state.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            head.Children.Add(_state);
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);

            _list = new ListBox { Height = 110, BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(_list, "LiveCaptionList");
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            _list.SetResourceReference(BackgroundProperty, "PanelBackground");
            _list.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            root.Children.Add(_list);
            Child = root;
            UpdateButtons();
        }

        private static Button SmallButton(string text, string id, string tip)
        {
            var b = new Button { Content = text, Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(4, 0, 0, 0), ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(b, id);
            return b;
        }

        // ───────────────────────── 켜기·끄기 ─────────────────────────

        /// <summary>
        /// 서버 설정을 다시 읽어 스위치를 켤 수 있는지 정한다. 허용이 풀렸으면 끄고 저장값도 끈다
        /// (나중에 다시 허용해도 저절로 보내기 시작하지 않게).
        /// </summary>
        public void RefreshAvailability()
        {
            var api = ApiSettings.Load(_m);
            string reason = api.Usable ? null
                : string.IsNullOrWhiteSpace(api.Url) ? "설정 > 녹음기에서 외부 인식 서버 주소를 넣고 전송을 허용해야 켤 수 있습니다."
                : api.Endpoint == null ? "설정 > 녹음기의 서버 주소가 올바르지 않습니다."
                : "설정 > 녹음기에서 이 서버로의 전송 허용이 꺼져 있습니다.";
            _syncing = true;
            try
            {
                _toggle.IsEnabled = reason == null;
                _toggle.ToolTip = reason ?? "말 구간마다 마이크 소리를 " + api.DisplayName + "(" + ApiEndpoint.HostOf(api.Endpoint) + ")로 보내 받아쓴 글을 아래에 붙입니다. 화자는 구분하지 않습니다.";
                if (reason != null && (_toggle.IsChecked == true || Setting() == "true"))
                {
                    _toggle.IsChecked = false;
                    Save("false");
                }
                else if (reason == null && _toggle.IsChecked != true && Setting() == "true")
                    _toggle.IsChecked = true;
            }
            finally
            {
                _syncing = false;
            }
            if (reason != null)
                Stop();
            UpdateState();
        }

        private void OnToggleClicked()
        {
            if (_syncing)
                return;
            bool on = _toggle.IsChecked == true;
            Save(on ? "true" : "false");
            if (on)
            {
                var api = ApiSettings.Load(_m);
                _status("실시간 자막: 녹음하지 않을 때도 마이크 소리를 " + ApiEndpoint.HostOf(api.Endpoint ?? "") + "로 보냅니다(말 구간마다, 모니터링 중일 때).");
            }
            else
                _status("실시간 자막을 껐습니다. 더는 소리를 보내지 않습니다.");
            Changed?.Invoke();
        }

        /// <summary>스위치가 바뀜 — 화면이 <see cref="Update"/>를 다시 부른다.</summary>
        public event Action Changed;

        /// <summary>
        /// 마이크가 실제로 듣고 있으면(<paramref name="sampleRate"/> &gt; 0) 스위치에 따라 시작, 아니면 멈춘다.
        /// 장치가 바뀌어 샘플레이트가 달라지면 새로 시작한다.
        /// </summary>
        public void Update(int sampleRate)
        {
            bool want = sampleRate > 0 && _toggle.IsEnabled && _toggle.IsChecked == true;
            if (_live != null && (!want || sampleRate != _rate || _live.Stopped))
                Stop();
            if (want && _live == null)
                Start(sampleRate);
            UpdateState();
        }

        private void Start(int sampleRate)
        {
            var api = ApiSettings.Load(_m);
            if (!api.Usable)
                return;
            var live = new LiveCaptioner(sampleRate, new OpenAiTranscriber(Http(), api.Endpoint, api.Model, "ko", api.ApiKey), contextCaptions: ContextCaptions(_m));
            live.Caption += c => Dispatcher.BeginInvoke(new Action(() => OnCaption(live, c)));
            live.Problem += (message, fatal) => Dispatcher.BeginInvoke(new Action(() => OnProblem(live, message, fatal)));
            _rate = sampleRate;
            _problem = null;
            Volatile.Write(ref _live, live);
        }

        /// <summary>대기 중인 조각과 진행 중인 요청을 취소한다(화면 닫힘·모니터링 꺼짐·스위치 끔).</summary>
        public void Stop()
        {
            var live = Interlocked.Exchange(ref _live, null);
            live?.Dispose();
            UpdateState();
        }

        private void OnProblem(LiveCaptioner from, string message, bool fatal)
        {
            if (from != _live)
                return;     // 이미 멈춘 것의 늦은 알림
            _problem = message;
            if (fatal)
            {
                Stop();
                _syncing = true;
                _toggle.IsChecked = false;
                _syncing = false;
                Save("false");
                _status(message);
            }
            UpdateState();
        }

        private void UpdateState()
        {
            if (_state == null)
                return;
            var live = _live;
            string text;
            if (!_toggle.IsEnabled)
                text = "외부 인식 서버를 설정하면 켤 수 있습니다";
            else if (_toggle.IsChecked != true)
                text = "꺼짐 — 소리를 보내지 않습니다";
            else if (live == null)
                text = "모니터링이 꺼져 있거나 화면이 가려져 멈춤";
            else
            {
                text = "→ " + live.Target + "로 보내는 중";
                if (live.Pending > 0)
                    text += " · 인식 대기 " + live.Pending;
                if (_problem != null)
                    text += " · " + _problem;
            }
            _state.Text = text;
            _state.ToolTip = text;
        }

        /// <summary>화면 타이머에서 주기적으로: 대기 수 표시.</summary>
        public void Tick()
        {
            if (_live != null)
                UpdateState();
        }

        // ───────────────────────── 줄 ─────────────────────────

        private void OnCaption(LiveCaptioner from, LiveCaption caption)
        {
            _problem = null;
            if (caption.RecordingPath != null)
                SaveForRecording(caption);
            _lines.Add(caption);
            _list.Items.Add(Row(caption));
            while (_lines.Count > MaxLines)
            {
                _lines.RemoveAt(0);
                _list.Items.RemoveAt(0);
            }
            _list.ScrollIntoView(_list.Items[_list.Items.Count - 1]);
            UpdateButtons();
            UpdateState();
        }

        private static FrameworkElement Row(LiveCaption c)
        {
            var t = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
            var time = new Run(TimeLabel(c) + "  ") { FontFamily = Mono, FontSize = 11 };
            time.SetResourceReference(TextElement.ForegroundProperty, "SecondaryText");
            var text = new Run(c.Text);
            text.SetResourceReference(TextElement.ForegroundProperty, "PrimaryText");
            t.Inlines.Add(time);
            t.Inlines.Add(text);
            if (c.RecordingPath != null)
                t.ToolTip = "녹음 " + Path.GetFileName(c.RecordingPath) + " 기준 시각";
            return t;
        }

        private static string TimeLabel(LiveCaption c) { return LiveCaptionText.TimeLabel(c); }

        /// <summary>녹음 옆 .live.txt에 그 녹음의 줄을 녹음 시각 순으로 다시 쓴다(늦게 도착한 줄도 반영 — 녹음이 끝난 뒤에도).</summary>
        private void SaveForRecording(LiveCaption caption)
        {
            if (!_byRecording.TryGetValue(caption.RecordingPath, out var list))
                _byRecording[caption.RecordingPath] = list = new List<LiveCaption>();
            list.Add(caption);
            string path = caption.RecordingPath + LiveSuffix;
            try
            {
                if (!Directory.Exists(Path.GetDirectoryName(path)))
                    return;
                string temp = path + ".tmp";
                File.WriteAllText(temp, LiveCaptionText.Format(list), new UTF8Encoding(true));
                File.Move(temp, path, true);
            }
            catch (Exception ex)
            {
                _status("실시간 자막을 저장하지 못했습니다(" + Path.GetFileName(path) + "): " + ex.Message);
            }
        }

        private void Copy()
        {
            if (_lines.Count == 0)
                return;
            string text = string.Join("\r\n", _lines.Select(c => TimeLabel(c) + "  " + c.Text));
            try
            {
                Clipboard.SetText(text);
                _status("실시간 자막 " + _lines.Count + "줄을 복사했습니다.");
            }
            catch (Exception ex)
            {
                _status("클립보드에 복사하지 못했습니다(다른 프로그램이 사용 중일 수 있음): " + ex.Message);
            }
        }

        private void UpdateButtons()
        {
            _clear.IsEnabled = _lines.Count > 0;
            _copy.IsEnabled = _lines.Count > 0;
        }

        // ───────────────────────── 공통 ─────────────────────────

        /// <summary>저장된 문맥 개수(0~5). 없거나 잘못된 값이면 0.</summary>
        internal static int ContextCaptions(IPluginManager m)
        {
            try
            {
                int n;
                return int.TryParse(m.GetSetting(KeyContextCaptions), NumberStyles.Integer, CultureInfo.InvariantCulture, out n)
                    ? Math.Max(0, Math.Min(LiveCaptioner.MaxContextCaptions, n)) : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private string Setting()
        {
            try { return _m.GetSetting(KeyLiveCaption); }
            catch (Exception) { return null; }
        }

        private void Save(string value)
        {
            try { _m.SetSetting(KeyLiveCaption, value); }
            catch (Exception ex) { _status("설정을 저장하지 못했습니다: " + ex.Message); }
        }

        private static HttpClient Http()
        {
            if (_http == null)
                _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };     // 말 조각 하나(최대 12초)에 충분
            return _http;
        }
    }
}
