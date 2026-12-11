using Folderss.Plugins;
using System.Windows;

namespace FolderssVoice
{
    /// <summary>
    /// 플러그인 진입점. plugin.json의 "type"(네임스페이스.클래스)과 이름이 같아야 한다.
    /// </summary>
    public sealed class FolderssVoicePlugin : IFolderssPlugin
    {
        private IPluginManager _manager;

        public void Initialize(IPluginManager manager)
        {
            _manager = manager;
            manager.AddSettingsPage(new ApiSettingsPage(manager));     // 외부 인식 서버(기본 없음)
        }

        /// <summary>실행할 때마다 새 화면(음성 관리자 | 받아쓰기). 창(또는 퍼스펙티브)마다 마이크·녹음 상태를 따로 가진다.</summary>
        public FrameworkElement CreateView()
        {
            return new VoiceShell(_manager);
        }
    }
}
