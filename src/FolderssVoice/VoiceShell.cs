using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Folderss.Plugins;

namespace FolderssVoice
{
    /// <summary>
    /// 플러그인 화면의 틀: 위쪽 전환 버튼 `음성 관리자 | 받아쓰기`, 아래에 두 화면. 항상 음성 관리자로 연다.
    /// 두 화면은 함께 살아 있고 보이지 않는 쪽은 접는다 — 각 화면은 IsVisible로 마이크를 열고 닫으므로(모니터링·받아쓰기),
    /// 전환하면 가려진 쪽 마이크가 저절로 닫힌다(녹음 중이던 녹음은 계속).
    /// Folderss 계약상 플러그인 하나는 화면 하나라, 퍼스펙티브를 둘로 나누지 않고 이 안에서 전환한다.
    /// </summary>
    internal sealed class VoiceShell : DockPanel
    {
        private readonly RecorderView _recorder;
        private readonly DictationView _dictation;

        public VoiceShell(IPluginManager manager)
        {
            LastChildFill = true;
            SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "PrimaryText");

            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 8, 12, 0) };
            string group = "shell-" + GetHashCode();
            var recorderTab = Tab("음성 관리자", "ShellRecorderTab", group, true);
            var dictationTab = Tab("받아쓰기", "ShellDictationTab", group, false);
            bar.Children.Add(recorderTab);
            bar.Children.Add(dictationTab);
            SetDock(bar, Dock.Top);
            Children.Add(bar);

            var rule = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 0) };
            rule.SetResourceReference(Border.BackgroundProperty, "BorderBrush");
            SetDock(rule, Dock.Top);
            Children.Add(rule);

            var body = new Grid();
            _recorder = new RecorderView(manager);
            _dictation = new DictationView(manager) { Visibility = Visibility.Collapsed };
            body.Children.Add(_recorder);
            body.Children.Add(_dictation);
            Children.Add(body);

            recorderTab.Checked += (s, e) => Show(false);
            dictationTab.Checked += (s, e) => Show(true);
        }

        private void Show(bool dictation)
        {
            // 먼저 숨기고 나서 보인다 — 두 화면이 동시에 마이크를 여는 순간이 없게
            if (dictation)
            {
                _recorder.Visibility = Visibility.Collapsed;
                _dictation.Visibility = Visibility.Visible;
            }
            else
            {
                _dictation.Visibility = Visibility.Collapsed;
                _recorder.Visibility = Visibility.Visible;
            }
        }

        private static RadioButton Tab(string text, string id, string group, bool on)
        {
            var b = new RadioButton { Content = text, GroupName = group, IsChecked = on, Margin = new Thickness(0, 0, 16, 0), FontWeight = FontWeights.SemiBold };
            b.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(b, id);
            return b;
        }
    }
}
