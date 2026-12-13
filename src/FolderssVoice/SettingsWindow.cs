using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Folderss.Plugins;

namespace FolderssVoice
{
    /// <summary>
    /// 녹음기 설정 탭(<see cref="ApiSettingsPage"/>)을 작은 창으로 띄운다. 플러그인 계약에는 Folderss 설정 창을 여는 API가 없어서,
    /// 실시간 자막이 멈춘 사유 옆 [설정 열기]가 이것을 쓴다. 저장은 Folderss 설정 창과 같은 <see cref="IPluginSettingsPage.Save"/>.
    /// </summary>
    internal static class SettingsWindow
    {
        private static Window _open;

        public static void Show(IPluginManager manager, Window owner, Action saved)
        {
            if (_open != null && _open.IsLoaded)
            {
                _open.Activate();
                return;
            }
            var page = new ApiSettingsPage(manager);
            var w = new Window { Width = 620, Height = 720, Title = "녹음기 설정", WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
            if (owner != null && owner.IsVisible)
            {
                w.Owner = owner;
                w.Resources.MergedDictionaries.Add(owner.Resources);      // 플러그인 창이 테마를 창 자원에 둔 경우에도 같은 색
            }
            w.SetResourceReference(Control.BackgroundProperty, "PanelBackground");
            var root = new DockPanel();
            var bar = new DockPanel { Margin = new Thickness(16, 8, 16, 12) };
            var save = new Button { Content = "저장", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, MinWidth = 72, Margin = new Thickness(0), IsDefault = true };
            AutomationProperties.SetAutomationId(save, "SettingsWindowSave");
            var close = new Button { Content = "닫기", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, MinWidth = 72, Margin = new Thickness(6, 0, 0, 0), IsCancel = true };
            var result = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
            result.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            save.Click += (o, e) =>
            {
                try
                {
                    page.Save();
                    result.Text = "저장했습니다.";
                    saved?.Invoke();
                }
                catch (Exception ex)
                {
                    result.Text = "저장하지 못했습니다: " + ex.Message;
                }
            };
            close.Click += (o, e) => w.Close();
            DockPanel.SetDock(save, Dock.Left);
            DockPanel.SetDock(close, Dock.Left);
            bar.Children.Add(save);
            bar.Children.Add(close);
            bar.Children.Add(result);
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(new ScrollViewer { Content = page.CreateView(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            w.Content = root;
            w.Closed += (o, e) => { if (_open == w) _open = null; };
            _open = w;
            w.Show();
        }
    }
}
