using System.Runtime.InteropServices;
using System.Text;
using LinkDesk.Core;

namespace LinkDesk.Platform.Linux;

/// <summary>
/// Linux kernel /dev/uinput input injector.
/// Automatically selected when LinkDesk starts in a Wayland session (where XTest is not available),
/// creating a virtual mouse + keyboard device at the kernel input layer.
/// </summary>
public sealed class LinuxUinputInjector : IInputInjector
{
    private const int O_WRONLY = 0x0001;
    private const int O_NONBLOCK = 0x0800;

    private const ushort EV_SYN = 0x00;
    private const ushort EV_KEY = 0x01;
    private const ushort EV_REL = 0x02;
    private const ushort EV_ABS = 0x03;

    private const ushort SYN_REPORT = 0x00;
    private const ushort ABS_X = 0x00;
    private const ushort ABS_Y = 0x01;
    private const ushort REL_HWHEEL = 0x06;
    private const ushort REL_WHEEL = 0x08;

    private const int BTN_LEFT = 0x110;
    private const int BTN_RIGHT = 0x111;
    private const int BTN_MIDDLE = 0x112;
    private const int BTN_SIDE = 0x113;
    private const int BTN_EXTRA = 0x114;

    private const ulong UI_SET_EVBIT = 0x40045564;
    private const ulong UI_SET_KEYBIT = 0x40045565;
    private const ulong UI_SET_RELBIT = 0x40045566;
    private const ulong UI_SET_ABSBIT = 0x40045567;
    private const ulong UI_DEV_CREATE = 0x5501;
    private const ulong UI_DEV_DESTROY = 0x5502;
    private const ulong UI_ABS_SETUP = 0x401C5504;
    private const ulong UI_DEV_SETUP = 0x405C5503;

    private readonly int _fd;
    private readonly object _lock = new();

    public LinuxUinputInjector()
    {
        _fd = open("/dev/uinput", O_WRONLY | O_NONBLOCK);
        if (_fd < 0) return;

        // Enable key, relative wheel, and absolute pointer events
        ioctl_int(_fd, UI_SET_EVBIT, EV_KEY);
        ioctl_int(_fd, UI_SET_EVBIT, EV_REL);
        ioctl_int(_fd, UI_SET_EVBIT, EV_ABS);

        for (int k = 1; k <= 248; k++)
        {
            ioctl_int(_fd, UI_SET_KEYBIT, k);
        }

        ioctl_int(_fd, UI_SET_KEYBIT, BTN_LEFT);
        ioctl_int(_fd, UI_SET_KEYBIT, BTN_RIGHT);
        ioctl_int(_fd, UI_SET_KEYBIT, BTN_MIDDLE);
        ioctl_int(_fd, UI_SET_KEYBIT, BTN_SIDE);
        ioctl_int(_fd, UI_SET_KEYBIT, BTN_EXTRA);

        ioctl_int(_fd, UI_SET_RELBIT, REL_WHEEL);
        ioctl_int(_fd, UI_SET_RELBIT, REL_HWHEEL);

        ioctl_int(_fd, UI_SET_ABSBIT, ABS_X);
        ioctl_int(_fd, UI_SET_ABSBIT, ABS_Y);

        var absX = new UinputAbsSetup { code = ABS_X, absinfo = new InputAbsInfo { minimum = 0, maximum = 65535 } };
        var absY = new UinputAbsSetup { code = ABS_Y, absinfo = new InputAbsInfo { minimum = 0, maximum = 65535 } };
        ioctl_abs(_fd, UI_ABS_SETUP, ref absX);
        ioctl_abs(_fd, UI_ABS_SETUP, ref absY);

        var dev = new UinputSetup
        {
            id = new InputId { bustype = 0x03 /* BUS_USB */, vendor = 0x1234, product = 0x5678, version = 1 },
            name = new byte[80]
        };
        Encoding.ASCII.GetBytes("LinkDesk Virtual Input").CopyTo(dev.name, 0);

        ioctl_setup(_fd, UI_DEV_SETUP, ref dev);
        ioctl_none(_fd, UI_DEV_CREATE);
    }

    public void MoveMouseNormalized(double nx, double ny, int wheelDelta = 0, int hWheelDelta = 0)
    {
        if (_fd < 0) return;
        int absX = (int)Math.Round(Math.Clamp(nx, 0.0, 1.0) * 65535.0);
        int absY = (int)Math.Round(Math.Clamp(ny, 0.0, 1.0) * 65535.0);

        lock (_lock)
        {
            Emit(EV_ABS, ABS_X, absX);
            Emit(EV_ABS, ABS_Y, absY);
            if (wheelDelta != 0) Emit(EV_REL, REL_WHEEL, wheelDelta / 120);
            if (hWheelDelta != 0) Emit(EV_REL, REL_HWHEEL, hWheelDelta / 120);
            Emit(EV_SYN, SYN_REPORT, 0);
        }
    }

    public void SendMouseClick(MouseButtonKind button, bool isDown, double nx, double ny)
    {
        if (_fd < 0) return;
        MoveMouseNormalized(nx, ny);

        ushort code = button switch
        {
            MouseButtonKind.Left => BTN_LEFT,
            MouseButtonKind.Right => BTN_RIGHT,
            MouseButtonKind.Middle => BTN_MIDDLE,
            MouseButtonKind.XButton1 => BTN_SIDE,
            MouseButtonKind.XButton2 => BTN_EXTRA,
            _ => BTN_LEFT
        };

        lock (_lock)
        {
            Emit(EV_KEY, code, isDown ? 1 : 0);
            Emit(EV_SYN, SYN_REPORT, 0);
        }
    }

    public void SendKeyEvent(int virtualKey, int scanCode, bool isDown, bool isExtended)
    {
        if (_fd < 0) return;
        int evdev = KeyCodeMapper.WindowsVkToLinuxEvdev(virtualKey);
        if (evdev <= 0) return;

        lock (_lock)
        {
            Emit(EV_KEY, (ushort)evdev, isDown ? 1 : 0);
            Emit(EV_SYN, SYN_REPORT, 0);
        }
    }

    private unsafe void Emit(ushort type, ushort code, int value)
    {
        var ev = new InputEvent { type = type, code = code, value = value };
        write(_fd, &ev, Marshal.SizeOf<InputEvent>());
    }

    public void Dispose()
    {
        if (_fd >= 0)
        {
            ioctl_none(_fd, UI_DEV_DESTROY);
            close(_fd);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputEvent { public long tv_sec; public long tv_usec; public ushort type; public ushort code; public int value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputId { public ushort bustype; public ushort vendor; public ushort product; public ushort version; }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputAbsInfo { public int value; public int minimum; public int maximum; public int fuzz; public int flat; public int resolution; }

    [StructLayout(LayoutKind.Sequential)]
    private struct UinputAbsSetup { public ushort code; public ushort pad; public InputAbsInfo absinfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct UinputSetup
    {
        public InputId id;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 80)]
        public byte[] name;
        public uint ff_effects_max;
    }

    [DllImport("libc", SetLastError = true)] private static extern int open(string pathname, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern unsafe nint write(int fd, InputEvent* buf, int count);
    [DllImport("libc", EntryPoint = "ioctl")] private static extern int ioctl_none(int fd, ulong req);
    [DllImport("libc", EntryPoint = "ioctl")] private static extern int ioctl_int(int fd, ulong req, int arg);
    [DllImport("libc", EntryPoint = "ioctl")] private static extern int ioctl_abs(int fd, ulong req, ref UinputAbsSetup arg);
    [DllImport("libc", EntryPoint = "ioctl")] private static extern int ioctl_setup(int fd, ulong req, ref UinputSetup arg);
}
