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
    /// <summary>녹음기 — 오른쪽 녹음 파일: 목록·재생·볼륨 재기/맞추기·키·우클릭 메뉴·이름 바꾸기·휴지통·복구. 파일 작업 자체는 <see cref="Core.RecordingFileOps"/>.</summary>
    internal sealed partial class RecorderView
    {
        private FrameworkElement BuildFileActions()
        {
            var panel = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
            var player = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _playButton = UiKit.Id(UiKit.SmallButton("▶", "재생 / 일시정지 (파일 더블클릭)"), "PlayButton");
            _playButton.MinWidth = 32;
            _playButton.Click += (s, e) => TogglePlay();
            DockPanel.SetDock(_playButton, Dock.Left);
            player.Children.Add(_playButton);
            _playTime = UiKit.Id(new TextBlock { FontFamily = Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Text = "00:00 / 00:00" }, "PlayTime");
            _playTime.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            DockPanel.SetDock(_playTime, Dock.Right);
            player.Children.Add(_playTime);
            _seek = UiKit.Id(new Slider { Minimum = 0, Maximum = 1, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true }, "SeekSlider");
            _seek.ValueChanged += (s, e) => OnSeek();
            player.Children.Add(_seek);
            panel.Children.Add(player);

            var buttons = new WrapPanel();
            _renameButton = UiKit.Id(UiKit.SmallButton("이름 변경", "목록에서 바로 이름을 바꿉니다 (F2)"), "RenameButton");
            _renameButton.Click += (s, e) => BeginRename();
            _repairButton = UiKit.Id(UiKit.SmallButton("복구", "쓰는 도중 종료된 파일의 헤더 길이를 고칩니다"), "RepairButton");
            _repairButton.Click += (s, e) => RepairSelected();
            _deleteButton = UiKit.Id(UiKit.SmallButton("삭제", "휴지통으로 옮깁니다 (Del)"), "DeleteButton");
            _deleteButton.Click += (s, e) => DeleteSelected();
            _normalizeButton = UiKit.Id(UiKit.SmallButton("볼륨 맞추기", "말소리가 알맞은 크기(약 -20 dB)가 되게 이 녹음의 볼륨을 키우거나 줄입니다.\n원본은 휴지통에 '(볼륨 맞추기 전)'으로 남습니다. 자막 시각은 그대로입니다."), "NormalizeButton");
            _normalizeButton.Click += (s, e) => NormalizeSelected();
            buttons.Children.Add(_renameButton);
            buttons.Children.Add(_normalizeButton);
            buttons.Children.Add(_repairButton);
            buttons.Children.Add(_deleteButton);
            _fileLevelText = UiKit.Id(new TextBlock { FontSize = 11, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap }, "FileLevelText");
            _fileLevelText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            panel.Children.Add(_fileLevelText);
            panel.Children.Add(buttons);

            return panel;
        }

        private System.Threading.CancellationTokenSource _measureCancel;

        /// <summary>고른 녹음의 크기를 백그라운드에서 재서 보인다. 다른 파일을 고르면 앞의 측정은 취소.</summary>
        private async void MeasureSelected()
        {
            _measureCancel?.Cancel();
            _fileLevelText.Text = "";
            var f = SelectedFile;
            if (f == null || !f.Valid || f.NeedsRepair || f.ActualDataBytes <= 0)
                return;
            var cancel = _measureCancel = new System.Threading.CancellationTokenSource();
            _fileLevelText.Text = "볼륨: 재는 중…";
            try
            {
                string path = f.Path;
                var l = await System.Threading.Tasks.Task.Run(() => RecordingFileOps.MeasureLevel(path, cancel.Token), cancel.Token);
                if (cancel.IsCancellationRequested)
                    return;
                string judge = l.SpeechDb < -35 ? " — 작음, [볼륨 맞추기] 권장" : l.SpeechDb > -10 ? " — 큼" : " — 알맞음";
                _fileLevelText.Text = "볼륨: 말소리 " + l.SpeechDb.ToString("0") + " dB · 최고 " + l.PeakDb.ToString("0") + " dB" + judge;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                if (!cancel.IsCancellationRequested)
                    _fileLevelText.Text = "볼륨: 읽지 못함";
            }
        }

        /// <summary>고른 녹음의 볼륨 맞추기(<see cref="RecordingFileOps.Normalize"/>): 원본은 휴지통에 '(볼륨 맞추기 전)'으로.</summary>
        private async void NormalizeSelected()
        {
            var f = SelectedFile;
            if (f == null || IsRecordingFile(f))
                return;
            string path = f.Path;
            StopPlayback();
            _normalizeButton.IsEnabled = false;
            SetStatus("볼륨을 맞추는 중…");
            try
            {
                double? gain = await System.Threading.Tasks.Task.Run(() => RecordingFileOps.Normalize(path, backup => RecycleBin.Send(backup)));
                SetStatus(gain == null ? "이미 알맞은 크기입니다 — 바꾸지 않았습니다."
                    : "볼륨을 " + (gain.Value > 0 ? "+" : "") + gain.Value.ToString("0.0") + " dB 맞췄습니다. 원본은 휴지통에 '" + RecordingFileOps.BeforeNormalizeSuffix.Trim() + "'으로 있습니다.");
            }
            catch (Exception ex)
            {
                SetStatus("볼륨을 맞추지 못했습니다: " + ex.Message);
            }
            RefreshFiles(path);         // 고른 파일이 다시 골라지며 크기를 새로 잰다
            UpdateFileButtons();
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
                var item = UiKit.Id(new MenuItem { Header = header, InputGestureText = gesture }, id);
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
            var box = UiKit.Id(new TextBox { Text = f.Name, Margin = new Thickness(-2, -1, 0, -1), Padding = new Thickness(1, 0, 1, 0) }, "RenameBox");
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

        /// <summary>녹음과 동반 파일의 이름을 함께 바꾼다(<see cref="RecordingFileOps.Rename"/>). 문제가 있으면 그 설명, 성공·그대로면 null.</summary>
        private string RenameFile(RecordingInfo f, string newName)
        {
            StopPlayback();
            string target;
            try
            {
                string problem = RecordingFileOps.Rename(_folder, f.Path, newName, out target);
                if (problem != null)
                    return problem;
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() => RefreshFiles()));       // 일부만 옮겨졌을 수 있다 — 목록을 실제 상태로
                return "이름을 바꾸지 못했습니다: " + ex.Message;
            }
            if (target == f.Path)
                return null;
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
            var targets = files.Select(f => RecordingFileOps.RecycleTargets(f.Path)).ToList();
            int extra = targets.Sum(t => t.Count - 1);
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
                RecycleBin.Send(targets.SelectMany(t => t).ToArray());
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
    }
}
