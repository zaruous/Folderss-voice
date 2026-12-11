using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Folderss.Plugins;
using FolderssVoice.Core;

namespace FolderssVoice
{
    /// <summary>
    /// 외부 인식 서버 설정(OpenAI 호환). 녹음을 PC 밖으로 보내는 유일한 길이므로:
    /// 기본은 비어 있고, 사용자가 주소를 넣고 "전송 허용"을 체크해 저장해야만 자막 패널의 선택 항목에 나타난다.
    /// 자동으로 보내지 않는다 — 사용자가 그 항목을 골라 [자막 만들기]를 누를 때만 보낸다.
    /// </summary>
    internal sealed class ApiSettings
    {
        private const string KeyName = "api.name", KeyUrl = "api.url", KeyModel = "api.model", KeyKey = "api.key", KeyAllowed = "api.allowed";

        public string Name { get; set; }
        /// <summary>사용자가 적은 주소(기준 주소 또는 전체 주소).</summary>
        public string Url { get; set; }
        public string Model { get; set; }
        public string ApiKey { get; set; }
        public bool Allowed { get; set; }

        /// <summary>쓸 수 있는 상태인가: 허용했고 주소가 올바름.</summary>
        public bool Usable { get { return Allowed && Endpoint != null; } }

        /// <summary>요청 주소(…/audio/transcriptions). 주소가 틀리면 null.</summary>
        public string Endpoint { get { return ApiEndpoint.Normalize(Url, out _); } }

        public string DisplayName
        {
            get { return string.IsNullOrWhiteSpace(Name) ? ApiEndpoint.HostOf(Endpoint ?? "") : Name.Trim(); }
        }

        public static ApiSettings Load(IPluginManager m)
        {
            var s = new ApiSettings();
            try
            {
                s.Name = m.GetSetting(KeyName) ?? "";
                s.Url = m.GetSetting(KeyUrl) ?? "";
                s.Model = m.GetSetting(KeyModel) ?? "";
                s.Allowed = m.GetSetting(KeyAllowed) == "true";
                s.ApiKey = Unprotect(m.GetSetting(KeyKey));
            }
            catch (Exception)
            {
                // 설정을 읽지 못하면 서버 없음으로 본다(보내지 않는 쪽이 안전)
                return new ApiSettings();
            }
            return s;
        }

        /// <summary>실패하면 예외(설정 창의 "설정 저장 실패"에 모인다).</summary>
        public void Save(IPluginManager m)
        {
            m.SetSetting(KeyName, (Name ?? "").Trim());
            m.SetSetting(KeyUrl, (Url ?? "").Trim());
            m.SetSetting(KeyModel, (Model ?? "").Trim());
            m.SetSetting(KeyAllowed, Allowed ? "true" : "false");
            m.SetSetting(KeyKey, string.IsNullOrEmpty(ApiKey) ? null : Protect(ApiKey));
        }

        // API 키는 설정 파일(평문 JSON)에 그대로 두지 않고 Windows DPAPI(현재 사용자)로 암호화해 둔다.
        private static string Protect(string text)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
        }

        private static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored))
                return "";
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception)
            {
                return "";      // 다른 PC·사용자에서 복사해 온 설정: 키를 다시 입력해야 한다
            }
        }
    }

    /// <summary>Folderss 설정 창의 "녹음기" 탭.</summary>
    internal sealed class ApiSettingsPage : IPluginSettingsPage
    {
        private readonly IPluginManager _m;
        private TextBox _name, _url, _model;
        private PasswordBox _key;
        private CheckBox _allowed;
        private ComboBox _context;
        private CheckBox _windowsDictation;

        public ApiSettingsPage(IPluginManager manager) { _m = manager; }

        public string Title { get { return "녹음기"; } }

        public FrameworkElement CreateView()
        {
            var s = ApiSettings.Load(_m);
            var panel = new StackPanel { Margin = new Thickness(16), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
            // 설정 창은 탭 내용에 글자색을 물려주지 않는다 — 모든 글과 테마 스타일이 없는 컨트롤(PasswordBox·CheckBox)에 테마 색을 직접 연결한다
            var title = new TextBlock { Text = "외부 인식 서버 (OpenAI 호환)", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(title);
            panel.Children.Add(Note("자막을 만들 때 받아쓰기를 이 PC의 모델 대신 서버에 맡깁니다. 화자 나누기는 이 PC에서 하고, 줄마다 잘라낸 소리만 서버로 보냅니다.\n"
                + "비워 두면 녹음은 PC 밖으로 나가지 않습니다."));
            _name = Field(panel, "이름 (선택 항목에 보일 이름)", s.Name, "ApiName", "예: 사내 Whisper");
            _url = Field(panel, "서버 주소", s.Url, "ApiUrl", "예: http://서버:11800/v1  — 뒤에 /audio/transcriptions 를 붙여 요청합니다");
            _model = Field(panel, "모델 이름 (비우면 whisper-1)", s.Model, "ApiModel", "요청의 model 필드로 보냅니다");
            panel.Children.Add(Label("API 키 (필요 없는 서버면 비움)"));
            _key = new PasswordBox { Password = s.ApiKey, Margin = new Thickness(0, 2, 0, 2) };
            _key.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            _key.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            _key.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            _key.SetResourceReference(PasswordBox.CaretBrushProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_key, "ApiKey");
            panel.Children.Add(_key);
            panel.Children.Add(Note("키는 Windows 계정으로 암호화해 저장합니다(다른 PC로 설정을 복사하면 다시 입력해야 합니다)."));
            var allowText = new TextBlock { Text = "이 서버로 녹음(잘라낸 소리)을 전송하는 것을 허용합니다", TextWrapping = TextWrapping.Wrap };
            allowText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            _allowed = new CheckBox { IsChecked = s.Allowed, Margin = new Thickness(0, 12, 0, 4), Content = allowText };
            _allowed.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_allowed, "ApiAllowed");
            panel.Children.Add(_allowed);
            panel.Children.Add(Note("허용해도 자동으로 보내지 않습니다. 자막 패널에서 이 서버를 골라 [자막 만들기]를 누를 때만 보냅니다.\n"
                + "http:// 주소는 암호화되지 않습니다 — 사내망 서버에만 쓰세요."));

            panel.Children.Add(Label("실시간 자막 문맥 (앞 글 개수)"));
            _context = new ComboBox { Width = 200, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 2) };
            AutomationProperties.SetAutomationId(_context, "LiveCaptionContext");
            _context.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            for (int n = 0; n <= LiveCaptioner.MaxContextCaptions; n++)
                _context.Items.Add(n == 0 ? "0 — 넣지 않음 (기본)" : n + "개");
            _context.SelectedIndex = LiveCaptionPanel.ContextCaptions(_m);
            panel.Children.Add(_context);
            panel.Children.Add(Note("실시간 자막이 말 조각을 보낼 때 바로 앞에서 받아쓴 글 몇 개를 함께 보내 서버가 낱말을 이어 맞추게 합니다(최대 " + LiveCaptioner.MaxPromptChars + "자).\n"
                + "대본처럼 이어지는 말에서는 나아질 수 있지만, 주제가 바뀌거나 앞 글이 틀렸으면 그쪽으로 끌려가 오히려 나빠질 수 있습니다. "
                + "실시간 자막을 다시 켤 때부터 적용됩니다."));

            var dictTitle = new TextBlock { Text = "받아쓰기 — Windows 음성 인식", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 20, 0, 6) };
            dictTitle.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            panel.Children.Add(dictTitle);
            var dictText = new TextBlock { Text = "Windows 온라인 음성 인식으로 받아쓰기를 허용합니다", TextWrapping = TextWrapping.Wrap };
            dictText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            _windowsDictation = new CheckBox { IsChecked = _m.GetSetting(DictationView.KeyWindowsAllowed) == "true", Margin = new Thickness(0, 4, 0, 4), Content = dictText };
            _windowsDictation.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            AutomationProperties.SetAutomationId(_windowsDictation, "WindowsDictationAllowed");
            panel.Children.Add(_windowsDictation);
            panel.Children.Add(Note("받아쓰기 탭의 'Windows 음성 인식' 엔진은 Windows가 마이크 소리를 Microsoft 온라인 음성 인식으로 보내 처리합니다(Win+H와 같은 방식). "
                + "Windows 설정 > 개인 정보 > 음성의 '온라인 음성 인식'도 켜져 있어야 하고, Windows 설정 > 시간 및 언어 > 음성에 받아쓸 언어가 설치되어 있어야 합니다. "
                + "허용해도 받아쓰기 탭에서 [시작]을 누를 때만 듣습니다."));
            return panel;
        }

        public void Save()
        {
            var s = new ApiSettings { Name = _name.Text, Url = _url.Text, Model = _model.Text, ApiKey = _key.Password, Allowed = _allowed.IsChecked == true };
            if (!string.IsNullOrWhiteSpace(s.Url))
            {
                ApiEndpoint.Normalize(s.Url, out string problem);
                if (problem != null)
                    throw new InvalidOperationException("녹음기 외부 인식 서버: " + problem);
            }
            else if (s.Allowed)
                throw new InvalidOperationException("녹음기 외부 인식 서버: 전송을 허용하려면 서버 주소를 입력하세요.");
            s.Save(_m);
            _m.SetSetting(LiveCaptionPanel.KeyContextCaptions, Math.Max(0, _context.SelectedIndex).ToString(CultureInfo.InvariantCulture));
            _m.SetSetting(DictationView.KeyWindowsAllowed, _windowsDictation.IsChecked == true ? "true" : "false");
        }

        private static TextBox Field(Panel host, string label, string value, string id, string hint)
        {
            host.Children.Add(Label(label));
            var box = new TextBox { Text = value ?? "", Margin = new Thickness(0, 2, 0, 2) };
            box.SetResourceReference(Control.ForegroundProperty, "PrimaryText");
            box.SetResourceReference(Control.BackgroundProperty, "ControlBackground");
            box.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
            AutomationProperties.SetAutomationId(box, id);
            host.Children.Add(box);
            host.Children.Add(Note(hint));
            return box;
        }

        private static TextBlock Label(string text)
        {
            var t = new TextBlock { Text = text, Margin = new Thickness(0, 8, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
            return t;
        }

        private static TextBlock Note(string text)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11 };
            t.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryText");
            return t;
        }
    }
}
