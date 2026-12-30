using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using LinkDesk.Core;

namespace LinkDesk.Platform.Linux;

/// <summary>
/// Captures raw mouse and keyboard events on Linux via kernel evdev (/dev/input/event*).
/// Works identically on both X11 and Wayland sessions (requires read access to /dev/input/event*,
/// typically via membership in the 'input' group).
/// Uses EVIOCGRAB while IsCapturingForRemote is true so local cursor/keyboard input is suppressed.
/// </summary>
public sealed class LinuxEvdevInputCapture : IInputCapture
{
    private const int O_RDONLY = 0x0000;
    private const int O_NONBLOCK = 0x0800;

    private const ushort EV_SYN = 0x00;
    private const ushort EV_KEY = 0x01;
    private const ushort EV_REL = 0x02;

    private const ushort REL_X = 0x00;
    private const ushort REL_Y = 0x01;
    private const ushort REL_HWHEEL = 0x06;
    private const ushort REL_WHEEL = 0x08;

    private const int BTN_LEFT = 0x110;
    private const int BTN_RIGHT = 0x111;
    private const int BTN_MIDDLE = 0x112;
    private const int BTN_SIDE = 0x113;
    private const int BTN_EXTRA = 0x114;

    private const int KEY_LEFTCTRL = 29;
    private const int KEY_RIGHTCTRL = 97;
    private const int KEY_LEFTALT = 56;
    private const int KEY_RIGHTALT = 100;
    private const int KEY_UP = 103;
    private const int KEY_LEFT = 105;
    private const int KEY_RIGHT = 106;
    private const int KEY_DOWN = 108;

    // ioctl EVIOCGRAB = _IOW('E', 0x90, int) = 0x40044590
    private const ulong EVIOCGRAB = 0x40044590;
    // ioctl EVIOCGBIT(0, 8) = 0x80084520
    private const ulong EVIOCGBIT_EV = 0x80084520;

    private readonly IScreenMetrics _screenMetrics;
    private readonly List<int> _fds = [];
    private readonly ConcurrentDictionary<int, bool> _pressedKeys = new();
    private CancellationTokenSource? _cts;
    private Thread? _readThread;

    private bool _isCapturingForRemote;
    private int _localX;
    private int _localY;

    public bool IsCapturingForRemote
    {
        get => _isCapturingForRemote;
        set
        {
            if (_isCapturingForRemote == value) return;
            _isCapturingForRemote = value;
            SetGrabState(value);
        }
    }

    public bool IsLeftMouseDown { get; private set; }

    public event Action<int, int, int, int>? LocalMouseMoved;
    public event Action<int, int>? RemoteDeltaMoved;
    public event Action<MouseButtonKind, bool, int, int>? MouseButtonEvent;
    public event Action<int, int, bool, bool>? KeyboardEvent;
    public event Action<RelativePosition>? HotkeySwitchRequested;

    public LinuxEvdevInputCapture(IScreenMetrics screenMetrics)
    {
        _screenMetrics = screenMetrics;
        var bounds = screenMetrics.GetVirtualScreenBounds();
        _localX = bounds.Left + bounds.Width / 2;
        _localY = bounds.Top + bounds.Height / 2;
    }

    public void Start()
    {
        if (_readThread is not null) return;

        OpenInputDevices();
        _cts = new CancellationTokenSource();
        _readThread = new Thread(() => ReadLoop(_cts.Token))
        {
            IsBackground = true,
            Name = "LinkDesk-EvdevCapture"
        };
        _readThread.Start();
    }

    public void Stop()
    {
        SetGrabState(false);
        _cts?.Cancel();
        _readThread = null;

        foreach (int fd in _fds)
        {
            close(fd);
        }
        _fds.Clear();
    }

    private void OpenInputDevices()
    {
        if (!Directory.Exists("/dev/input")) return;

        foreach (string devPath in Directory.EnumerateFiles("/dev/input", "event*"))
        {
            int fd = open(devPath, O_RDONLY | O_NONBLOCK);
            if (fd < 0) continue;

            ulong evBits = 0;
            if (ioctl_ptr(fd, EVIOCGBIT_EV, ref evBits) >= 0)
            {
                bool hasKeys = (evBits & (1UL << EV_KEY)) != 0;
                bool hasRel = (evBits & (1UL << EV_REL)) != 0;
                if (hasKeys || hasRel)
                {
                    _fds.Add(fd);
                    continue;
                }
            }

            close(fd);
        }
    }

    private void SetGrabState(bool grab)
    {
        int arg = grab ? 1 : 0;
        foreach (int fd in _fds)
        {
            _ = ioctl_int(fd, EVIOCGRAB, arg);
        }
    }

    private unsafe void ReadLoop(CancellationToken ct)
    {
        int eventSize = Marshal.SizeOf<InputEvent>();
        byte[] buf = new byte[eventSize * 32];

        while (!ct.IsCancellationRequested)
        {
            bool anyRead = false;
            int pendingDx = 0;
            int pendingDy = 0;
            int pendingWheel = 0;
            int pendingHWheel = 0;

            foreach (int fd in _fds)
            {
                fixed (byte* pBuf = buf)
                {
                    nint bytesRead = read(fd, pBuf, (nuint)buf.Length);
                    if (bytesRead <= 0) continue;

                    anyRead = true;
                    int count = (int)bytesRead / eventSize;
                    for (int i = 0; i < count; i++)
                    {
                        var ev = Marshal.PtrToStructure<InputEvent>((IntPtr)(pBuf + i * eventSize));
                        ProcessEvent(ev, ref pendingDx, ref pendingDy, ref pendingWheel, ref pendingHWheel);
                    }
                }
            }

            if (pendingDx != 0 || pendingDy != 0 || pendingWheel != 0 || pendingHWheel != 0)
            {
                if (_isCapturingForRemote)
                {
                    if (pendingDx != 0 || pendingDy != 0)
                    {
                        RemoteDeltaMoved?.Invoke(pendingDx, pendingDy);
                    }
                    if (pendingWheel != 0 || pendingHWheel != 0)
                    {
                        LocalMouseMoved?.Invoke(_localX, _localY, pendingWheel * 120, pendingHWheel * 120);
                    }
                }
                else
                {
                    var bounds = _screenMetrics.GetVirtualScreenBounds();
                    _localX = Math.Clamp(_localX + pendingDx, bounds.Left, bounds.Right - 1);
                    _localY = Math.Clamp(_localY + pendingDy, bounds.Top, bounds.Bottom - 1);
                    LocalMouseMoved?.Invoke(_localX, _localY, pendingWheel * 120, pendingHWheel * 120);
                }
            }

            if (!anyRead)
            {
                Thread.Sleep(2);
            }
        }
    }

    private void ProcessEvent(
        InputEvent ev,
        ref int dx,
        ref int dy,
        ref int wheel,
        ref int hWheel)
    {
        if (ev.type == EV_REL)
        {
            switch (ev.code)
            {
                case REL_X: dx += ev.value; break;
                case REL_Y: dy += ev.value; break;
                case REL_WHEEL: wheel += ev.value; break;
                case REL_HWHEEL: hWheel += ev.value; break;
            }
        }
        else if (ev.type == EV_KEY)
        {
            // Mouse buttons
            if (ev.code is >= BTN_LEFT and <= BTN_EXTRA)
            {
                bool isDown = ev.value != 0;
                if (ev.code == BTN_LEFT) IsLeftMouseDown = isDown;

                if (_isCapturingForRemote)
                {
                    MouseButtonKind kind = ev.code switch
                    {
                        BTN_LEFT => MouseButtonKind.Left,
                        BTN_RIGHT => MouseButtonKind.Right,
                        BTN_MIDDLE => MouseButtonKind.Middle,
                        BTN_SIDE => MouseButtonKind.XButton1,
                        BTN_EXTRA => MouseButtonKind.XButton2,
                        _ => MouseButtonKind.Left
                    };
                    MouseButtonEvent?.Invoke(kind, isDown, _localX, _localY);
                }
                return;
            }

            // Keyboard keys (value: 0=up, 1=down, 2=autorepeat)
            if (ev.value is 0 or 1 or 2)
            {
                bool isDown = ev.value != 0;
                _pressedKeys[ev.code] = isDown;

                if (ev.value == 1 && IsCtrlAndAltPressed())
                {
                    RelativePosition? dir = ev.code switch
                    {
                        KEY_LEFT => RelativePosition.Left,
                        KEY_RIGHT => RelativePosition.Right,
                        KEY_UP => RelativePosition.Top,
                        KEY_DOWN => RelativePosition.Bottom,
                        _ => null
                    };
                    if (dir.HasValue)
                    {
                        HotkeySwitchRequested?.Invoke(dir.Value);
                        return;
                    }
                }

                if (_isCapturingForRemote)
                {
                    int vk = KeyCodeMapper.LinuxEvdevToWindowsVk(ev.code);
                    if (vk != 0)
                    {
                        bool isExtended = KeyCodeMapper.IsExtendedLinuxKey(ev.code);
                        KeyboardEvent?.Invoke(vk, ev.code, isDown, isExtended);
                    }
                }
            }
        }
    }

    private bool IsCtrlAndAltPressed()
    {
        bool ctrl = (_pressedKeys.TryGetValue(KEY_LEFTCTRL, out bool lc) && lc) ||
                    (_pressedKeys.TryGetValue(KEY_RIGHTCTRL, out bool rc) && rc);
        bool alt = (_pressedKeys.TryGetValue(KEY_LEFTALT, out bool la) && la) ||
                   (_pressedKeys.TryGetValue(KEY_RIGHTALT, out bool ra) && ra);
        return ctrl && alt;
    }

    public void Dispose() => Stop();

    [StructLayout(LayoutKind.Sequential)]
    private struct InputEvent
    {
        public long tv_sec;
        public long tv_usec;
        public ushort type;
        public ushort code;
        public int value;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string pathname, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern unsafe nint read(int fd, byte* buf, nuint count);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_int(int fd, ulong request, int arg);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_ptr(int fd, ulong request, ref ulong arg);
}
