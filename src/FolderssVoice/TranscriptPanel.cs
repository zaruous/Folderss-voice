using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 고른 녹음의 자막: 만들기(이 PC에서 화자 분리 + 인식), 화자 이름 바꾸기·합치기, 줄 고치기, 화자 구간만 잘라내기, SRT 내보내기.
    /// 원본은 녹음 옆 사이드카(<c>녹음.wav.voice.json</c>)이고 고칠 때마다 바로 저장한다(플러그인에는 종료 알림이 없다).
    /// </summary>
    internal sealed class TranscriptPanel : Grid
    {
        private const string KeyAsr = "asrModel", KeySpeakers = DiarizationSettings.SpeakerCountKey;     // 화자 수는 설정 > 녹음기 > [화자 분리]와 같은 키
        private static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Consolas, Courier New");

        private readonly IPluginManager _m;
        private readonly Action<double> _playAt;
        private readonly Action<string> _status;
        private readonly Action<string> _filesChanged;

        private RecordingInfo _file;
        private Transcript _transcript;
        private CancellationTokenSource _cancel;
        private readonly List<Border> _rows = new List<Border>();
        private int _currentRow = -1;
        private bool _refreshingAsr;

        private TextBlock _fileText, _hint, _busyText, _whereText;
        private Border _where;
        private ComboBox _asrCombo, _countCombo;
        private Button _makeButton, _srtButton, _cancelButton;
        private ProgressBar _bar;
        private FrameworkElement _busyPanel;
        private StackPanel _prompt, _makePrompt;
        private TextBlock _makeFileText;

        /// <summary>[자막 만들기] 탭 내용(녹음기 화면이 자막 칸의 별도 탭에 붙인다). 이 패널 자신은 [녹음 파일] 탭 — 재생·고치기·SRT.</summary>
        public FrameworkElement MakeView { get; private set; }

        /// <summary>자막을 새로 만들었음(녹음기 화면은 [녹음 파일] 탭으로 넘긴다).</summary>
        public event Action TranscriptMade;
        private WrapPanel _speakers;
        private CheckBox _overlapCheck;
        private ListBox _list;

        /// <param name="playAt">그 시각(초)부터 고른 녹음을 재생</param>
        /// <param name="status">상태 줄에 문구 표시</param>
        /// <param name="filesChanged">녹음 폴더 내용이 바뀜 — 인수는 골라 둘 파일(없으면 지금 선택 유지)</param>
        public TranscriptPanel(IPluginManager manager, Action<double> playAt, Action<string> status, Action<string> filesChanged)
        {
            _m = manager;
            _playAt = playAt;
            _status = status;
            _filesChanged = filesChanged;
            Build();
            SetFile(null);
        }

        public bool Busy { get { return _cancel != null; } }

        private string ModelFolder { get { return Path.Combine(_m.DataDirectory, "models"); } }

        // ───────────────────────── 화면 구성 ─────────────────────────

        private void Build()
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            // 제목("자막")은 녹음기 화면의 자막 섹션 머리([실시간 | 녹음 파일])가 맡는다
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(buttons, Dock.Right);
            _asrCombo = UiKit.Id(new ComboBox { Height = UiKit.FieldHeight, Padding = UiKit.ComboPadding, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 230,
                ToolTip = "받아쓰기 방식. 모델 항목은 이 PC에서만 돌고, '서버' 항목은 설정에서 허용한 서버로 잘라낸 소리를 보냅니다." }, "AsrCombo");
            RefreshAsrChoices();
            _asrCombo.DropDownOpened += (s, e) => RefreshAsrChoices();     // 설정 창에서 서버를 바꿨을 수 있다
            _asrCombo.SelectionChanged += (s, e) =>
            {
                if (!_refreshingAsr && _asrCombo.SelectedItem is AsrModel chosen)
                    Save(KeyAsr, chosen.Key);
                UpdateWhere();
            };
            _countCombo = UiKit.Id(new ComboBox { Height = UiKit.FieldHeight, Padding = UiKit.ComboPadding, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "말한 사람 수. 알면 정해 주는 쪽이 정확합니다." }, "SpeakerCountCombo");
            _countCombo.Items.Add("화자 수 자동");
            for (int n = 1; n <= DiarizationSettings.MaxSpeakers; n++)
                _countCombo.Items.Add(n + "명");
            _countCombo.SelectedIndex = DiarizationSettings.SpeakerCount(Setting);
            _countCombo.SelectionChanged += (s, e) => Save(KeySpeakers, _countCombo.SelectedIndex.ToString());
            _makeButton = UiKit.Id(UiKit.SmallButton("자막 만들기", "화자를 나누고 받아씁니다(이 PC에서 처리)"), "MakeTranscriptButton");
            _makeButton.Click += (s, e) => OnMake();
            _srtButton = UiKit.Id(UiKit.SmallButton("SRT 내보내기", "녹음 옆에 같은 이름의 .srt로 저장"), "SrtButton");
            _srtButton.Click += (s, e) => ExportSrt();
            // 처리 위치: 고른 받아쓰기가 이 PC인지 서버로 보내는지(Codex UX 리뷰 1)
            _whereText = new TextBlock { FontSize = 10.5 };
            AutomationProperties.SetAutomationId(_whereText, "TranscriptWhere");
            _where = new Border { CornerRadius = new CornerRadius(2), BorderThickness = new Thickness(1), Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Child = _whereText };
            // [자막 만들기] 탭(MakeView): 파일 이름 · 처리 위치 · 받아쓰기 방식 · 화자 수 · [자막 만들기] · 진행 · 확인 줄
            var makeRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            makeRow.Children.Add(_where);
            makeRow.Children.Add(_asrCombo);
            UpdateWhere();
            makeRow.Children.Add(_countCombo);
            makeRow.Children.Add(_makeButton);
            buttons.Children.Add(_srtButton);
            head.Children.Add(buttons);
            _fileText = UiKit.Id(new TextBlock { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }, "TranscriptFileText");
            _fileText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            head.Children.Add(_fileText);
            Children.Add(head);

            var busy = new DockPanel { Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
            _cancelButton = UiKit.Id(UiKit.SmallButton("취소", null), "TranscriptCancelButton");
            _cancelButton.Margin = new Thickness(6, 0, 0, 0);
            _cancelButton.Click += (s, e) => _cancel?.Cancel();
            DockPanel.SetDock(_cancelButton, Dock.Right);
            busy.Children.Add(_cancelButton);
            _busyText = UiKit.Id(new TextBlock { Width = 210, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }, "TranscriptBusyText");
            DockPanel.SetDock(_busyText, Dock.Left);
            busy.Children.Add(_busyText);
            _bar = UiKit.Id(new ProgressBar { Height = 8, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center }, "TranscriptProgress");
            busy.Children.Add(_bar);
            _busyPanel = busy;
            _makePrompt = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            _makeFileText = UiKit.Id(new TextBlock { Margin = new Thickness(0, 0, 0, 6), TextTrimming = TextTrimming.CharacterEllipsis }, "MakeFileText");
            _makeFileText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            var makeNote = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 4, 0, 0),
                Text = "고른 녹음 전체를 다시 받아써서 화자별 자막을 만듭니다(화자 나누기는 이 PC). 만든 자막은 [녹음 파일] 탭에서 재생·고치기·SRT 내보내기를 합니다." };
            makeNote.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            var make = new StackPanel();
            make.Children.Add(_makeFileText);
            make.Children.Add(makeRow);
            make.Children.Add(busy);
            make.Children.Add(_makePrompt);
            make.Children.Add(makeNote);
            MakeView = UiKit.Id(new ScrollViewer { Content = make, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "MakeTranscriptView");

            _prompt = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            SetRow(_prompt, 2);
            Children.Add(_prompt);

            var speakerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _overlapCheck = UiKit.Id(new CheckBox { Content = "잘라낼 때 겹친 구간 포함", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 4, 0, 0),
                ToolTip = "두 사람이 동시에 말한 구간에는 다른 사람 목소리가 함께 들어 있습니다. 기본은 뺍니다." }, "OverlapCheck");
            _overlapCheck.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            DockPanel.SetDock(_overlapCheck, Dock.Right);
            speakerRow.Children.Add(_overlapCheck);
            _speakers = UiKit.Id(new WrapPanel(), "SpeakerPanel");
            speakerRow.Children.Add(_speakers);
            SetRow(speakerRow, 3);
            Children.Add(speakerRow);

            _list = UiKit.Id(new ListBox { HorizontalContentAlignment = HorizontalAlignment.Stretch, BorderThickness = new Thickness(1) }, "TranscriptList");
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            _list.SetResourceReference(BackgroundProperty, "PanelBackground");
            _list.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            SetRow(_list, 4);
            Children.Add(_list);
            _hint = UiKit.Id(new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Left, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 6, 6, 6), IsHitTestVisible = false }, "TranscriptHint");
            _hint.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            SetRow(_hint, 4);
            Children.Add(_hint);
        }

        /// <summary>
        /// 받아쓰기 선택 항목: 이 PC 모델들 + (설정에서 허용한 경우에만) 외부 서버. 저장된 선택이 더는 없으면 기본 모델로 돌아간다
        /// — 허용을 끈 서버로는 보내지 않는다.
        /// </summary>
        private void RefreshAsrChoices()
        {
            var choices = ModelCatalog.AsrModels.ToList();
            foreach (var api in ApiServers.Usable(_m))
                choices.Add(ModelCatalog.Api(api.Id, api.DisplayName, api.Endpoint, api.Model, api.ApiKey));
            string wanted = (_asrCombo.SelectedItem as AsrModel)?.Key ?? Setting(KeyAsr);
            if (wanted == ModelCatalog.ApiKeyName)
                wanted = ModelCatalog.ApiKeyName + ":" + ApiServers.LegacyId;     // 서버 하나이던 때 저장한 선택
            _refreshingAsr = true;
            try
            {
                _asrCombo.ItemsSource = choices;
                _asrCombo.SelectedItem = choices.FirstOrDefault(c => c.Key == wanted) ?? choices[0];
            }
            finally
            {
                _refreshingAsr = false;
            }
        }

        // ───────────────────────── 파일 고르기·표시 ─────────────────────────

        /// <summary>고른 녹음이 바뀜. null이면(선택 없음·녹음 중) 안내만 보인다.</summary>
        private void UpdateWhere()
        {
            if (_where == null)
                return;
            var asr = _asrCombo.SelectedItem as AsrModel;
            bool server = asr != null && !string.IsNullOrEmpty(asr.ApiUrl);
            string host = server ? ApiEndpoint.HostOf(asr.ApiUrl) : null;
            _whereText.Text = server ? "→ " + (string.IsNullOrEmpty(host) ? "서버" : host) + " 전송" : "이 PC에서 처리";
            var brush = server ? Brushes.DarkOrange : Brushes.SeaGreen;
            _whereText.Foreground = brush;
            _where.BorderBrush = brush;
            _where.ToolTip = server ? "[자막 만들기]는 화자 나누기만 이 PC에서 하고, 줄마다 잘라낸 소리를 이 서버로 보냅니다." : "소리는 이 PC 밖으로 나가지 않습니다.";
        }

        /// <summary>실시간 자막(.live.txt)이 바뀜: 지금 그 녹음의 실시간 자막을 보고 있으면(화자별 자막 없음) 다시 읽는다.</summary>
        public void RefreshLive(string wavPath)
        {
            if (_file == null || Busy || !string.Equals(_file.Path, wavPath, StringComparison.OrdinalIgnoreCase) || File.Exists(Transcript.SidecarPath(_file.Path)))
                return;
            SetFile(_file);
        }

        public void SetFile(RecordingInfo file)
        {
            _file = file;
            _transcript = null;
            _prompt.Children.Clear();
            _makePrompt.Children.Clear();
            _fileText.Text = file == null ? "" : file.Name;
            if (file != null)
            {
                string sidecar = Transcript.SidecarPath(file.Path);
                if (File.Exists(sidecar))
                {
                    try
                    {
                        _transcript = Transcript.Load(sidecar);
                    }
                    catch (Exception ex)
                    {
                        _status("자막 파일을 읽지 못했습니다: " + ex.Message);
                    }
                }
                else
                {
                    // 화자별 자막이 없으면 녹음 중에 받아쓴 실시간 자막(.live.txt)을 보인다(화자 구분 없음). 고치면 자막 파일(.voice.json)로 저장된다
                    string live = file.Path + LiveCaptionText.Suffix;
                    try
                    {
                        if (File.Exists(live))
                        {
                            var lines = LiveCaptionText.Parse(File.ReadAllText(live, System.Text.Encoding.UTF8));
                            if (lines.Count > 0)
                            {
                                _transcript = LiveCaptionText.ToTranscript(lines, file.Duration.TotalSeconds);
                                _fileText.Text = file.Name + "  · 실시간 자막(녹음 중 받아쓴 글)";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _status("실시간 자막 파일을 읽지 못했습니다: " + ex.Message);
                    }
                }
            }
            _makeFileText.Text = file == null ? "오른쪽에서 녹음을 고르세요." : file.Name
                + (File.Exists(Transcript.SidecarPath(file.Path)) ? "  · 자막 있음(다시 만들면 .bak로 남김)" : _transcript != null ? "  · 실시간 자막만 있음" : "  · 자막 없음");
            Rebuild();
        }

        private void Rebuild()
        {
            RebuildSpeakers();
            RebuildLines();
            bool usable = _file != null && _file.Valid && !_file.NeedsRepair && _file.ActualDataBytes > 0;
            _makeButton.IsEnabled = usable && !Busy;
            _srtButton.IsEnabled = _transcript != null && _transcript.Lines.Count > 0;
            _overlapCheck.Visibility = _transcript != null && _transcript.Lines.Any(l => l.Overlap) ? Visibility.Visible : Visibility.Collapsed;
            _hint.Text = _file == null ? "오른쪽에서 녹음을 고르면 자막을 만들거나 고칠 수 있습니다."
                : !usable ? "이 파일은 읽을 수 없거나 복구가 필요합니다."
                : _transcript == null ? "이 녹음에는 자막이 없습니다. 녹음하면서 실시간 자막을 켜 두면 여기에 남고, [자막 만들기] 탭에서 화자별 자막을 만들 수도 있습니다."

                : _transcript.Lines.Count == 0 ? "말소리를 찾지 못했습니다." : "";
            _hint.Visibility = _hint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RebuildSpeakers()
        {
            _speakers.Children.Clear();
            if (_transcript == null)
                return;
            foreach (var speaker in _transcript.Speakers)
            {
                var s = speaker;
                var name = UiKit.Id(new TextBox { Text = s.Name, Width = 92, Height = UiKit.FieldHeight, VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, ToolTip = "이름을 바꾸면 이 화자의 모든 줄에 반영됩니다" }, "SpeakerName_" + s.Id);
                Action commit = () =>
                {
                    if (name.Text.Trim() != s.Name)
                        RenameSpeaker(s, name.Text);
                };
                name.LostFocus += (o, e) => commit();
                name.KeyDown += (o, e) =>
                {
                    if (e.Key == Key.Enter) { commit(); e.Handled = true; }
                    else if (e.Key == Key.Escape) { name.Text = s.Name; e.Handled = true; }
                };
                var time = new TextBlock { Text = Format(_transcript.SpeakerDuration(s.Id).TotalSeconds), FontFamily = Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 5, 0) };
                time.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
                var listen = UiKit.Id(UiKit.SmallButton("▶", "이 화자의 가장 긴 말부터 들어 보기"), "SpeakerPlay_" + s.Id);
                listen.Margin = new Thickness(0, 0, 2, 0);
                listen.Click += (o, e) =>
                {
                    var longest = _transcript.Lines.Where(l => l.Speaker == s.Id).OrderByDescending(l => l.End - l.Start).FirstOrDefault();
                    if (longest != null)
                        _playAt(longest.Start);
                };
                var cut = UiKit.Id(UiKit.SmallButton("잘라내기", "이 화자가 말한 구간만 이어 붙인 새 WAV를 만듭니다"), "SpeakerCut_" + s.Id);
                cut.Margin = new Thickness(0);
                cut.Click += (o, e) => CutSpeaker(s);
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(name);
                row.Children.Add(time);
                row.Children.Add(listen);
                row.Children.Add(cut);
                var chip = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(0, 0, 6, 4), Child = row };
                chip.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                _speakers.Children.Add(chip);
            }
        }

        private void RebuildLines()
        {
            _list.Items.Clear();
            _rows.Clear();
            _currentRow = -1;
            if (_transcript == null)
                return;
            foreach (var l in _transcript.Lines)
            {
                var line = l;
                var time = new Button { Content = Format(line.Start), FontFamily = Mono, FontSize = 11, Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "여기부터 재생" };
                time.Click += (o, e) => _playAt(line.Start);
                DockPanel.SetDock(time, Dock.Left);
                var who = new ComboBox { Width = 96, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "이 줄의 화자" };
                foreach (var s in _transcript.Speakers)
                    who.Items.Add(new ComboBoxItem { Content = _transcript.SpeakerName(s.Id), Tag = s.Id, IsSelected = s.Id == line.Speaker });
                who.SelectionChanged += (o, e) =>
                {
                    var id = (who.SelectedItem as ComboBoxItem)?.Tag as string;
                    if (id == null || id == line.Speaker)
                        return;
                    line.Speaker = id;
                    SaveTranscript();
                    RebuildSpeakers();      // 화자별 말한 시간이 바뀐다
                };
                DockPanel.SetDock(who, Dock.Left);
                var row = new DockPanel();
                row.Children.Add(time);
                row.Children.Add(who);
                if (line.Overlap)
                {
                    var tag = new TextBlock { Text = "겹침", FontSize = 10, Foreground = Brushes.Orange, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0), ToolTip = "다른 화자와 동시에 말한 구간" };
                    DockPanel.SetDock(tag, Dock.Right);
                    row.Children.Add(tag);
                }
                var text = new TextBox { Text = line.Text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
                text.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
                text.SetResourceReference(TextBox.CaretBrushProperty, "PrimaryText");
                text.LostFocus += (o, e) =>
                {
                    if (text.Text == line.Text)
                        return;
                    line.Text = text.Text;
                    SaveTranscript();
                };
                row.Children.Add(text);
                var border = new Border { Padding = new Thickness(2), Child = row };
                _rows.Add(border);
                _list.Items.Add(new ListBoxItem { Content = border, Padding = new Thickness(0), Focusable = false });
            }
        }

        /// <summary>재생 위치에 해당하는 줄을 강조한다.</summary>
        public void SetPlayPosition(double seconds)
        {
            if (_transcript == null)
                return;
            int index = _transcript.Lines.FindIndex(l => seconds >= l.Start && seconds < l.End);
            if (index == _currentRow)
                return;
            if (_currentRow >= 0 && _currentRow < _rows.Count)
                _rows[_currentRow].Background = null;
            _currentRow = index;
            if (index >= 0 && index < _rows.Count)
            {
                _rows[index].SetResourceReference(Border.BackgroundProperty, "SelectionBrush");
                _rows[index].BringIntoView();
            }
        }

        // ───────────────────────── 화자 이름·합치기·잘라내기 ─────────────────────────

        private void RenameSpeaker(TranscriptSpeaker speaker, string name)
        {
            TranscriptSpeaker same;
            try
            {
                same = _transcript.RenameSpeaker(speaker.Id, name);
            }
            catch (ArgumentException ex)
            {
                _status(ex.Message);
                RebuildSpeakers();
                return;
            }
            SaveTranscript();
            Rebuild();
            _status("화자 이름을 바꿨습니다: " + speaker.Name + " (" + _transcript.Lines.Count(l => l.Speaker == speaker.Id) + "줄)");
            if (same == null)
                return;
            // 같은 사람이 두 화자로 나뉜 경우가 흔하다 — 합칠지 묻는다
            ShowPrompt(_prompt, "'" + speaker.Name + "' 이름의 화자가 둘입니다. 한 사람이면 합치세요(합치면 되돌릴 수 없습니다).",
                ("합치기", "MergeSpeakersButton", () =>
                {
                    int moved = _transcript.MergeSpeakers(speaker.Id, same.Id);
                    SaveTranscript();
                    Rebuild();
                    _status("화자를 합쳤습니다: " + same.Name + " (" + moved + "줄 옮김)");
                }),
                ("따로 두기", null, () => { }));
        }

        private async void CutSpeaker(TranscriptSpeaker speaker)
        {
            try
            {
                var file = _file;
                if (file == null || _transcript == null)
                    return;
                var ranges = SpeakerCut.Ranges(_transcript, speaker.Id, file.Duration.TotalSeconds, _overlapCheck.IsChecked == true);
                if (ranges.Count == 0)
                {
                    _status("잘라낼 구간이 없습니다(겹친 구간뿐이면 '겹친 구간 포함'을 켜세요).");
                    return;
                }
                string target = CutPath(file.Path, speaker.Name);
                double seconds = await Task.Run(() => SpeakerCut.WriteFile(file.Path, target, ranges));
                _filesChanged(null);
                _status("'" + speaker.Name + "' 구간 " + ranges.Count + "개를 이어 붙였습니다: " + Path.GetFileName(target) + " (" + Format(seconds) + ")");
            }
            catch (Exception ex)
            {
                _status("잘라내지 못했습니다: " + ex.Message);
            }
        }

        /// <summary>원본이름_화자이름.wav — 파일 이름에 못 쓰는 글자는 _로, 이미 있으면 _2, _3 …</summary>
        internal static string CutPath(string wavPath, string speakerName)
        {
            var bad = Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }).ToArray();
            string safe = new string((speakerName ?? "").Trim().Select(c => bad.Contains(c) ? '_' : c).ToArray());
            if (safe.Length == 0)
                safe = "화자";
            string stem = Path.Combine(Path.GetDirectoryName(wavPath), Path.GetFileNameWithoutExtension(wavPath) + "_" + safe);
            string path = stem + RecordingFiles.Extension;
            for (int n = 2; File.Exists(path); n++)
                path = stem + "_" + n + RecordingFiles.Extension;
            return path;
        }

        private void ExportSrt()
        {
            if (_file == null || _transcript == null)
                return;
            try
            {
                string path = Path.ChangeExtension(_file.Path, ".srt"), temp = path + ".tmp";
                File.WriteAllText(temp, _transcript.ToSrt(), new UTF8Encoding(true));
                File.Move(temp, path, true);
                _status("SRT를 저장했습니다: " + Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                _status("SRT를 저장하지 못했습니다: " + ex.Message);
            }
        }

        private void SaveTranscript()
        {
            if (_file == null || _transcript == null)
                return;
            try
            {
                _transcript.Save(Transcript.SidecarPath(_file.Path));
            }
            catch (Exception ex)
            {
                _status("자막을 저장하지 못했습니다: " + ex.Message);
            }
        }

        // ───────────────────────── 자막 만들기 ─────────────────────────

        private void OnMake()
        {
            if (_file == null || Busy)
                return;
            var file = _file;
            RefreshAsrChoices();        // 설정이 바뀌었으면(허용 해제·주소 변경) 지금 값으로
            var asr = (AsrModel)_asrCombo.SelectedItem;
            string language = LiveCaptionSettings.Language(_m);
            if (asr.Kind == ModelCatalog.KoreanStreamingAsr.Kind && !ContentLanguage.IsKorean(language))
            {
                ShowPrompt(_makePrompt, "'" + asr.DisplayName + "'은 한국어 전용이라 콘텐츠 언어 '" + ContentLanguage.Label(language) + "'로는 자막을 만들 수 없습니다. "
                    + "Whisper 모델이나 서버를 고르거나, 설정 > 녹음기 > 언어를 한국어로 두세요.",
                    ("확인", "LanguageMismatchOk", () => { }));
                return;
            }
            Action start = () =>
            {
                var missing = ModelCatalog.Missing(ModelFolder, ModelCatalog.Required(asr));
                if (missing.Count == 0)
                {
                    Run(file, asr, language, new List<ModelFile>());
                    return;
                }
                // 내려받기는 사용자가 여기서 [받기]를 누를 때만 한다
                long mb = Math.Max(1, missing.Sum(f => f.Size) / 1048576);
                ShowPrompt(_makePrompt, "모델 파일 " + missing.Count + "개(" + mb + "MB)가 필요합니다. " + ModelCatalog.Host + "에서 받아 이 PC에 저장합니다. 녹음은 전송하지 않습니다.\n"
                    + "인터넷을 쓸 수 없으면 [모델 폴더 열기]에 직접 넣으세요: " + string.Join(", ", missing.Select(f => f.Name)),
                    ("받기", "ModelDownloadButton", () => Run(file, asr, language, missing)),
                    ("모델 폴더 열기", "ModelFolderButton", OpenModelFolder),
                    ("취소", null, () => { }));
            };
            if (File.Exists(Transcript.SidecarPath(file.Path)))
                ShowPrompt(_makePrompt, "이 녹음에는 이미 자막이 있습니다. 다시 만들면 고친 내용이 새 결과로 바뀝니다(지금 자막은 .bak 파일로 남깁니다).",
                    ("다시 만들기", "RemakeButton", start),
                    ("취소", null, () => { }));
            else
                start();
        }

        private async void Run(RecordingInfo file, AsrModel asr, string language, List<ModelFile> download)
        {
            bool made = false;
            string temp = Path.Combine(Path.GetTempPath(), "folderss-voice-" + Guid.NewGuid().ToString("N") + ".json");
            _cancel = new CancellationTokenSource();
            var token = _cancel.Token;
            SetBusy(true);
            try
            {
                if (download.Count > 0)
                {
                    var watch = Stopwatch.StartNew();
                    long last = -1000;
                    await ModelCatalog.DownloadAsync(SharedHttp.Downloads, ModelFolder, download, (done, total, name) =>
                    {
                        if (watch.ElapsedMilliseconds - last < 200)
                            return;
                        last = watch.ElapsedMilliseconds;
                        ShowProgress("모델 받는 중 " + done / 1048576 + " / " + total / 1048576 + "MB", (double)done / total);
                    }, token);
                }
                string sending = asr.IsApi ? " → " + ApiEndpoint.HostOf(asr.ApiUrl) : "";
                ShowProgress("준비 중", 0);
                await TranscribeJob.RunAsync(TranscribeJob.WorkerPath(_m.PluginDirectory), file.Path, temp, ModelFolder, asr, _countCombo.SelectedIndex, DiarizationSettings.Threshold(Setting), language,
                    (stage, v) => ShowProgress(stage == "diarize" ? "화자 나누는 중" : stage == "recognize" ? "받아쓰는 중" + sending : "녹음 읽는 중",
                        stage == "diarize" ? 0.05 + v * 0.35 : stage == "recognize" ? 0.4 + v * 0.6 : v * 0.05), token);
                var result = Transcript.Load(temp);
                string sidecar = Transcript.SidecarPath(file.Path);
                if (File.Exists(sidecar))
                    File.Copy(sidecar, sidecar + ".bak", true);
                result.Save(sidecar);
                _status("자막을 만들었습니다: " + result.Lines.Count + "줄, 화자 " + result.Speakers.Count + "명 — " + file.Name);
                _filesChanged(null);
                made = true;
            }
            catch (OperationCanceledException)
            {
                _status("자막 만들기를 취소했습니다.");
            }
            catch (HttpRequestException ex)
            {
                _status("모델을 받지 못했습니다(" + ex.Message + "). 인터넷이 막혀 있으면 [자막 만들기] > [모델 폴더 열기]에 파일을 직접 넣으세요.");
            }
            catch (Exception ex)
            {
                _status(ex.Message);
            }
            finally
            {
                try { File.Delete(temp); } catch (Exception) { }
                _cancel.Dispose();
                _cancel = null;
                SetBusy(false);
                // 그사이 다른 파일을 골랐으면 그 파일 화면은 건드리지 않는다
                if (_file != null && string.Equals(_file.Path, file.Path, StringComparison.OrdinalIgnoreCase))
                    SetFile(_file);
                else
                    Rebuild();
                if (made)
                    TranscriptMade?.Invoke();
            }
        }

        /// <summary>진행 표시(어느 스레드에서 불러도 됨).</summary>
        private void ShowProgress(string text, double value)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!Busy)
                    return;
                _busyText.Text = text + " " + (int)(value * 100) + "%";
                _bar.Value = value;
            }));
        }

        private void SetBusy(bool busy)
        {
            _busyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            _busyText.Text = "";
            _bar.Value = 0;
            _makeButton.IsEnabled = !busy && _file != null;
            _asrCombo.IsEnabled = !busy;
            _countCombo.IsEnabled = !busy;
        }

        /// <summary>
        /// 설정을 다시 읽어 화자 수 콤보를 맞춘다(녹음기 화면이 약 2초마다 부른다) — 설정 > 녹음기 > [화자 분리]에서 기본 화자 수를 저장하면
        /// 이 콤보도 따라간다. 자막을 만드는 중에는 건드리지 않는다.
        /// </summary>
        public void RefreshSettings()
        {
            if (Busy)
                return;
            int saved = DiarizationSettings.SpeakerCount(Setting);
            if (_countCombo.SelectedIndex != saved)
                _countCombo.SelectedIndex = saved;
        }

        /// <summary>화면이 닫힐 때: 돌고 있는 작업을 멈춘다.</summary>
        public void Shutdown()
        {
            _cancel?.Cancel();
        }

        private void OpenModelFolder()
        {
            try
            {
                Directory.CreateDirectory(ModelFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + ModelFolder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _status("모델 폴더를 열지 못했습니다: " + ex.Message);
            }
        }

        // ───────────────────────── 공통 ─────────────────────────

        /// <summary>패널 안 확인 줄: 문구 + 버튼들. 버튼을 누르면 줄을 지우고 동작을 실행한다.</summary>
        private static void ShowPrompt(StackPanel target, string text, params (string Label, string Id, Action Run)[] choices)
        {
            target.Children.Clear();
            var box = new StackPanel();
            box.Children.Add(UiKit.Id(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) }, "TranscriptPromptText"));
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var choice in choices)
            {
                var c = choice;
                var button = UiKit.SmallButton(c.Label, null);
                if (c.Id != null)
                    AutomationProperties.SetAutomationId(button, c.Id);
                button.Click += (s, e) =>
                {
                    target.Children.Clear();
                    c.Run();
                };
                row.Children.Add(button);
            }
            box.Children.Add(row);
            var border = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(8, 6, 8, 6), Child = box };
            border.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            target.Children.Add(border);
        }

        private string Setting(string key)
        {
            try { return _m.GetSetting(key); }
            catch (Exception) { return null; }
        }

        private void Save(string key, string value)
        {
            try { _m.SetSetting(key, value); }
            catch (Exception ex) { _status("설정을 저장하지 못했습니다: " + ex.Message); }
        }

        private static string Format(double seconds)
        {
            int total = (int)Math.Floor(Math.Max(0, seconds));
            return total >= 3600
                ? (total / 3600).ToString("00") + ":" + (total / 60 % 60).ToString("00") + ":" + (total % 60).ToString("00")
                : (total / 60).ToString("00") + ":" + (total % 60).ToString("00");
        }
    }
}
