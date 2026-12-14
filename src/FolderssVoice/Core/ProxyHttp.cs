using System;
using System.Net;
using System.Net.Http;

namespace FolderssVoice.Core
{
    /// <summary>
    /// Folderss 본체와 같은 프록시 처리: Windows 프록시 설정을 따르고, 인증 프록시에는 현재 사용자 자격 증명을 쓴다.
    /// (본체 PluginGitHubSource.CreateClient와 같은 방식. 본체에 따로 프록시 주소 설정은 없다.)
    /// </summary>
    public static class ProxyHttp
    {
        public static HttpClient Create(TimeSpan timeout)
        {
            return new HttpClient(new HttpClientHandler { DefaultProxyCredentials = CredentialCache.DefaultCredentials }) { Timeout = timeout };
        }

        /// <summary>시스템(Windows) 프록시가 <paramref name="target"/>에 쓰는 프록시 주소. 직접 연결이면 null.</summary>
        public static Uri SystemProxyFor(Uri target)
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy == null || proxy.IsBypassed(target))
                return null;
            var uri = proxy.GetProxy(target);
            return uri == null || uri == target ? null : uri;
        }
    }
}
