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
    /// <summary>녹음기 — 마이크 쪽: Windows 마이크 볼륨·자동 맞춤·마이크 상태(게이지).</summary>
    internal sealed partial class RecorderView
    {
        // ───────────────────────── 마이크 볼륨·자동 맞춤 ─────────────────────────

        /// <summary>PC 소리 입력: 출력 장치 볼륨은 건드리지 않는다.</summary>
        private void OpenMicVolumeNone()
        {
            CloseMicVolume();
            ShowMicVolume();
        }

        private void OpenMicVolume()
        {
            if (SelectedIsLoopback)
            {
                OpenMicVolumeNone();
                return;
            }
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
            _healthOverall = UiKit.Id(new TextBlock { TextWrapping = TextWrapping.Wrap, Padding = new Thickness(8, 3, 8, 3), Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Background = Brushes.Gray }, "MicHealthOverall");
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
            g.Value = UiKit.Id(new TextBlock { FontFamily = Mono, FontSize = 11, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) }, id);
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
    }
}
