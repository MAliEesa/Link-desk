namespace LinkDesk.Core;

/// <summary>
/// Bidirectional translation between Linux evdev keycodes (linux/input-event-codes.h)
/// and Windows Virtual-Key codes (VK_*). The wire protocol always carries Windows VK codes
/// so Windows &lt;-&gt; Linux sessions interoperate seamlessly.
/// </summary>
public static class KeyCodeMapper
{
    // Linux evdev keycode -> Windows VK code
    private static readonly Dictionary<int, int> EvdevToVk = new()
    {
        [1] = 0x1B,   // KEY_ESC -> VK_ESCAPE
        [2] = 0x31,   // KEY_1
        [3] = 0x32,   // KEY_2
        [4] = 0x33,   // KEY_3
        [5] = 0x34,   // KEY_4
        [6] = 0x35,   // KEY_5
        [7] = 0x36,   // KEY_6
        [8] = 0x37,   // KEY_7
        [9] = 0x38,   // KEY_8
        [10] = 0x39,  // KEY_9
        [11] = 0x30,  // KEY_0
        [12] = 0xBD,  // KEY_MINUS -> VK_OEM_MINUS
        [13] = 0xBB,  // KEY_EQUAL -> VK_OEM_PLUS
        [14] = 0x08,  // KEY_BACKSPACE -> VK_BACK
        [15] = 0x09,  // KEY_TAB -> VK_TAB
        [16] = 0x51,  // Q
        [17] = 0x57,  // W
        [18] = 0x45,  // E
        [19] = 0x52,  // R
        [20] = 0x54,  // T
        [21] = 0x59,  // Y
        [22] = 0x55,  // U
        [23] = 0x49,  // I
        [24] = 0x4F,  // O
        [25] = 0x50,  // P
        [26] = 0xDB,  // KEY_LEFTBRACE -> VK_OEM_4
        [27] = 0xDD,  // KEY_RIGHTBRACE -> VK_OEM_6
        [28] = 0x0D,  // KEY_ENTER -> VK_RETURN
        [29] = 0xA2,  // KEY_LEFTCTRL -> VK_LCONTROL
        [30] = 0x41,  // A
        [31] = 0x53,  // S
        [32] = 0x44,  // D
        [33] = 0x46,  // F
        [34] = 0x47,  // G
        [35] = 0x48,  // H
        [36] = 0x4A,  // J
        [37] = 0x4B,  // K
        [38] = 0x4C,  // L
        [39] = 0xBA,  // KEY_SEMICOLON -> VK_OEM_1
        [40] = 0xDE,  // KEY_APOSTROPHE -> VK_OEM_7
        [41] = 0xC0,  // KEY_GRAVE -> VK_OEM_3
        [42] = 0xA0,  // KEY_LEFTSHIFT -> VK_LSHIFT
        [43] = 0xDC,  // KEY_BACKSLASH -> VK_OEM_5
        [44] = 0x5A,  // Z
        [45] = 0x58,  // X
        [46] = 0x43,  // C
        [47] = 0x56,  // V
        [48] = 0x42,  // B
        [49] = 0x4E,  // N
        [50] = 0x4D,  // M
        [51] = 0xBC,  // KEY_COMMA -> VK_OEM_COMMA
        [52] = 0xBE,  // KEY_DOT -> VK_OEM_PERIOD
        [53] = 0xBF,  // KEY_SLASH -> VK_OEM_2
        [54] = 0xA1,  // KEY_RIGHTSHIFT -> VK_RSHIFT
        [55] = 0x6A,  // KEY_KPASTERISK -> VK_MULTIPLY
        [56] = 0xA4,  // KEY_LEFTALT -> VK_LMENU
        [57] = 0x20,  // KEY_SPACE -> VK_SPACE
        [58] = 0x14,  // KEY_CAPSLOCK -> VK_CAPITAL
        [59] = 0x70,  // F1
        [60] = 0x71,  // F2
        [61] = 0x72,  // F3
        [62] = 0x73,  // F4
        [63] = 0x74,  // F5
        [64] = 0x75,  // F6
        [65] = 0x76,  // F7
        [66] = 0x77,  // F8
        [67] = 0x78,  // F9
        [68] = 0x79,  // F10
        [69] = 0x90,  // KEY_NUMLOCK -> VK_NUMLOCK
        [70] = 0x91,  // KEY_SCROLLLOCK -> VK_SCROLL
        [71] = 0x67,  // KEY_KP7
        [72] = 0x68,  // KEY_KP8
        [73] = 0x69,  // KEY_KP9
        [74] = 0x6D,  // KEY_KPMINUS
        [75] = 0x64,  // KEY_KP4
        [76] = 0x65,  // KEY_KP5
        [77] = 0x66,  // KEY_KP6
        [78] = 0x6B,  // KEY_KPPLUS
        [79] = 0x61,  // KEY_KP1
        [80] = 0x62,  // KEY_KP2
        [81] = 0x63,  // KEY_KP3
        [82] = 0x60,  // KEY_KP0
        [83] = 0x6E,  // KEY_KPDOT
        [87] = 0x7A,  // F11
        [88] = 0x7B,  // F12
        [96] = 0x0D,  // KEY_KPENTER
        [97] = 0xA3,  // KEY_RIGHTCTRL -> VK_RCONTROL
        [98] = 0x6F,  // KEY_KPSLASH -> VK_DIVIDE
        [99] = 0x2C,  // KEY_SYSRQ -> VK_SNAPSHOT
        [100] = 0xA5, // KEY_RIGHTALT -> VK_RMENU
        [102] = 0x24, // KEY_HOME -> VK_HOME
        [103] = 0x26, // KEY_UP -> VK_UP
        [104] = 0x21, // KEY_PAGEUP -> VK_PRIOR
        [105] = 0x25, // KEY_LEFT -> VK_LEFT
        [106] = 0x27, // KEY_RIGHT -> VK_RIGHT
        [107] = 0x23, // KEY_END -> VK_END
        [108] = 0x28, // KEY_DOWN -> VK_DOWN
        [109] = 0x22, // KEY_PAGEDOWN -> VK_NEXT
        [110] = 0x2D, // KEY_INSERT -> VK_INSERT
        [111] = 0x2E, // KEY_DELETE -> VK_DELETE
        [119] = 0x13, // KEY_PAUSE -> VK_PAUSE
        [125] = 0x5B, // KEY_LEFTMETA -> VK_LWIN
        [126] = 0x5C, // KEY_RIGHTMETA -> VK_RWIN
        [127] = 0x5D, // KEY_COMPOSE -> VK_APPS
    };

    private static readonly Dictionary<int, int> VkToEvdev = BuildReverseMap();

    private static Dictionary<int, int> BuildReverseMap()
    {
        var map = new Dictionary<int, int>(EvdevToVk.Count + 4);
        foreach (var (evdev, vk) in EvdevToVk)
        {
            map.TryAdd(vk, evdev);
        }

        // Generic modifier VKs (when Windows reports VK_SHIFT/VK_CONTROL/VK_MENU without L/R)
        map.TryAdd(0x10, 42); // VK_SHIFT -> KEY_LEFTSHIFT
        map.TryAdd(0x11, 29); // VK_CONTROL -> KEY_LEFTCTRL
        map.TryAdd(0x12, 56); // VK_MENU -> KEY_LEFTALT
        return map;
    }

    public static int LinuxEvdevToWindowsVk(int evdevCode) =>
        EvdevToVk.TryGetValue(evdevCode, out int vk) ? vk : 0;

    public static int WindowsVkToLinuxEvdev(int vk) =>
        VkToEvdev.TryGetValue(vk, out int evdev) ? evdev : 0;

    public static bool IsExtendedLinuxKey(int evdevCode) => evdevCode is
        96 or 97 or 98 or 99 or 100 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 125 or 126 or 127;
}
