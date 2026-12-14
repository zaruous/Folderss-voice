using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using FolderssVoice.Core;
using FolderssVoice.Platform;

namespace FolderssVoice
{
    /// <summary>
    /// 설정 > 녹음기 > [설치] 탭: 이 PC 모델(설치 상태·사양 판정·[성능 측정]·[받기])과 "이 PC 서버 (Docker/Podman · GPU)"(Speaches).
    /// 판정 기준은 <see cref="SpecCheck"/>, 측정은 작업 프로세스 <c>bench</c>(<see cref="BenchmarkJob"/>), docker·podman은 <see cref="DockerCli"/>.
    /// </summary>
    internal sealed partial class ApiSettingsPage
    {
        /// <summary>설치 목록 한 줄: 모델 한 벌(파일 여러 개일 수 있음).</summary>
        private sealed class InstallItem
        {
            public string Name, Use, UseTip;
            public ModelFile[] Files;
            public ModelNeed Need;
            public Ellipse Dot;
            public TextBlock State, Fit;
            public Ellipse FitDot;
            public Button Button, Delete;
        }

        private readonly List<InstallItem> _installItems = new List<InstallItem>();
        private TextBlock _installSummary, _installResult, _installPc;
        private Button _benchButton;
        private CancellationTokenSource _benchmarking;
        private PcSpec _pcSpec;

        private void BuildInstall(Panel panel)
        {
            _installItems.Clear();      // 설정 창을 다시 열면 같은 페이지 객체로 화면을 새로 만든다
            var title = new TextBlock { Text = "모델 설치", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            _installPc = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            _installPc.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_installPc, "InstallPcSpec");
            panel.Children.Add(_installPc);
            const string offlineTip = "인터넷이 막힌 PC는 [모델 폴더 열기]로 다른 PC에서 받은 파일을 넣으세요(파일 이름이 같아야 함).";
            panel.Children.Add(Note("[받기]는 huggingface.co에서 받습니다(소리는 보내지 않음).", offlineTip));
            _installSummary = new TextBlock { Margin = new Thickness(0, 10, 0, 4), FontWeight = FontWeights.SemiBold };
            _installSummary.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_installSummary, "InstallSummary");
            panel.Children.Add(_installSummary);

            var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });                     // 상태
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });   // 이름·용도
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                          // 크기
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });                     // 판정
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                          // 받기·삭제
            var items = new[]
            {
                new InstallItem { Name = "한국어 스트리밍 Zipformer", Use = "실시간 자막 — 이 PC 엔진(1단계)", Files = ModelCatalog.KoreanStreaming, Need = SpecCheck.Zipformer },
                new InstallItem { Name = "Whisper small (OpenAI)", Use = "실시간 보정 · 자막 만들기 기본", Files = ModelCatalog.WhisperSmall.Files.ToArray(), Need = SpecCheck.WhisperSmall },
                new InstallItem { Name = "Whisper large-v3 (OpenAI)", Use = "자막 만들기 — 가장 정확, CPU라 느림", UseTip = "GPU로 빠르게 돌리려면 아래 'Docker · GPU' 서버를 쓰세요.", Files = ModelCatalog.WhisperLargeV3.Files.ToArray(), Need = SpecCheck.WhisperLarge },
                new InstallItem { Name = "화자 나누기 (pyannote · ERes2NetV2)", Use = "자막 만들기 — 누가 말했는지 구분", Files = new[] { ModelCatalog.Segmentation, ModelCatalog.Embedding }, Need = SpecCheck.Speakers },
            };
            int row = 0;
            foreach (var it in items)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var state = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 8, 6) };
                it.Dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                it.State = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                it.State.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
                AutomationProperties.SetAutomationId(it.State, "InstallState" + row);
                state.Children.Add(it.Dot);
                state.Children.Add(it.State);
                Place(grid, state, row, 0);

                var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 8, 6) };
                var n = new TextBlock { Text = it.Name, TextWrapping = TextWrapping.Wrap };
                n.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
                name.Children.Add(n);
                name.Children.Add(Note(it.Use, it.UseTip));
                Place(grid, name, row, 1);

                long bytes = it.Files.Sum(f => f.Size);
                var size = new TextBlock { Text = SpecCheck.Size(bytes), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                size.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
                Place(grid, size, row, 2);

                // 판정 칸: 색 점 + 글(글은 테마 색 — 어두운 테마에서도 읽히게) + 툴팁(이유·기준·측정값)
                var fitBox = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), Background = Brushes.Transparent };
                it.FitDot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
                it.Fit = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
                it.Fit.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
                AutomationProperties.SetAutomationId(it.Fit, "InstallFit" + row);
                ToolTipService.SetShowDuration(fitBox, 60000);
                fitBox.Children.Add(it.FitDot);
                fitBox.Children.Add(it.Fit);
                Place(grid, fitBox, row, 3);

                var item = it;
                it.Button = new Button { Content = "받기", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetAutomationId(it.Button, "InstallDownload" + row);
                ToolTipService.SetShowOnDisabled(it.Button, true);
                it.Button.Click += (o, e) => DownloadClick(item.Button, item.State, () => ModelCatalog.Missing(LiveCaptionSettings.ModelFolder(_m), item.Files));
                // 삭제: 받은 파일(받다 만 .part 포함)을 휴지통으로. 두 버튼 자리는 늘 같게(Hidden) — 행마다 버튼 위치가 흔들리지 않게
                it.Delete = new Button { Content = "삭제", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "이 모델 파일을 휴지통으로 옮깁니다(다시 [받기]로 설치)." };
                AutomationProperties.SetAutomationId(it.Delete, "InstallDelete" + row);
                it.Delete.Click += (o, e) => DeleteModel(item);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                actions.Children.Add(it.Button);
                actions.Children.Add(it.Delete);
                Place(grid, actions, row, 4);
                _installItems.Add(it);
                row++;
            }
            panel.Children.Add(grid);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var open = new Button { Content = "모델 폴더 열기", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0), ToolTip = offlineTip };
            var refresh = new Button { Content = "새로 고침", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0), ToolTip = "모델 폴더에 직접 넣은 파일과 이 PC 사양(여유 메모리·디스크)을 다시 확인합니다." };
            _benchButton = new Button { Content = "성능 측정", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight,
                ToolTip = BenchTip };
            AutomationProperties.SetAutomationId(open, "InstallOpenFolder");
            AutomationProperties.SetAutomationId(refresh, "InstallRefresh");
            AutomationProperties.SetAutomationId(_benchButton, "InstallBenchmark");
            open.Click += (o, e) => OpenModelFolder(_installResult);
            refresh.Click += (o, e) => UpdateInstallList();
            _benchButton.Click += (o, e) => { if (_benchmarking == null) RunBenchmark(); else _benchmarking.Cancel(); };
            buttons.Children.Add(open);
            buttons.Children.Add(refresh);
            buttons.Children.Add(_benchButton);
            panel.Children.Add(buttons);
            _installResult = Note("");
            _installResult.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_installResult, "InstallResult");
            panel.Children.Add(_installResult);
            panel.Children.Add(Note("판정은 추정입니다 — 판정 칸에 마우스를 올리면 이유·기준이 보입니다.",
                "측정값이 없으면 사양(코어·여유 메모리)으로 추정하고, [성능 측정]을 하면 실제 속도로 판정합니다."));

            BuildDockerServer(panel);
            panel.Children.Add(Note("외부 서버 모델(예: Groq)은 설치하지 않고 [외부 서버] 탭에서 등록합니다.",
                "서버에서 돌아 이 PC에 설치하지 않습니다. 받아쓰기 작업 프로세스는 플러그인에 들어 있어 따로 설치하지 않습니다."));
            UpdateInstallList();
        }

        private const string BenchTip = "설치된 모델을 차례로 돌려 처리 속도(RTF)·올리는 시간·최대 메모리를 잽니다(모델마다 수 초~수십 초). 결과는 판정에 쓰입니다.\n"
            + "코드로 만든 10초 의사 음성으로 재므로 인식 정확도는 재지 않습니다.";

        private static void Place(Grid grid, UIElement e, int row, int column)
        {
            Grid.SetRow(e, row);
            Grid.SetColumn(e, column);
            grid.Children.Add(e);
        }

        private static Brush FitBrush(Fit fit)
        {
            switch (fit)
            {
                case Fit.Good: return Brushes.SeaGreen;
                case Fit.Caution: return Brushes.DarkOrange;
                case Fit.Poor: return Brushes.IndianRed;
                default: return Brushes.Gray;
            }
        }

        /// <summary>사양 읽기 — 실패해도 모름으로(탭이 깨지지 않게).</summary>
        private PcSpec ReadSpec()
        {
            try { return SystemSpec.Read(LiveCaptionSettings.ModelFolder(_m)); }
            catch (Exception) { return new PcSpec(); }
        }

        private BenchResult StoredBench(ModelNeed need)
        {
            try { return BenchResult.Parse(_m.GetSetting(SpecCheck.BenchKey(need))); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 줄마다 설치됨(초록 점) / 일부만 / 설치 안 됨(주황 점), 판정, [받기]. 받는 중이면 그 줄의 상태·버튼은 진행률을 쓰므로 건드리지 않는다.
        /// 디스크가 모자라면 [받기]를 막고 툴팁에 이유.
        /// </summary>
        /// <summary>이 모델의 파일 중 폴더에 있는 것(받다 만 .part 포함).</summary>
        private static List<string> ModelFiles(string folder, InstallItem it)
        {
            var found = new List<string>();
            foreach (var f in it.Files)
                foreach (var path in new[] { System.IO.Path.Combine(folder, f.Name), System.IO.Path.Combine(folder, f.Name) + ".part" })
                    if (System.IO.File.Exists(path))
                        found.Add(path);
            return found;
        }

        /// <summary>모델 파일을 확인 후 휴지통으로 옮긴다. 실시간 자막·자막 만들기가 쓰고 있으면 옮기지 못하고 이유를 보인다.</summary>
        private void DeleteModel(InstallItem it)
        {
            string folder = LiveCaptionSettings.ModelFolder(_m);
            var files = ModelFiles(folder, it);
            if (files.Count == 0)
            {
                UpdateInstallList();
                return;
            }
            long bytes = files.Sum(f => new System.IO.FileInfo(f).Length);
            if (!ConfirmDialog.Show(Window.GetWindow(it.Delete), "모델 삭제", it.Name + " 파일 " + files.Count + "개(" + SpecCheck.Size(bytes) + ")를 휴지통으로 옮길까요?",
                    "다시 쓰려면 [받기]로 설치합니다. 휴지통을 비우기 전까지 디스크 공간은 그대로입니다.", "삭제", focusCancel: true))
                return;
            try
            {
                RecycleBin.Send(files.ToArray());
                _installResult.Text = it.Name + ": 휴지통으로 옮겼습니다.";
                _installResult.ToolTip = null;
            }
            catch (Exception ex)
            {
                _installResult.Text = it.Name + ": 삭제하지 못했습니다 — 실시간 자막·자막 만들기가 쓰고 있으면 끄고 다시 하세요.";
                _installResult.ToolTip = ex.Message;
            }
            UpdateInstallList();
        }

        private void UpdateInstallList()
        {
            if (_installSummary == null)
                return;
            _pcSpec = ReadSpec();
            _installPc.Text = SpecCheck.Summary(_pcSpec, shortNames: true);
            _installPc.ToolTip = SpecCheck.Summary(_pcSpec);
            string folder = LiveCaptionSettings.ModelFolder(_m);
            int installed = 0;
            foreach (var it in _installItems)
            {
                var missingFiles = ModelCatalog.Missing(folder, it.Files);
                int missing = missingFiles.Count;
                bool ok = missing == 0;
                if (ok)
                    installed++;
                var verdict = SpecCheck.Judge(it.Need, _pcSpec, StoredBench(it.Need), missingFiles.Sum(f => f.Size));
                it.Fit.Text = verdict.Short;
                it.FitDot.Fill = FitBrush(verdict.Level);
                it.Fit.ToolTip = verdict.Reason;
                ((FrameworkElement)it.Fit.Parent).ToolTip = verdict.Reason;
                if (_downloading != null && _activeDownload == it.Button)
                    continue;
                it.State.Text = ok ? "설치됨" : missing == it.Files.Length ? "설치 안 됨" : "일부만 (" + (it.Files.Length - missing) + "/" + it.Files.Length + ")";
                it.Dot.Fill = ok ? Brushes.SeaGreen : Brushes.DarkOrange;
                it.Button.Visibility = ok ? Visibility.Hidden : Visibility.Visible;
                it.Button.IsEnabled = !verdict.BlockDownload && _downloading == null && _benchmarking == null;
                it.Button.ToolTip = verdict.BlockDownload ? verdict.Reason : null;
                it.Delete.Visibility = ModelFiles(folder, it).Count > 0 ? Visibility.Visible : Visibility.Hidden;
                it.Delete.IsEnabled = _downloading == null && _benchmarking == null;
            }
            _installSummary.Text = "설치됨 " + installed + " / " + _installItems.Count;
            if (_benchButton != null && _benchmarking == null)
                _benchButton.IsEnabled = _downloading == null;
            UpdateServerGpu();
        }

        /// <summary>[성능 측정]: 설치된 모델만 차례로. 결과는 <c>bench.&lt;모델&gt;</c>에 저장(설정 창 [저장]과 상관없이 바로).</summary>
        private async void RunBenchmark()
        {
            string folder = LiveCaptionSettings.ModelFolder(_m);
            var targets = _installItems.Where(it => ModelCatalog.Missing(folder, it.Files).Count == 0).ToList();
            if (targets.Count == 0)
            {
                _installResult.Text = "설치된 모델이 없어 측정할 것이 없습니다.";
                _installResult.ToolTip = null;
                return;
            }
            var cts = _benchmarking = new CancellationTokenSource();
            _benchButton.Content = "측정 취소";
            foreach (var b in DownloadButtons())
                b.IsEnabled = false;
            var done = new List<string>();
            var skipped = _installItems.Except(targets).Select(it => it.Need.Name).ToList();
            _installResult.ToolTip = null;
            try
            {
                string exe = TranscribeJob.WorkerPath(_m.PluginDirectory);
                for (int i = 0; i < targets.Count; i++)
                {
                    var it = targets[i];
                    string head = "측정 중 " + (i + 1) + "/" + targets.Count + ": " + it.Need.Name;
                    _installResult.Text = head + "…";
                    var result = await BenchmarkJob.RunAsync(exe, it.Need, folder, v => _installResult.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_benchmarking == cts)
                            _installResult.Text = head + " " + (int)(v * 100) + "%";
                    })), cts.Token);
                    _m.SetSetting(SpecCheck.BenchKey(it.Need), result.Format());
                    done.Add(it.Need.Name + " RTF " + result.Rtf.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                    UpdateInstallList();
                }
                _installResult.Text = "측정 끝: " + done.Count + "개 — 판정 칸에 반영했습니다" + (skipped.Count > 0 ? "(설치 안 된 " + skipped.Count + "개 건너뜀)" : "") + ".";
                Tip(_installResult, string.Join("\n", done) + (skipped.Count > 0 ? "\n건너뜀: " + string.Join(", ", skipped) : ""));
            }
            catch (OperationCanceledException)
            {
                _installResult.Text = "성능 측정을 취소했습니다" + (done.Count > 0 ? "(" + done.Count + "개 끝남)" : "") + ".";
                _installResult.ToolTip = done.Count > 0 ? string.Join("\n", done) : null;
            }
            catch (Exception ex)
            {
                _installResult.Text = "성능 측정 실패: " + ex.Message;
                _installResult.ToolTip = done.Count > 0 ? "끝난 것:\n" + string.Join("\n", done) : null;
            }
            finally
            {
                _benchmarking = null;
                _benchButton.Content = "성능 측정";
                foreach (var b in DownloadButtons())
                    b.IsEnabled = true;
                UpdateInstallList();
            }
        }

        // ───────────── 이 PC 서버 (Docker/Podman · GPU) ─────────────

        private TextBlock _dockerState, _serverGpu, _dockerResult;
        private Ellipse _serverGpuDot;
        private Button _dockerStart, _dockerStop, _dockerRegister, _dockerCheck;
        private ComboBox _serverPrecision;
        private SpeachesPrecision SelectedPrecision { get { return (_serverPrecision?.SelectedItem as ComboBoxItem)?.Tag is SpeachesPrecision p ? p : SpeachesPrecision.Float16; } }
        private CancellationTokenSource _dockerWork, _dockerChecking;
        private SpeachesStatus _dockerStatus;
        /// <summary>127.0.0.1의 컨테이너에만 묻는다 — 회사 프록시로 새지 않게 프록시를 쓰지 않는다.</summary>
        private static readonly HttpClient DockerHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        /// <summary>컨테이너 안에서 모델을 받는 곳(프록시 계산용).</summary>
        private static readonly Uri HuggingFace = new Uri("https://huggingface.co/");

        private void BuildDockerServer(Panel panel)
        {
            var title = new TextBlock { Text = "이 PC 서버 (Docker/Podman · GPU)", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 18, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("Whisper large-v3를 GPU로 돌리는 컨테이너 서버(Docker 또는 Podman) — 소리는 이 PC 밖으로 안 나갑니다.",
                "Speaches(faster-whisper) 컨테이너를 127.0.0.1에만 엽니다. Docker Desktop 또는 Podman(podman machine)과 NVIDIA GPU(전용 메모리 6GB 이상 권장) 필요.\n"
                + "둘 다 있으면 엔진이 켜져 있는 쪽, 둘 다 켜져 있으면 Docker를 씁니다.\n"
                + "Podman은 GPU를 CDI(nvidia.com/gpu=all)로 붙이므로 podman machine 안에 nvidia-container-toolkit과 CDI 명세가 있어야 합니다.\n"
                + "위 'Whisper large-v3' 행(이 PC 모델)은 컨테이너 없이 CPU로 돌아 느리고(녹음 길이와 비슷) 자막 만들기에만 씁니다.\n"
                + "[외부 서버에 등록]하면 자막 만들기·실시간 자막 엔진에서 '서버: " + SpeachesServer.ServerName + "'으로 고릅니다.\n"
                + "계산 형식마다 컨테이너·포트가 따로입니다(float16 8000, int8_float16 8001, int8 8002 — 모델 파일은 같이 씀).\n"
                + "여러 형식을 동시에 켜 두면 GPU 메모리가 모자랄 수 있으니 안 쓰는 형식은 [중지]하세요."));
            var gpuRow = new DockPanel { Margin = new Thickness(0, 6, 0, 2), Background = Brushes.Transparent };
            _serverGpuDot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 4, 6, 0), VerticalAlignment = VerticalAlignment.Top };
            _serverGpu = new TextBlock { TextWrapping = TextWrapping.Wrap };
            _serverGpu.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_serverGpu, "InstallServerGpu");
            ToolTipService.SetShowDuration(gpuRow, 60000);
            gpuRow.Children.Add(_serverGpuDot);
            gpuRow.Children.Add(_serverGpu);
            panel.Children.Add(gpuRow);
            panel.Children.Add(Label("계산 형식"));
            _serverPrecision = Combo("InstallServerPrecision", 420);
            foreach (var p in SpeachesServer.Precisions)
                _serverPrecision.Items.Add(new ComboBoxItem { Content = SpeachesServer.PrecisionLabel(p), Tag = p });
            _serverPrecision.SelectedIndex = 0;
            Tip(_serverPrecision, "형식은 컨테이너를 만들 때 정해지므로 형식마다 컨테이너를 따로 만듭니다(지우지 않음).\n"
                + "int8_float16·int8은 GPU 메모리를 덜 쓰지만 정확도가 조금 낮을 수 있습니다 — 같은 녹음으로 비교해 보세요.\n"
                + "아래 버튼·상태는 고른 형식의 컨테이너에만 적용됩니다.");
            _serverPrecision.SelectionChanged += (o, e) =>
            {
                _dockerStatus = null;
                _dockerResult.Text = "";
                _dockerState.Text = "확인 중…";
                _dockerState.ToolTip = null;
                UpdateDockerButtons();
                CheckDocker();
            };
            panel.Children.Add(_serverPrecision);
            _dockerState = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) };
            _dockerState.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_dockerState, "InstallDockerState");
            panel.Children.Add(_dockerState);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            _dockerStart = new Button { Content = "설치·시작", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "컨테이너가 없으면 만들고(이미지 받기), 있으면 시작합니다. 서버가 뜨면 large-v3 모델을 받습니다." };
            _dockerStop = new Button { Content = "중지", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0), ToolTip = "컨테이너를 멈춥니다(지우지 않음 — 받은 이미지·모델은 그대로)." };
            _dockerRegister = new Button { Content = "외부 서버에 등록", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 0, 6, 0) };
            _dockerCheck = new Button { Content = "상태 확인", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight };
            AutomationProperties.SetAutomationId(_dockerStart, "InstallDockerStart");
            AutomationProperties.SetAutomationId(_dockerStop, "InstallDockerStop");
            AutomationProperties.SetAutomationId(_dockerRegister, "InstallDockerRegister");
            AutomationProperties.SetAutomationId(_dockerCheck, "InstallDockerCheck");
            _dockerStart.Click += (o, e) => { if (_dockerWork == null) StartDockerServer(); else _dockerWork.Cancel(); };
            _dockerStop.Click += (o, e) => StopDockerServer();
            _dockerRegister.Click += (o, e) => RegisterDockerServer();
            _dockerCheck.Click += (o, e) => CheckDocker();
            foreach (var b in new[] { _dockerStart, _dockerStop, _dockerRegister, _dockerCheck })
                buttons.Children.Add(b);
            panel.Children.Add(buttons);
            var prompt = new Button { Content = "LLM 설치 도움 프롬프트 복사", Padding = UiKit.ButtonPadding, Height = UiKit.ButtonHeight, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "Docker·Podman 설치, GPU, 프록시 준비를 ChatGPT·Claude 등에게 물을 프롬프트를 복사합니다(앱은 아무것도 실행하지 않음).\n"
                    + "이 PC 상태·GPU·Windows 프록시 주소·마지막 오류와 앱이 만들 컨테이너 명령이 들어 있습니다 — 외부 서비스에 붙여 넣어도 되는지 회사 정책을 확인하세요." };
            AutomationProperties.SetAutomationId(prompt, "InstallCopySetupPrompt");
            prompt.Click += (o, e) => CopySetupPrompt();
            panel.Children.Add(prompt);
            _dockerResult = Note("");
            _dockerResult.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_dockerResult, "InstallDockerResult");
            panel.Children.Add(_dockerResult);
            _dockerState.Text = "확인 중…";
            UpdateDockerButtons();
            // 탭을 처음 보일 때 상태를 본다(docker 명령은 비동기 — 화면이 멈추지 않음)
            panel.Loaded += (o, e) => { if (_dockerStatus == null && _dockerChecking == null) CheckDocker(); };
        }

        private void UpdateServerGpu()
        {
            if (_serverGpu == null)
                return;
            var v = SpecCheck.JudgeServerGpu(_pcSpec);
            // 글은 "GPU 판정: 주의 — GPU 이름"까지, 이유·기준은 툴팁
            string head = v.Reason.Split('\n')[0];
            int dash = head.IndexOf(" — ", StringComparison.Ordinal);
            _serverGpu.Text = "GPU 판정: " + v.Short + " — " + (dash > 0 ? head.Substring(0, dash) : head);
            _serverGpuDot.Fill = FitBrush(v.Level);
            ((FrameworkElement)_serverGpu.Parent).ToolTip = v.Reason + "\n기준: NVIDIA GPU, 6GB급 카드(보고값 " + SpecCheck.Size(SpecCheck.ServerGpuMemory) + ") 이상 권장(large-v3 float16 약 3~4GB + 여유). 이 PC GPU 기준 판정만 보입니다.";
        }

        private bool IsDockerServerRegistered()
        {
            return SpeachesServer.IsRegistered((_servers ?? new List<ApiSettings>()).Select(s => (s.Url, s.Model)), SelectedPrecision);
        }

        private void UpdateDockerButtons()
        {
            if (_dockerStart == null)
                return;
            var s = _dockerStatus;
            bool busy = _dockerWork != null;
            bool engine = s != null && s.EngineRunning;
            _dockerStart.Content = busy ? "취소" : "설치·시작";
            _dockerStart.IsEnabled = busy || (engine && !(s.Container == ContainerState.Running && s.ModelReady));
            _dockerStop.IsEnabled = !busy && engine && s.Container != ContainerState.Missing && s.Container != ContainerState.Stopped;
            bool registered = IsDockerServerRegistered();
            _dockerRegister.Content = registered ? "등록됨" : "외부 서버에 등록";
            _dockerRegister.IsEnabled = !registered;
            var p = SelectedPrecision;
            _dockerRegister.ToolTip = "[외부 서버] 목록에 '" + SpeachesServer.ServerNameOf(p) + "'(" + SpeachesServer.BaseUrlOf(p) + ", " + SpeachesServer.ModelId + ", 전송 허용)을 바로 추가합니다.";
            _dockerCheck.IsEnabled = !busy && _dockerChecking == null;
            // 작업·확인 중에 형식을 바꾸면 상태가 다른 컨테이너 것과 섞이므로 막는다
            if (_serverPrecision != null)
                _serverPrecision.IsEnabled = !busy && _dockerChecking == null;
        }

        /// <summary>Docker/Podman 상태 한 줄과 툴팁(할 일·자세한 이유).</summary>
        private static string DescribeDocker(SpeachesStatus s, bool registered, out string tip)
        {
            if (!s.DockerInstalled)
            {
                tip = "https://www.docker.com/products/docker-desktop/ 또는 https://podman.io/ — 자동으로 설치하지 않습니다.";
                return "Docker/Podman: 설치 안 됨 — Docker Desktop 또는 Podman을 설치하세요.";
            }
            string name = SpeachesServer.DisplayName(s.Engine);
            if (!s.EngineRunning)
            {
                string how = s.Engine == ContainerEngine.Podman ? "podman machine start(또는 Podman Desktop)로 machine을 켠" : "Docker Desktop을 실행한";
                tip = how + " 뒤 [상태 확인]을 누르세요." + (string.IsNullOrEmpty(s.Problem) ? "" : "\n" + s.Problem);
                return name + ": 엔진 꺼짐 — " + (s.Engine == ContainerEngine.Podman ? "podman machine start" : "Docker Desktop 실행") + " 후 [상태 확인].";
            }
            string container = s.Container == ContainerState.Missing ? "컨테이너 없음"
                : s.Container == ContainerState.Stopped ? "컨테이너 멈춤"
                : s.Container == ContainerState.Starting ? "컨테이너 시작 중"
                : "컨테이너 실행 중";
            string server = s.Container != ContainerState.Running ? ""
                : !s.ServerResponds ? " · 서버 응답 없음"
                : s.ModelReady ? " · large-v3 준비됨" : " · large-v3 모델 없음";
            tip = s.Container == ContainerState.Missing || s.Container == ContainerState.Stopped ? "[설치·시작]으로 컨테이너를 만들거나 시작하고 large-v3 모델을 받습니다."
                : s.Container == ContainerState.Running && !s.ServerResponds ? "막 시작했으면 잠시 뒤 [상태 확인]을 누르세요."
                : s.Container == ContainerState.Running && !s.ModelReady ? "[설치·시작]으로 large-v3 모델을 받습니다."
                : registered ? null : "[외부 서버에 등록]하면 받아쓰기에서 고를 수 있습니다.";
            return name + ": " + container + server + " · " + (registered ? "외부 서버에 등록됨" : "등록 안 됨");
        }

        private void ShowDockerState(bool registered)
        {
            _dockerState.Text = DescribeDocker(_dockerStatus, registered, out string tip);
            _dockerState.ToolTip = tip;
        }

        private async void CheckDocker()
        {
            if (_dockerChecking != null)
                return;
            var cts = _dockerChecking = new CancellationTokenSource();
            UpdateDockerButtons();
            try
            {
                _dockerStatus = await SpeachesStatus.CheckAsync(DockerHttp, SelectedPrecision, cts.Token);
                ShowDockerState(IsDockerServerRegistered());
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _dockerState.Text = "Docker/Podman 상태를 확인하지 못했습니다: " + ex.Message;
                _dockerState.ToolTip = null;
            }
            finally
            {
                _dockerChecking = null;
                UpdateDockerButtons();
            }
        }

        private void ShowDockerLine(CancellationTokenSource cts, string text)
        {
            _dockerResult.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_dockerWork == cts)
                    _dockerResult.Text = SpeachesServer.LastLine(text);
            }));
        }

        /// <summary>[설치·시작]: 확인 → 없으면 run, 멈춰 있으면 start(docker 또는 podman) → 서버 응답 기다림 → 모델이 없으면 POST로 받기.</summary>
        private async void StartDockerServer()
        {
            var s = _dockerStatus;
            if (s == null || !s.EngineRunning)
                return;
            bool create = s.Container == ContainerState.Missing;
            var engine = s.Engine;
            var precision = s.Precision;
            string container = SpeachesServer.ContainerNameOf(precision);
            string command = SpeachesServer.Command(engine);
            // 컨테이너 안에서 모델 받을 때 쓸 프록시: Windows 프록시(본체와 같은 기준). 컨테이너를 만들 때만 넣을 수 있다.
            string proxy = create ? SpeachesServer.ContainerProxyUrl(ProxyHttp.SystemProxyFor(HuggingFace), engine) : null;
            string detail = create
                ? SpeachesServer.DisplayName(engine) + " 이미지(" + SpeachesServer.Image + ")와 large-v3 모델을 받습니다(" + SpeachesServer.DownloadSizeText + "), 계산 형식 " + (SpeachesServer.ComputeTypeOf(precision) ?? "float16") + ". 컨테이너 '" + container + "'는 127.0.0.1:" + SpeachesServer.PortOf(precision) + "에만 열고 GPU 전체를 씁니다. PC를 켜면 다시 시작합니다(unless-stopped).\n"
                    + "모델 받기 프록시: " + (proxy ?? "없음(직접 연결)") + " — Windows 프록시 설정 기준. 인증(로그인) 프록시·SSL 검사 프록시는 지원하지 않습니다.\n"
                    + "이미지 받기는 " + (engine == ContainerEngine.Podman ? "podman machine" : "Docker Desktop") + " 자체 프록시 설정을 따릅니다."
                : "멈춰 있는 컨테이너 '" + container + "'를 시작하고, large-v3 모델이 없으면 받습니다(약 3GB).";
            if (!ConfirmDialog.Show(Window.GetWindow(_dockerStart), "이 PC 서버 설치·시작", create ? "Whisper large-v3 GPU 서버를 설치하고 시작할까요?" : "Whisper large-v3 GPU 서버를 시작할까요?", detail, create ? "설치·시작" : "시작"))
                return;
            var cts = _dockerWork = new CancellationTokenSource();
            UpdateDockerButtons();
            try
            {
                var args = create ? SpeachesServer.RunArguments(engine, precision, proxy) : SpeachesServer.StartOrRunArguments(s.Container, engine, precision);
                if (args != null)
                {
                    _dockerResult.Text = create ? "이미지 받고 컨테이너 만드는 중…(수 분~수십 분)" : "컨테이너 시작 중…";
                    var r = await DockerCli.RunAsync(engine, args, TimeSpan.FromMinutes(90), cts.Token, line => ShowDockerLine(cts, line));
                    if (!r.Ok)
                        throw new InvalidOperationException(command + " " + args[0] + " 실패: " + r.Message
                            + (create ? " — 이미지를 못 받았다면 프록시를 확인하세요: " + (engine == ContainerEngine.Podman
                                ? "HTTPS_PROXY 환경 변수를 설정한 뒤 podman machine stop·start."
                                : "Docker Desktop 설정 > Resources > Proxies.") : "")
                            + (engine == ContainerEngine.Podman && create ? " — Podman GPU는 podman machine 안에 nvidia-container-toolkit 설치와 CDI 명세(nvidia-ctk cdi generate --output=/etc/cdi/nvidia.yaml)가 필요합니다." : ""));
                }
                // 서버가 응답할 때까지(최대 10분) — 로그 마지막 줄을 보인다
                string models = null;
                var until = DateTime.UtcNow.AddMinutes(10);
                while ((models = await SpeachesStatus.GetModelsAsync(DockerHttp, precision, cts.Token)) == null)
                {
                    if (DateTime.UtcNow > until)
                        throw new TimeoutException("10분 안에 서버가 응답하지 않습니다 — " + command + " logs " + container + "로 확인하세요.");
                    var log = await DockerCli.RunAsync(engine, SpeachesServer.LogsArguments(1, precision), TimeSpan.FromSeconds(10), cts.Token);
                    _dockerResult.Text = "서버 시작 기다리는 중… " + SpeachesServer.LastLine(log.Output + log.Error);
                    await Task.Delay(3000, cts.Token);
                }
                if (!SpeachesServer.ModelsContain(models, SpeachesServer.ModelId))
                {
                    _dockerResult.Text = "large-v3 모델 받는 중…(약 3GB)";
                    var post = DockerHttp.PostAsync(SpeachesServer.ModelUrlOf(precision), null, cts.Token);
                    while (!post.IsCompleted)
                    {
                        await Task.WhenAny(post, Task.Delay(3000, cts.Token));
                        if (post.IsCompleted)
                            break;
                        var log = await DockerCli.RunAsync(engine, SpeachesServer.LogsArguments(1, precision), TimeSpan.FromSeconds(10), cts.Token);
                        _dockerResult.Text = "large-v3 모델 받는 중… " + SpeachesServer.LastLine(log.Output + log.Error);
                    }
                    using (var response = await post)
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException("모델 받기 요청 실패: " + (int)response.StatusCode + " " + response.ReasonPhrase + ModelProxyHint(container, command));
                }
                _dockerResult.Text = "서버가 준비됐습니다" + (IsDockerServerRegistered() ? "." : " — [외부 서버에 등록]하면 고를 수 있습니다.");
            }
            catch (OperationCanceledException)
            {
                _dockerResult.Text = "취소했습니다(시작한 컨테이너는 그대로 — [중지]로 멈춤).";
            }
            catch (Exception ex)
            {
                _dockerResult.Text = "실패: " + ex.Message;
            }
            finally
            {
                _dockerWork = null;
                UpdateDockerButtons();
                CheckDocker();
            }
        }

        /// <summary>[LLM 설치 도움 프롬프트 복사]: 지금 상태로 프롬프트를 만들어 클립보드에 넣는다.</summary>
        private void CopySetupPrompt()
        {
            var s = _dockerStatus;
            string text = SpeachesServer.SetupPrompt(new SetupPromptInput
            {
                Engine = s != null && s.DockerInstalled ? s.Engine : (ContainerEngine?)null,
                EngineRunning = s != null && s.EngineRunning,
                StateLine = _dockerState?.Text,
                LastError = _dockerResult?.Text,
                GpuName = _pcSpec?.GpuName,
                GpuMemory = _pcSpec?.GpuMemory,
                Precision = SelectedPrecision,
                SystemProxy = ProxyHttp.SystemProxyFor(HuggingFace)
            });
            try
            {
                Clipboard.SetText(text);
                _dockerResult.Text = "프롬프트를 복사했습니다 — ChatGPT·Claude 등에 붙여 넣으세요(이 PC 상태·GPU·프록시 주소가 들어 있음).";
            }
            catch (Exception ex)
            {
                // 다른 프로그램이 클립보드를 잡고 있으면 실패한다
                _dockerResult.Text = "클립보드에 복사하지 못했습니다: " + ex.Message;
            }
        }

        /// <summary>컨테이너 안에서 Hugging Face에 못 닿았을 때 안내(프록시는 컨테이너를 만들 때 고정된다).</summary>
        private static string ModelProxyHint(string container, string command)
        {
            return " — 컨테이너가 Hugging Face에 접속하지 못했을 수 있습니다(" + command + " logs " + container + "로 확인). "
                + "프록시는 컨테이너를 만들 때 Windows 프록시 설정으로 정해지므로, 그 뒤 프록시를 바꿨거나 프록시 적용 전에 만든 컨테이너면 "
                + command + " rm " + container + "로 지우고 [설치·시작]을 다시 누르세요. 인증·SSL 검사 프록시는 지원하지 않습니다.";
        }

        private async void StopDockerServer()
        {
            var s = _dockerStatus;
            if (s == null || !s.EngineRunning)
                return;
            var cts = _dockerWork = new CancellationTokenSource();
            UpdateDockerButtons();
            _dockerResult.Text = "컨테이너 멈추는 중…";
            try
            {
                var r = await DockerCli.RunAsync(s.Engine, SpeachesServer.StopArguments(s.Precision), TimeSpan.FromMinutes(2), cts.Token);
                _dockerResult.Text = r.Ok ? "멈췄습니다(컨테이너·이미지·모델은 그대로)." : "멈추지 못했습니다: " + r.Message;
            }
            catch (OperationCanceledException)
            {
                _dockerResult.Text = "취소했습니다.";
            }
            finally
            {
                _dockerWork = null;
                UpdateDockerButtons();
                CheckDocker();
            }
        }

        /// <summary>[외부 서버에 등록]: 저장된 목록과 이 창의 목록 모두에 넣는다(설정 창을 [취소]해도 등록은 남는다).</summary>
        private void RegisterDockerServer()
        {
            if (IsDockerServerRegistered())
            {
                UpdateDockerButtons();
                return;
            }
            var precision = SelectedPrecision;
            var srv = new ApiSettings { Id = ApiServers.NewId(), Name = SpeachesServer.ServerNameOf(precision), Url = SpeachesServer.BaseUrlOf(precision), Model = SpeachesServer.ModelId, ApiKey = "", Allowed = true };
            try
            {
                var stored = ApiServers.Load(_m);
                if (!SpeachesServer.IsRegistered(stored.Select(x => (x.Url, x.Model)), precision))
                {
                    stored.Add(srv.Clone());
                    ApiServers.Save(_m, stored);
                }
            }
            catch (Exception ex)
            {
                _dockerResult.Text = "등록하지 못했습니다: " + ex.Message;
                return;
            }
            _servers.Add(srv);
            _serverList?.Items.Add(srv);
            _dockerResult.Text = "'" + SpeachesServer.ServerNameOf(precision) + "'을 외부 서버에 추가했습니다(127.0.0.1 — 소리는 PC 밖으로 안 나감).";
            if (_dockerStatus != null)
                ShowDockerState(true);
            UpdateDockerButtons();
        }
    }
}
