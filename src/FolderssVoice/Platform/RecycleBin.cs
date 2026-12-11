using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FolderssVoice.Platform
{
    /// <summary>파일을 휴지통으로 옮긴다(SHFileOperation). 실패하면 예외.</summary>
    public static class RecycleBin
    {
        private const int FO_DELETE = 3;
        private const ushort FOF_SILENT = 0x0004;
        private const ushort FOF_NOCONFIRMATION = 0x0010;
        private const ushort FOF_ALLOWUNDO = 0x0040;
        private const ushort FOF_NOERRORUI = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public int wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        public static void Send(params string[] paths)
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = string.Join("\0", paths) + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
            };
            int result = SHFileOperation(ref op);
            if (result != 0)
                throw new Win32Exception(result, "휴지통으로 옮기지 못했습니다 (코드 0x" + result.ToString("X") + ").");
            if (op.fAnyOperationsAborted)
                throw new OperationCanceledException("휴지통으로 옮기기가 취소되었습니다.");
        }
    }
}
