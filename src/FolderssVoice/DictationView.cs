using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 받아쓰기 탭: 큰 글 칸 하나와 [🎤 Win+H 음성 입력]. 글은 Windows 음성 입력(Win+H)이 글 칸에 직접 넣는다.
    /// 플러그인 자체 받아쓰기 엔진(이 PC·서버·Windows 음성 인식)은 음성 관리자의 실시간 자막으로 옮겼다(<see cref="LiveCaptionPanel"/>).
    /// 글 칸은 직접 고칠 수 있고, 쓰는 동안 플러그인 데이터 폴더에 자동 저장하며 다시 열면 이어진다.
    /// </summary>
    internal sealed class DictationView : Grid
    {
        private readonly IPluginManager _m;
        private readonly DispatcherTimer _autosave;

        private Button _voiceTypingButton;
        private TextBlock _status;
        private TextBox _text;

        public DictationView(IPluginManager manager)
        {
            _m = manager;
            SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "PrimaryText");
            Build();
            _autosave = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _autosave.Tick += (s, e) => { _autosave.Stop(); SaveDraft(); };
            LoadDraft();
            Unloaded += (s, e) =>
            {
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
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _voiceTypingButton = Id(new Button { Content = "🎤 Win+H 음성 입력", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 12, 0),
                ToolTip = "Windows 음성 입력(Win+H)을 글 칸 끝에서 켭니다. Windows 기능이라 음성이 Microsoft로 갑니다.\n" +
                          "몇 초 조용하거나 다른 창으로 포커스가 옮겨지면 Windows가 끄므로 다시 누르세요. 이미 켜져 있을 때 누르면 꺼집니다." }, "DictationVoiceTyping");
            _voiceTypingButton.Click += (s, e) => StartVoiceTyping();
            DockPanel.SetDock(_voiceTypingButton, Dock.Left);
            top.Children.Add(_voiceTypingButton);
            _status = Id(new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Text = "포커스가 바뀌어도 끊기지 않는 받아쓰기는 음성 관리자의 '실시간 자막'을 쓰세요." }, "DictationStatus");
            _status.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            top.Children.Add(_status);
            SetRow(top, 0);
            Children.Add(top);

            _text = Id(new TextBox { AcceptsReturn = true, AcceptsTab = false, TextWrapping = TextWrapping.Wrap, FontSize = 15, Padding = new Thickness(6),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "DictationText");
            _text.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _text.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            _text.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            _text.SetResourceReference(TextBox.CaretBrushProperty, "PrimaryText");
            _text.TextChanged += (s, e) => { _autosave.Stop(); _autosave.Start(); };
            SetRow(_text, 1);
            Children.Add(_text);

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
            var hint = new TextBlock { Text = "글 칸은 직접 고칠 수 있고, 자동으로 임시 저장됩니다.", FontSize = 11, Margin = new Thickness(10, 0, 0, 0),
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            bottom.Children.Add(hint);
            SetRow(bottom, 2);
            Children.Add(bottom);
        }

        private static T Id<T>(T element, string id) where T : DependencyObject
        {
            AutomationProperties.SetAutomationId(element, id);
            return element;
        }

        private static Button SmallButton(string text)
        {
            return new Button { Content = text, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0) };
        }

        /// <summary>
        /// Win+H: 글 칸 끝에 커서를 두고 Windows 음성 입력을 켠다. 글은 Windows가 커서 자리에 직접 넣는다(자동 저장은 TextChanged로 그대로 됨).
        /// </summary>
        private void StartVoiceTyping()
        {
            _text.Focus();
            _text.CaretIndex = _text.Text.Length;
            _text.ScrollToEnd();
            // 포커스가 실제로 글 칸에 옮겨진 뒤 보낸다(버튼 클릭 처리 중에 보내면 버튼이 포커스를 갖고 있을 수 있음)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                bool sent;
                try { sent = VoiceTyping.Toggle(); }
                catch (Exception ex) { SetStatus("Win+H를 보내지 못했습니다: " + ex.Message); return; }
                SetStatus(sent
                    ? "Windows 음성 입력을 켰습니다. 조용하거나 다른 창을 누르면 Windows가 끄므로 그때 다시 누르세요(글 칸에서 직접 Win+H를 눌러도 됩니다)."
                    : "Win+H를 보내지 못했습니다(다른 프로그램이 키 입력을 막음). 글 칸을 누르고 직접 Win+H를 눌러 보세요.");
            }));
        }

        // ───────────────────────── 저장·복사 ─────────────────────────

        private void LoadDraft()
        {
            try
            {
                if (File.Exists(DraftPath))
                    _text.Text = File.ReadAllText(DraftPath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                SetStatus("임시 저장한 글을 읽지 못했습니다: " + ex.Message);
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
                SetStatus("임시 저장하지 못했습니다: " + ex.Message);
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
                SetStatus("저장했습니다: " + dialog.FileName);
            }
            catch (Exception ex)
            {
                SetStatus("저장하지 못했습니다: " + ex.Message);
            }
        }

        private void Copy()
        {
            if (_text.Text.Length == 0)
                return;
            try
            {
                Clipboard.SetText(_text.Text);
                SetStatus("받아쓴 글을 복사했습니다.");
            }
            catch (Exception ex)
            {
                SetStatus("클립보드에 복사하지 못했습니다(다른 프로그램이 사용 중일 수 있음): " + ex.Message);
            }
        }

        private void SetStatus(string text)
        {
            _status.Text = text ?? "";
        }

        private string Setting(string key)
        {
            try { return _m.GetSetting(key); }
            catch (Exception) { return null; }
        }
    }
}
