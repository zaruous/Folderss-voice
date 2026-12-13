using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 실시간 자막(화자 구분 없음). 화면에는 스위치만 있고, 엔진·보정·모델 받기·연결 테스트는 설정 > 녹음기(<see cref="LiveCaptionSettings"/>)에 있다:
    /// - 이 PC(sherpa-onnx 한국어 스트리밍, 기본): 소리를 PC 밖으로 보내지 않아 허용이 필요 없다. 모델이 있어야 켤 수 있다. 보정(Whisper 등)을 고를 수 있다.
    ///   말하는 중 글이 끝에 먼저 보인다.
    /// - 서버(OpenAI 호환): 설정 > 녹음기에서 주소를 넣고 전송을 허용했을 때만. 말 구간마다 보낸다.
    /// - Windows 음성 인식: 설정 > 녹음기에서 허용했을 때만(Microsoft 온라인 음성 인식). 이 PC에 설치된 언어로만 된다(한국어 팩은 없음).
    /// 듣는 때: 스위치가 켜져 있고 모니터링이 실제로 마이크를 듣는 동안(화면이 보이고 모니터링 체크)뿐. 허용이 풀리면 끄고 저장값도 끈다.
    /// 녹음 중에 시작한 말은 녹음 기준 시각으로 <c>녹음.wav.live.txt</c>에 남긴다(.voice.json은 건드리지 않음).
    /// 캡처 스레드는 <see cref="Current"/>.Push만 부른다.
    /// </summary>
    internal sealed class LiveCaptionPanel : Border
    {
        public const string KeyLiveCaption = "liveCaption";
        /// <summary>엔진: local(기본)·server·windows.</summary>
        public const string KeyEngine = "liveCaption.engine";
        /// <summary>이 PC 엔진 2단계 보정 모델: none · whisper-small(기본). 예전 값 sensevoice(2026-12-13 제거)는 whisper-small로 읽는다(<see cref="LiveCaptionSettings.RefineKey"/>).</summary>
        public const string KeyRefine = "liveCaption.refine";
        /// <summary>엔진이 '서버'일 때 쓸 서버 Id(<see cref="ApiServers"/>). 비었거나 지운 서버면 첫 번째 쓸 수 있는 서버.</summary>
        public const string KeyServer = "liveCaption.server";
        /// <summary>실시간 자막 문맥: 앞에서 받아쓴 글 몇 개를 다음 요청의 prompt로 넘길지("0"~"5", 없으면 0). 설정 > 녹음기 탭에서 고른다(서버 엔진).</summary>
        public const string KeyContextCaptions = "liveCaption.contextCaptions";
        /// <summary>Windows 음성 인식 엔진 허용(설정 > 녹음기). 예전 받아쓰기 탭 설정 이름을 그대로 쓴다.</summary>
        public const string KeyWindowsAllowed = "dictation.windowsAllowed";
        /// <summary>Windows 음성 인식 엔진 언어(없으면 한국어 → Windows 음성 언어).</summary>
        public const string KeyWindowsLanguage = "dictation.language";
        public const string LiveSuffix = LiveCaptionText.Suffix;
        private const string EngineLocal = LiveCaptionSettings.EngineLocal, EngineServer = LiveCaptionSettings.EngineServer;
        private const int MaxLines = 300;

        private readonly IPluginManager _m;
        private readonly Action<string> _status;
        private readonly Dictionary<string, List<LiveCaption>> _byRecording = new Dictionary<string, List<LiveCaption>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<LiveCaption> _lines = new List<LiveCaption>();

        private CheckBox _toggle;
        private readonly Dictionary<LiveCaption, Run> _runs = new Dictionary<LiveCaption, Run>();   // 2단계가 글을 바꿀 때 찾는다
        private TextBlock _state;
        private ScrollViewer _scroll;   // 세로로만 스크롤(가로 스크롤 없음)
        private TextBlock _flow;        // 확정 글을 이어 쓰고, 맨 끝에 말하는 중 글(_partial)
        private Run _partial;
        private bool _follow = true;    // 맨 아래를 따라감 — 사용자가 위로 올리면 끄고, 맨 아래로 내리면 다시 켠다
        private Button _clear, _copy;
        private ILiveCaptionEngine _live;
        private Border _where;
        private TextBlock _whereText;
        private Button _fix;
        private Action _fixAction;
        private string _engine = EngineLocal, _reason, _runningWith;    // 설정의 엔진, 켤 수 없는 이유, 지금 돌고 있는 엔진+보정
        private int _rate;
        private string _problem;
        private bool _syncing;

        public LiveCaptionPanel(IPluginManager manager, Action<string> status)
        {
            _m = manager;
            _status = status;
            LiveTrace.Init(_m.DataDirectory);
            Build();
            RefreshAvailability();
        }

        /// <summary>지금 소리를 받는 실시간 자막(없으면 null). 캡처 스레드에서 읽는다.</summary>
        public ILiveCaptionEngine Current { get { return Volatile.Read(ref _live); } }

        /// <summary>모니터링(마이크 듣기)이 켜져 있는지 — 화면이 알려 준다. 멈춘 사유를 "모니터링 꺼짐"과 "화면 가려짐"으로 나눈다.</summary>
        public Func<bool> MonitorOn { get; set; }

        /// <summary>[모니터링 켜기]를 누름 — 화면이 모니터링을 켠다.</summary>
        public Action TurnOnMonitor { get; set; }

        /// <summary>스위치가 켜져 있음(엔진이 실제로 도는지는 <see cref="Current"/>).</summary>
        public bool IsOn { get { return _toggle.IsChecked == true; } }

        private string ModelFolder { get { return LiveCaptionSettings.ModelFolder(_m); } }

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
            _clear.Click += (s, e) => { _lines.Clear(); ClearFlow(); UpdateButtons(); };
            _copy = SmallButton("복사", "LiveCaptionCopy", "실시간 자막 전체를 클립보드로 복사");
            _copy.Click += (s, e) => Copy();
            buttons.Children.Add(_clear);
            buttons.Children.Add(_copy);
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);

            // 처리 위치(이 PC / 전송 대상) — 상태 글이 좁아 말줄임돼도 보이게 따로(Codex UX 리뷰 1)
            _where = new Border { CornerRadius = new CornerRadius(2), BorderThickness = new Thickness(1), Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _whereText = new TextBlock { FontSize = 10.5 };
            AutomationProperties.SetAutomationId(_whereText, "LiveCaptionWhere");
            _where.Child = _whereText;
            DockPanel.SetDock(_where, Dock.Left);
            head.Children.Add(_where);
            // 멈춘 사유를 고치는 버튼(모니터링 켜기·설정 열기) — 사유가 있을 때만(Codex UX 리뷰 3)
            _fix = SmallButton("", "LiveCaptionFix", null);
            _fix.Visibility = Visibility.Collapsed;
            _fix.Click += (s, e) => _fixAction?.Invoke();
            DockPanel.SetDock(_fix, Dock.Right);
            head.Children.Add(_fix);

            _state = new TextBlock { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
            AutomationProperties.SetAutomationId(_state, "LiveCaptionState");
            _state.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            head.Children.Add(_state);
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);

            // 이어 쓰기: 확정된 말을 줄바꿈 없이 한 문단으로 붙이고 창 너비에서 접는다. 말하는 중 글은 맨 끝에 기울임체로.
            _flow = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 2, 4, 2), LineHeight = 20 };
            AutomationProperties.SetAutomationId(_flow, "LiveCaptionText");
            _flow.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            _partial = new Run { FontStyle = FontStyles.Italic };
            _partial.SetResourceReference(TextElement.ForegroundProperty, "SecondaryText");
            _flow.Inlines.Add(_partial);
            // 높이는 고정하지 않는다 — 자막 칸(탭)의 남은 높이를 모두 채운다(DockPanel 마지막 자식). 예전 별도 섹션 시절의 110px 고정은 넓은 칸 가운데 띠로만 보였다
            _scroll = new ScrollViewer { MinHeight = 80, Content = _flow,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            AutomationProperties.SetAutomationId(_scroll, "LiveCaptionList");
            _scroll.ScrollChanged += (s, e) =>
            {
                if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
                {
                    bool follow = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 4;     // 사용자가 스크롤함
                    if (follow != _follow)
                        LiveTrace.Write("ui", "follow=" + follow + " offset=" + (int)_scroll.VerticalOffset + "/" + (int)_scroll.ScrollableHeight);
                    _follow = follow;
                }
                else if (_follow)
                    _scroll.ScrollToEnd();      // 글이 늘거나(새 말·보정으로 길어짐·말하는 중 글) 창 크기가 바뀜
            };
            _scroll.SetResourceReference(BackgroundProperty, "PanelBackground");
            root.Children.Add(_scroll);
            Child = root;
            UpdateButtons();
        }

        /// <summary>머리 줄 오른쪽 작은 버튼(왼쪽 여백 — 오른쪽에 붙여 쌓는다).</summary>
        private static Button SmallButton(string text, string id, string tip)
        {
            var b = UiKit.SmallButton(text, tip, id);
            b.Padding = new Thickness(8, 1, 8, 1);
            b.Margin = new Thickness(4, 0, 0, 0);
            return b;
        }

        // ───────────────────────── 엔진·켜기·끄기 ─────────────────────────

        /// <summary>
        /// 설정과 모델을 다시 읽어 스위치를 맞춘다(화면이 약 2초마다 부른다). 엔진의 허용이 풀렸으면 끄고 저장값도 끈다
        /// (나중에 다시 허용해도 저절로 보내기 시작하지 않게). 설정에서 엔진·보정을 바꿨으면 켜져 있는 자막을 새 설정으로 다시 시작한다.
        /// </summary>
        public void RefreshAvailability()
        {
            _engine = LiveCaptionSettings.Engine(_m);
            _reason = LiveCaptionSettings.Reason(_m, _engine, out bool keepSwitch);
            _syncing = true;
            try
            {
                _toggle.IsEnabled = _reason == null;
                _toggle.ToolTip = _reason ?? LiveCaptionSettings.EngineLabel(_m, _engine) + Refining() + " — " + Describe(_engine) + "\n엔진·보정은 설정 > 녹음기에서 바꿉니다.";
                if (_reason != null && (_toggle.IsChecked == true || Setting(KeyLiveCaption) == "true"))
                {
                    _toggle.IsChecked = false;
                    if (!keepSwitch)
                        SaveSetting(KeyLiveCaption, "false");
                }
                else if (_reason == null && _toggle.IsChecked != true && Setting(KeyLiveCaption) == "true")
                    _toggle.IsChecked = true;
            }
            finally
            {
                _syncing = false;
            }
            if (_reason != null)
                Stop();
            else if (_live != null && _runningWith != Signature())
            {
                LiveTrace.Write("ui", "설정이 바뀜 " + _runningWith + " → " + Signature() + " — 다시 시작");
                Stop();
                Changed?.Invoke();      // 화면이 Update로 새 설정으로 다시 시작한다
            }
            UpdateState();
        }

        /// <summary>지금 설정으로 돌릴 엔진+보정+콘텐츠 언어 — 설정에서 하나라도 바뀌면 켜져 있는 자막을 다시 시작한다(Windows 엔진은 자기 언어 설정을 쓴다).</summary>
        private string Signature()
        {
            return _engine + "|" + (_engine == EngineLocal ? LiveCaptionSettings.RefineToUse(_m)?.Key ?? "none" : "")
                + "|" + (_engine == LiveCaptionSettings.EngineWindows ? "" : LiveCaptionSettings.Language(_m));
        }

        private string Refining()
        {
            if (_engine != EngineLocal)
                return "";
            var r = LiveCaptionSettings.RefineToUse(_m);
            return r != null ? " + 보정 " + LiveCaptionSettings.RefineLabel(r.Key) : "";
        }

                private string Describe(string key)
        {
            switch (key)
            {
                case EngineLocal: return "모니터링 중 말을 이 PC에서 받아써 아래에 붙입니다(한국어, 소리를 밖으로 보내지 않음). 화자는 구분하지 않습니다.";
                case EngineServer:
                    var api = LiveCaptionSettings.Server(_m);
                    return "말 구간마다 마이크 소리를 " + api.DisplayName + "(" + ApiEndpoint.HostOf(api.Endpoint) + ")로 보내 받아쓴 글을 아래에 붙입니다. 화자는 구분하지 않습니다.";
                default: return "Windows가 마이크 소리를 Microsoft 온라인 음성 인식으로 보내 받아씁니다. 이 PC에 설치된 음성 인식 언어로만 됩니다.";
            }
        }

        private void OnToggleClicked()
        {
            if (_syncing)
                return;
            bool on = _toggle.IsChecked == true;
            SaveSetting(KeyLiveCaption, on ? "true" : "false");
            string key = _engine;
            if (on)
                _status(key == EngineLocal ? "실시간 자막: 모니터링 중 말을 이 PC에서 받아씁니다(소리를 밖으로 보내지 않음)."
                    : key == EngineServer ? "실시간 자막: 녹음하지 않을 때도 마이크 소리를 " + ApiEndpoint.HostOf(LiveCaptionSettings.Server(_m).Endpoint ?? "") + "로 보냅니다(말 구간마다, 모니터링 중일 때)."
                    : "실시간 자막: 모니터링 중 Windows가 마이크 소리를 Microsoft 온라인 음성 인식으로 보냅니다.");
            else
                _status(key == EngineLocal ? "실시간 자막을 껐습니다." : "실시간 자막을 껐습니다. 더는 소리를 보내지 않습니다.");
            Changed?.Invoke();
        }

        /// <summary>녹음 옆 .live.txt를 새로 썼다(새 줄·보정) — 인자는 녹음 경로. 녹음 파일 탭이 그 녹음을 보고 있으면 다시 읽는다.</summary>
        public event Action<string> RecordingCaptionsSaved;

        /// <summary>스위치·엔진이 바뀜 — 화면이 <see cref="Update"/>를 다시 부른다.</summary>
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
            if (_reason != null)
                return;
            ILiveCaptionEngine live;
            try
            {
                switch (_engine)
                {
                    case EngineLocal:
                        live = new LocalLiveEngine(_m.PluginDirectory, ModelFolder, sampleRate, LiveCaptionSettings.RefineToUse(_m));
                        break;
                    case EngineServer:
                        var api = LiveCaptionSettings.Server(_m);
                        if (!api.Usable)
                            return;
                        live = new ServerLiveEngine(sampleRate, SharedHttp.Requests, api.Endpoint, api.Model, api.ApiKey, ContextCaptions(_m), LiveCaptionSettings.Language(_m));
                        break;
                    default:
                        live = new WindowsLiveEngine(_m.PluginDirectory, Setting(KeyWindowsLanguage));
                        break;
                }
            }
            catch (Exception ex)
            {
                _problem = "시작하지 못했습니다: " + ex.Message;
                _status("실시간 자막을 시작하지 못했습니다: " + ex.Message);
                return;
            }
            live.Caption += c => Dispatcher.BeginInvoke(new Action(() => OnCaption(live, c)));
            live.Partial += t => Dispatcher.BeginInvoke(new Action(() => { if (live == _live) SetPartial(t); }));
            live.Problem += (message, fatal) => Dispatcher.BeginInvoke(new Action(() => OnProblem(live, message, fatal)));
            live.Revised += (c, text) => Dispatcher.BeginInvoke(new Action(() => OnRevised(c, text)));
            _rate = sampleRate;
            _problem = null;
            _runningWith = Signature();
            Volatile.Write(ref _live, live);
        }

        /// <summary>멈춘다(화면 닫힘·모니터링 꺼짐·스위치 끔·엔진 바꿈). 이 PC 엔진은 마지막 말을 마무리해 늦게 붙일 수 있다.</summary>
        public void Stop()
        {
            var live = Interlocked.Exchange(ref _live, null);
            live?.Dispose();
            if (_partial != null)
                SetPartial("");
            UpdateState();
        }

        private void OnProblem(ILiveCaptionEngine from, string message, bool fatal)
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
                SaveSetting(KeyLiveCaption, "false");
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
            string fix = null;
            Action fixAction = null;
            if (!_toggle.IsEnabled)
            {
                text = _reason ?? "";
                fix = "설정 열기";
                fixAction = () => SettingsWindow.Show(_m, Window.GetWindow(this), RefreshAvailability);
            }
            else if (_toggle.IsChecked != true)
                text = LiveCaptionSettings.EngineLabel(_m, _engine) + Refining() + " · 꺼짐" + (_engine == EngineLocal ? "" : " — 소리를 보내지 않습니다");
            else if (live == null && _problem == null && MonitorOn != null && !MonitorOn())
            {
                text = "모니터링(마이크 듣기)이 꺼져 있어 멈춤";
                fix = "모니터링 켜기";
                fixAction = TurnOnMonitor;
            }
            else if (live == null)
                text = _problem ?? "화면이 가려져 멈춤 — 녹음기 화면을 다시 보이면 이어집니다";
            else
            {
                text = live.Target;
                if (live.Pending > 0)
                    text += " · 인식 대기 " + live.Pending;
                if (_problem != null)
                    text += " · " + _problem;
            }
            _state.Text = text;
            _state.ToolTip = text;
            _fixAction = fixAction;
            _fix.Content = fix ?? "";
            _fix.Visibility = fix != null && fixAction != null ? Visibility.Visible : Visibility.Collapsed;
            UpdateWhere();
        }

        /// <summary>처리 위치 배지: 이 PC면 초록 "이 PC에서 처리", 아니면 주황 "→ 전송 대상".</summary>
        private void UpdateWhere()
        {
            bool local = _engine == EngineLocal;
            string target = local ? "이 PC에서 처리"
                : _engine == EngineServer ? "→ " + (ApiEndpoint.HostOf(LiveCaptionSettings.Server(_m).Endpoint ?? "") is string h && h.Length > 0 ? h : "서버") + " 전송"
                : "→ Microsoft 전송";
            _whereText.Text = target;
            var brush = local ? System.Windows.Media.Brushes.SeaGreen : System.Windows.Media.Brushes.DarkOrange;
            _whereText.Foreground = brush;
            _where.BorderBrush = brush;
            _where.ToolTip = local ? "소리는 이 PC 밖으로 나가지 않습니다." : "실시간 자막이 켜져 있으면 말 구간의 소리를 이곳으로 보냅니다.";
        }

        /// <summary>고른 엔진을 지금 쓸 수 없음(모델 없음·허용 안 됨) — 화면이 주기적으로 다시 확인해 모델을 넣거나 허용하면 곧 켤 수 있게 한다.</summary>
        public bool Unavailable { get { return _reason != null; } }

        /// <summary>화면 타이머에서 주기적으로: 대기 수·상태 표시.</summary>
        public void Tick()
        {
            if (_live != null)
                UpdateState();
        }

        // ───────────────────────── 줄 ─────────────────────────

        private void OnCaption(ILiveCaptionEngine from, LiveCaption caption)
        {
            _problem = null;
            if (caption.RecordingPath != null)
                SaveForRecording(caption);
            LiveTrace.Write("ui", "caption #" + (_lines.Count + 1) + " follow=" + _follow + " \"" + caption.Text + "\"");
            _lines.Add(caption);
            var piece = Piece(caption);
            _runs[caption] = piece;
            _flow.Inlines.InsertBefore(_partial, piece);
            while (_lines.Count > MaxLines)
            {
                _runs.Remove(_lines[0]);
                _lines.RemoveAt(0);
                _flow.Inlines.Remove(_flow.Inlines.FirstInline);
            }
            UpdateButtons();
            UpdateState();
        }

        /// <summary>확정된 말 한 조각(뒤에 띄어쓰기). 시각은 글 위에 마우스를 올리면 보인다.</summary>
        private static Run Piece(LiveCaption c)
        {
            var run = new Run(c.Text + " ");
            run.ToolTip = TimeLabel(c) + (c.RecordingPath != null ? "  (녹음 " + Path.GetFileName(c.RecordingPath) + " 기준 시각)" : "");
            return run;
        }

        /// <summary>말하는 중 글을 맨 끝에 보인다. 따라 내려가기는 <see cref="_scroll"/>의 ScrollChanged가 맡는다(위를 읽는 중이면 그대로).</summary>
        private void SetPartial(string text)
        {
            _partial.Text = text ?? "";
        }

        /// <summary>2단계가 더 정확한 글을 보냄: 그 조각만 바꾸고, 녹음 중에 한 말이면 .live.txt도 다시 쓴다(늦게 와도 — 엔진을 멈춘 뒤라도).</summary>
        private void OnRevised(LiveCaption caption, string text)
        {
            if (!_runs.TryGetValue(caption, out var run))
            {
                LiveTrace.Write("ui", "revise 무시(지웠거나 밀려남) \"" + text + "\"");
                return;     // 지웠거나 오래돼 밀려남
            }
            LiveTrace.Write("ui", "revise \"" + caption.Text + "\" → \"" + text + "\"");
            caption.Text = text;
            run.Text = text + " ";
            run.ToolTip = TimeLabel(caption) + " · 보정됨" + (caption.RecordingPath != null ? "  (녹음 " + Path.GetFileName(caption.RecordingPath) + " 기준 시각)" : "");
            if (caption.RecordingPath != null)
                SaveForRecording(caption);
        }

        private void ClearFlow()
        {
            _follow = true;
            _runs.Clear();
            _flow.Inlines.Clear();
            _partial.Text = "";
            _flow.Inlines.Add(_partial);
        }

        private static string TimeLabel(LiveCaption c) { return LiveCaptionText.TimeLabel(c); }

        /// <summary>녹음 옆 .live.txt에 그 녹음의 줄을 녹음 시각 순으로 다시 쓴다(늦게 도착한 줄도 반영 — 녹음이 끝난 뒤에도).</summary>
        private void SaveForRecording(LiveCaption caption)
        {
            if (!_byRecording.TryGetValue(caption.RecordingPath, out var list))
                _byRecording[caption.RecordingPath] = list = new List<LiveCaption>();
            if (!list.Contains(caption))
                list.Add(caption);      // 보정(revise)으로 다시 쓸 때는 같은 줄 — 두 번 넣으면 .live.txt에 줄이 겹친다
            string path = caption.RecordingPath + LiveSuffix;
            try
            {
                if (!Directory.Exists(Path.GetDirectoryName(path)))
                    return;
                string temp = path + ".tmp";
                File.WriteAllText(temp, LiveCaptionText.Format(list), new UTF8Encoding(true));
                File.Move(temp, path, true);
                RecordingCaptionsSaved?.Invoke(caption.RecordingPath);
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

        private string Setting(string key)
        {
            try { return _m.GetSetting(key); }
            catch (Exception) { return null; }
        }

        private void SaveSetting(string key, string value)
        {
            try { _m.SetSetting(key, value); }
            catch (Exception ex) { _status("설정을 저장하지 못했습니다: " + ex.Message); }
        }

    }
}
