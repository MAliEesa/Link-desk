using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LinkDesk.Core;

/// <summary>
/// Captures global mouse and keyboard input via Win32 low-level hooks (WH_MOUSE_LL, WH_KEYBOARD_LL).
/// When the remote machine owns the cursor, local input is suppressed and forwarded over the network,
/// while still listening for manual focus-switch hotkeys (Ctrl+Alt+Arrow).
/// </summary>
public sealed class InputCapture : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLKHF_EXTENDED = 0x00000001;
    private const uint LLKHF_INJECTED = 0x00000010;

    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12; // Alt
    private const int VK_LEFT = 0x25;
    private const int VK_UP = 0x26;
    private const int VK_RIGHT = 0x27;
    private const int VK_DOWN = 0x28;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;
    private IntPtr _mouseHookId = IntPtr.Zero;
    private IntPtr _keyboardHookId = IntPtr.Zero;

    public bool IsCapturingForRemote { get; set; }
    public bool IsLeftMouseDown { get; private set; }

    public event Action<int, int, int, int>? LocalMouseMoved; // x, y, wheelDelta, hWheelDelta
    public event Action<int, int>? RemoteDeltaMoved; // dx, dy while capturing for remote
    public event Action<MouseButtonKind, bool, int, int>? MouseButtonEvent;
    public event Action<int, int, bool, bool>? KeyboardEvent; // vk, scanCode, isDown, isExtended
    public event Action<RelativePosition>? HotkeySwitchRequested;

    public InputCapture()
    {
        // Keep delegate references alive for the lifetime of InputCapture
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;
    }

    public void Start()
    {
        if (_mouseHookId != IntPtr.Zero) return;

        using Process curProcess = Process.GetCurrentProcess();
        using ProcessModule? curModule = curProcess.MainModule;
        IntPtr moduleHandle = GetModuleHandle(curModule?.ModuleName);

        _mouseHookId = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, moduleHandle, 0);
        _keyboardHookId = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, moduleHandle, 0);
    }

    public void Stop()
    {
        if (_mouseHookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }

        if (_keyboardHookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);

            // Never intercept events injected by InputInjector
            if ((hookStruct.flags & LLMHF_INJECTED) != 0)
            {
                return CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            switch (msg)
            {
                case WM_MOUSEMOVE:
                    if (IsCapturingForRemote)
                    {
                        GetCursorPos(out POINT cur);
                        int dx = hookStruct.pt.X - cur.X;
                        int dy = hookStruct.pt.Y - cur.Y;
                        if (dx != 0 || dy != 0)
                        {
                            RemoteDeltaMoved?.Invoke(dx, dy);
                        }
                        return (IntPtr)1; // Suppress local cursor movement while controlling remote
                    }
                    else
                    {
                        LocalMouseMoved?.Invoke(hookStruct.pt.X, hookStruct.pt.Y, 0, 0);
                    }
                    break;

                case WM_MOUSEWHEEL:
                {
                    short wheelDelta = unchecked((short)((hookStruct.mouseData >> 16) & 0xFFFF));
                    if (IsCapturingForRemote)
                    {
                        LocalMouseMoved?.Invoke(hookStruct.pt.X, hookStruct.pt.Y, wheelDelta, 0);
                        return (IntPtr)1;
                    }
                    break;
                }

                case WM_MOUSEHWHEEL:
                {
                    short hWheelDelta = unchecked((short)((hookStruct.mouseData >> 16) & 0xFFFF));
                    if (IsCapturingForRemote)
                    {
                        LocalMouseMoved?.Invoke(hookStruct.pt.X, hookStruct.pt.Y, 0, hWheelDelta);
                        return (IntPtr)1;
                    }
                    break;
                }

                case WM_LBUTTONDOWN:
                    IsLeftMouseDown = true;
                    if (IsCapturingForRemote)
                    {
                        MouseButtonEvent?.Invoke(MouseButtonKind.Left, true, hookStruct.pt.X, hookStruct.pt.Y);
                        return (IntPtr)1;
                    }
                    break;

                case WM_LBUTTONUP:
                    IsLeftMouseDown = false;
                    if (IsCapturingForRemote)
                    {
                        MouseButtonEvent?.Invoke(MouseButtonKind.Left, false, hookStruct.pt.X, hookStruct.pt.Y);
                        return (IntPtr)1;
                    }
                    break;

                case WM_RBUTTONDOWN:
                case WM_RBUTTONUP:
                    if (IsCapturingForRemote)
                    {
                        MouseButtonEvent?.Invoke(MouseButtonKind.Right, msg == WM_RBUTTONDOWN, hookStruct.pt.X, hookStruct.pt.Y);
                        return (IntPtr)1;
                    }
                    break;

                case WM_MBUTTONDOWN:
                case WM_MBUTTONUP:
                    if (IsCapturingForRemote)
                    {
                        MouseButtonEvent?.Invoke(MouseButtonKind.Middle, msg == WM_MBUTTONDOWN, hookStruct.pt.X, hookStruct.pt.Y);
                        return (IntPtr)1;
                    }
                    break;

                case WM_XBUTTONDOWN:
                case WM_XBUTTONUP:
                    if (IsCapturingForRemote)
                    {
                        int xButton = (int)((hookStruct.mouseData >> 16) & 0xFFFF);
                        MouseButtonKind kind = xButton == 2 ? MouseButtonKind.XButton2 : MouseButtonKind.XButton1;
                        MouseButtonEvent?.Invoke(kind, msg == WM_XBUTTONDOWN, hookStruct.pt.X, hookStruct.pt.Y);
                        return (IntPtr)1;
                    }
                    break;
            }
        }

        return CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var hookStruct = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

            if ((hookStruct.flags & LLKHF_INJECTED) != 0)
            {
                return CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            bool isDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            if (isDown || isUp)
            {
                int vk = (int)hookStruct.vkCode;
                bool isExtended = (hookStruct.flags & LLKHF_EXTENDED) != 0;

                // Check Ctrl + Alt + Arrow manual focus-switch hotkey
                if (isDown && IsCtrlAndAltPressed())
                {
                    RelativePosition? dir = vk switch
                    {
                        VK_LEFT => RelativePosition.Left,
                        VK_RIGHT => RelativePosition.Right,
                        VK_UP => RelativePosition.Top,
                        VK_DOWN => RelativePosition.Bottom,
                        _ => null
                    };

                    if (dir.HasValue)
                    {
                        HotkeySwitchRequested?.Invoke(dir.Value);
                        return (IntPtr)1;
                    }
                }

                if (IsCapturingForRemote)
                {
                    KeyboardEvent?.Invoke(vk, (int)hookStruct.scanCode, isDown, isExtended);
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    private static bool IsCtrlAndAltPressed()
    {
        bool ctrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
        bool alt = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
        return ctrl && alt;
    }

    public void Dispose()
    {
        Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);
}
