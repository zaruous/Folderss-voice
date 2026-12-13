using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FolderssVoice
{
    /// <summary>
    /// 테마 색을 따르는 작은 확인 창. Enter = 포커스된 버튼, Esc = 취소. 기본은 확인 버튼에 처음 포커스(휴지통처럼 되살릴 수 있는 작업용).
    /// </summary>
    internal sealed class ConfirmDialog : Window
    {
        private ConfirmDialog(string caption, string message, string detail, string okText, bool focusCancel)
        {
            Title = caption;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            MinWidth = 340;
            MaxWidth = 520;
            SetResourceReference(BackgroundProperty, "WindowBackground");
            SetResourceReference(ForegroundProperty, "PrimaryText");

            var root = new StackPanel { Margin = new Thickness(18, 16, 18, 14) };
            var head = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, FontSize = 13 };
            head.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(head, "ConfirmMessage");
            root.Children.Add(head);
            if (!string.IsNullOrEmpty(detail))
            {
                var sub = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
                sub.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
                root.Children.Add(sub);
            }
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var ok = new Button { Content = okText, MinWidth = 90, Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0), IsDefault = !focusCancel };
            AutomationProperties.SetAutomationId(ok, "ConfirmOk");
            ok.Click += (s, e) => { DialogResult = true; };
            var cancel = new Button { Content = "취소", MinWidth = 70, Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, IsCancel = true };
            AutomationProperties.SetAutomationId(cancel, "ConfirmCancel");
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);
            Content = root;
            Loaded += (s, e) => { if (focusCancel) cancel.Focus(); else ok.Focus(); };
        }

        /// <summary>확인을 누르면 true. <paramref name="focusCancel"/>면 처음 포커스가 [취소](Enter가 취소) — 한 번에 많이 바뀌는 작업용.</summary>
        public static bool Show(Window owner, string caption, string message, string detail, string okText, bool focusCancel = false)
        {
            var d = new ConfirmDialog(caption, message, detail, okText, focusCancel);
            if (owner != null && owner.IsVisible)
            {
                d.Owner = owner;
                // 플러그인 창은 테마 사전을 창 자원에 둘 수 있다 — 확인 창도 같은 색을 쓰게 물려준다
                d.Resources.MergedDictionaries.Add(owner.Resources);
            }
            return d.ShowDialog() == true;
        }
    }
}
