using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Folderss.Plugins;
using FolderssVoice.Core;
using FolderssVoice.Platform;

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
}
