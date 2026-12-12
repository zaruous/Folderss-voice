using System;
using System.Runtime.InteropServices;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// Windows 음성 입력(Win+H)을 키 입력 흉내로 켠다. 공개 API가 없어 이 방법뿐이다.
    /// - 켜기/끄기 전환이다. 이미 켜져 있으면 꺼진다(켜짐 여부를 알 수 있는 API도 없다).
    /// - 앞쪽 창이 관리자 권한이면(UIPI) 막혀 아무 일도 일어나지 않는다. 그때도 SendInput은 성공을 돌려줄 수 있다.
    /// </summary>
    internal static class VoiceTyping
    {
        private const ushort VkLWin = 0x5B, VkH = 0x48;
        private const uint InputKeyboard = 1, KeyEventFKeyUp = 0x0002;

        /// <summary>Win+H를 보낸다. 보낸 입력 수가 4가 아니면(다른 프로그램이 막음) false.</summary>
        public static bool Toggle()
        {
            var inputs = new[]
            {
                Key(VkLWin, false), Key(VkH, false), Key(VkH, true), Key(VkLWin, true)
            };
            return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
        }

        private static Input Key(ushort vk, bool up)
        {
            return new Input { Type = InputKeyboard, U = new InputUnion { Ki = new KeybdInput { Vk = vk, Flags = up ? KeyEventFKeyUp : 0 } } };
        }

        // INPUT 구조체. 공용체 크기는 가장 큰 MOUSEINPUT에 맞춰야 SendInput 크기 검사를 통과한다(32·64비트 모두)
        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mi;
            [FieldOffset(0)] public KeybdInput Ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx, Dy;
            public uint MouseData, Flags, Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeybdInput
        {
            public ushort Vk;
            public ushort Scan;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, Input[] inputs, int size);
    }
}
