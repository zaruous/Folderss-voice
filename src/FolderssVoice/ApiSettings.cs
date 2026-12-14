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
    /// 외부 인식 서버 하나(OpenAI 호환). 녹음을 PC 밖으로 보내는 길이므로:
    /// 기본은 없고, 사용자가 설정 > 녹음기 > [외부 서버]에서 주소를 넣고 "전송 허용"을 체크해 저장해야만 고를 수 있다.
    /// 자동으로 보내지 않는다 — 사용자가 그 서버를 골라 [자막 만들기]를 누르거나 실시간 자막 엔진으로 켤 때만 보낸다.
    /// 여러 개를 등록할 수 있다(<see cref="ApiServers"/>).
    /// </summary>
    internal sealed class ApiSettings
    {
        // 예전(서버 하나) 설정 키 — 목록(api.servers)이 아직 없을 때만 읽어 첫 서버로 옮긴다
        internal const string KeyName = "api.name", KeyUrl = "api.url", KeyModel = "api.model", KeyKey = "api.key", KeyAllowed = "api.allowed";

        /// <summary>목록 안에서 서버를 가리키는 값(실시간 자막 엔진·자막 만들기 선택에 저장). 이름을 바꿔도 그대로.</summary>
        public string Id { get; set; }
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

        /// <summary>예전 한 서버 설정(api.url 등). 주소가 없으면 null.</summary>
        internal static ApiSettings LoadLegacy(IPluginManager m)
        {
            var s = new ApiSettings { Id = ApiServers.LegacyId };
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
                return null;     // 설정을 읽지 못하면 서버 없음으로 본다(보내지 않는 쪽이 안전)
            }
            return string.IsNullOrWhiteSpace(s.Url) ? null : s;
        }

        public ApiSettings Clone()
        {
            return (ApiSettings)MemberwiseClone();
        }

        public override string ToString()
        {
            string name = string.IsNullOrWhiteSpace(Name) && Endpoint == null ? "(새 서버)" : DisplayName;
            return name + (Allowed && Endpoint != null ? "" : "  — 전송 허용 안 함");
        }

        // API 키는 설정 파일(평문 JSON)에 그대로 두지 않고 Windows DPAPI(현재 사용자)로 암호화해 둔다.
        internal static string Protect(string text)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
        }

        internal static string Unprotect(string stored)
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

    /// <summary>
    /// 등록한 외부 인식 서버 목록. 설정 키 <c>api.servers</c>에 JSON 배열(키는 DPAPI 암호화)로 둔다.
    /// 목록이 아직 없으면 예전 한 서버 설정(api.url …)을 첫 서버로 읽는다 — 저장하면 목록으로 옮기고 예전 키는 지운다.
    /// </summary>
    internal static class ApiServers
    {
        public const string KeyServers = "api.servers";
        /// <summary>예전 한 서버 설정에서 옮겨 온 서버의 Id(예전 선택 값 "api"와 이어지게).</summary>
        public const string LegacyId = "server1";

        private sealed class Stored
        {
            public string id { get; set; }
            public string name { get; set; }
            public string url { get; set; }
            public string model { get; set; }
            public string key { get; set; }
            public bool allowed { get; set; }
        }

        public static List<ApiSettings> Load(IPluginManager m)
        {
            string json;
            try { json = m.GetSetting(KeyServers); }
            catch (Exception) { return new List<ApiSettings>(); }
            if (string.IsNullOrWhiteSpace(json))
            {
                var legacy = ApiSettings.LoadLegacy(m);
                return legacy == null ? new List<ApiSettings>() : new List<ApiSettings> { legacy };
            }
            try
            {
                return (System.Text.Json.JsonSerializer.Deserialize<List<Stored>>(json) ?? new List<Stored>())
                    .Where(x => x != null && !string.IsNullOrWhiteSpace(x.id))
                    .Select(x => new ApiSettings { Id = x.id, Name = x.name ?? "", Url = x.url ?? "", Model = x.model ?? "", ApiKey = ApiSettings.Unprotect(x.key), Allowed = x.allowed })
                    .ToList();
            }
            catch (Exception)
            {
                return new List<ApiSettings>();     // 깨진 설정: 서버 없음(보내지 않는 쪽이 안전)
            }
        }

        /// <summary>실패하면 예외(설정 창의 "설정 저장 실패"에 모인다). 예전 한 서버 키는 지운다.</summary>
        public static void Save(IPluginManager m, IEnumerable<ApiSettings> servers)
        {
            var list = servers.Select(s => new Stored
            {
                id = s.Id,
                name = (s.Name ?? "").Trim(),
                url = (s.Url ?? "").Trim(),
                model = (s.Model ?? "").Trim(),
                key = string.IsNullOrEmpty(s.ApiKey) ? null : ApiSettings.Protect(s.ApiKey),
                allowed = s.Allowed
            }).ToList();
            // 한글 이름이 \uXXXX로 바뀌지 않게(설정 파일을 사람이 읽을 수 있게)
            var options = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All) };
            m.SetSetting(KeyServers, System.Text.Json.JsonSerializer.Serialize(list, options));
            foreach (var k in new[] { ApiSettings.KeyName, ApiSettings.KeyUrl, ApiSettings.KeyModel, ApiSettings.KeyKey, ApiSettings.KeyAllowed })
                m.SetSetting(k, null);
        }

        /// <summary>쓸 수 있는(허용 + 올바른 주소) 서버만.</summary>
        public static List<ApiSettings> Usable(IPluginManager m) { return Load(m).Where(s => s.Usable).ToList(); }

        /// <summary>
        /// Id로 찾는다. 없으면(지운 서버, 예전 값) 첫 번째 쓸 수 있는 서버, 그것도 없으면 첫 서버, 아무것도 없으면 빈 서버
        /// (<see cref="ApiSettings.Usable"/> false — 켤 수 없는 이유를 보이는 데 쓴다).
        /// </summary>
        public static ApiSettings Find(IPluginManager m, string id)
        {
            var all = Load(m);
            return all.FirstOrDefault(s => s.Id == id) ?? all.FirstOrDefault(s => s.Usable) ?? all.FirstOrDefault() ?? new ApiSettings();
        }

        public static string NewId()
        {
            return "s" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }
    }
}
