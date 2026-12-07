using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AiDesktopSeat.Core;

public static class NativeInput
{
    private static readonly object HeldLock = new();
    private static readonly HashSet<string> HeldButtons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<ushort> HeldKeys = new();

    public static (int Buttons, int Keys) HeldCounts()
    {
        lock (HeldLock) return (HeldButtons.Count, HeldKeys.Count);
    }

    public static (int Buttons, int Keys) ReleaseHeld()
    {
        lock (HeldLock)
        {
            int buttons = HeldButtons.Count, keys = HeldKeys.Count;
            foreach (string button in HeldButtons.ToArray()) MouseButton(null, null, button, "up");
            foreach (ushort key in HeldKeys.Reverse().ToArray()) KeyUp(key);
            return (buttons, keys);
        }
    }
    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint MAPVK_VK_TO_VSC = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    public static (int Left, int Top, int Width, int Height, int Dpi) GetVirtualScreenMetrics()
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int height = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        int dpi = 96;
        try { dpi = (int)GetDpiForSystem(); } catch { }
        return (left, top, width, height, dpi);
    }

    private static (int NormX, int NormY) ToNormalizedAbsolute(int x, int y)
    {
        var (left, top, width, height, _) = GetVirtualScreenMetrics();
        double rx = width <= 1 ? 0 : (x - left) * 65535.0 / (width - 1);
        double ry = height <= 1 ? 0 : (y - top) * 65535.0 / (height - 1);
        int nx = (int)Math.Clamp(Math.Round(rx), 0, 65535);
        int ny = (int)Math.Clamp(Math.Round(ry), 0, 65535);
        return (nx, ny);
    }

    private static void Send(params INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"SendInput sent {sent}/{inputs.Length}, Win32Error={err}");
        }
    }

    private static INPUT MouseInput(int nx, int ny, uint flags, uint mouseData = 0) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion
        {
            mi = new MOUSEINPUT { dx = nx, dy = ny, mouseData = mouseData, dwFlags = flags }
        }
    };

    public static void MoveMouse(int x, int y)
    {
        var (nx, ny) = ToNormalizedAbsolute(x, y);
        Send(MouseInput(nx, ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK));
    }

    public static void MouseButton(int? x, int? y, string button, string action)
    {
        int nx = 0, ny = 0;
        uint moveFlag = 0;
        if (x.HasValue && y.HasValue)
        {
            (nx, ny) = ToNormalizedAbsolute(x.Value, y.Value);
            moveFlag = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        }

        button = button.ToLowerInvariant() switch { "right" => "right", "middle" => "middle", _ => "left" };
        var (down, up) = button switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP)
        };

        switch (action.ToLowerInvariant())
        {
            case "down":
                lock (HeldLock)
                {
                    Send(MouseInput(nx, ny, moveFlag | down));
                    HeldButtons.Add(button);
                }
                break;
            case "up":
                lock (HeldLock)
                {
                    Send(MouseInput(nx, ny, moveFlag | up));
                    HeldButtons.Remove(button);
                }
                break;
            case "double":
                if (moveFlag != 0) Send(MouseInput(nx, ny, moveFlag));
                MouseButton(x, y, button, "click");
                Thread.Sleep(45);
                MouseButton(x, y, button, "click");
                break;
            default:
                if (moveFlag != 0)
                {
                    Send(MouseInput(nx, ny, moveFlag));
                    Thread.Sleep(15);
                }
                MouseButton(x, y, button, "down");
                try { Thread.Sleep(25); }
                finally { MouseButton(x, y, button, "up"); }
                break;
        }
    }

    public static void DragMouse(int x1, int y1, int x2, int y2, string button = "left", int steps = 12, int durationMs = 180)
    {
        MoveMouse(x1, y1);
        Thread.Sleep(20);
        MouseButton(x1, y1, button, "down");
        steps = Math.Clamp(steps, 2, 60);
        int delay = Math.Max(5, durationMs / steps);
        try
        {
            for (int i = 1; i <= steps; i++)
            {
                int cx = x1 + (int)Math.Round((x2 - x1) * (double)i / steps);
                int cy = y1 + (int)Math.Round((y2 - y1) * (double)i / steps);
                MoveMouse(cx, cy);
                Thread.Sleep(delay);
            }
        }
        finally { MouseButton(null, null, button, "up"); }
    }

    public static void ScrollMouse(int? x, int? y, int deltaY, int deltaX = 0)
    {
        if (x.HasValue && y.HasValue)
        {
            MoveMouse(x.Value, y.Value);
            Thread.Sleep(15);
        }
        if (deltaY != 0)
        {
            Send(MouseInput(0, 0, MOUSEEVENTF_WHEEL, unchecked((uint)deltaY)));
        }
        if (deltaX != 0)
        {
            Send(MouseInput(0, 0, MOUSEEVENTF_HWHEEL, unchecked((uint)deltaX)));
        }
    }

    public static void TypeUnicodeText(string text, int delayPerCharMs = 0)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                PressKey("enter");
                continue;
            }
            var down = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
            };
            var up = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
            };
            Send(down, up);
            if (delayPerCharMs > 0) Thread.Sleep(delayPerCharMs);
        }
    }

    public static void PressKey(string key, int holdMs = 25)
    {
        ushort vk = ParseVirtualKey(key);
        KeyDown(vk);
        try { if (holdMs > 0) Thread.Sleep(holdMs); }
        finally { KeyUp(vk); }
    }

    public static void PressHotkey(IEnumerable<string> keys, int holdMs = 30)
    {
        var vks = keys.Select(ParseVirtualKey).ToList();
        if (vks.Count == 0) return;
        int pressed = 0;
        try
        {
            foreach (var vk in vks)
            {
                KeyDown(vk);
                pressed++;
                Thread.Sleep(10);
            }
            if (holdMs > 0) Thread.Sleep(holdMs);
        }
        finally
        {
            for (int i = pressed - 1; i >= 0; i--)
            {
                KeyUp(vks[i]);
                Thread.Sleep(10);
            }
        }
    }

    private static void KeyDown(ushort vk)
    {
        ushort scan = (ushort)MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        uint flags = IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0;
        lock (HeldLock)
        {
            Send(new INPUT { type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } });
            HeldKeys.Add(vk);
        }
    }

    private static void KeyUp(ushort vk)
    {
        ushort scan = (ushort)MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        uint flags = KEYEVENTF_KEYUP | (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
        lock (HeldLock)
        {
            Send(new INPUT { type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } });
            HeldKeys.Remove(vk);
        }
    }

    private static bool IsExtendedKey(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or // PageUp/Down, End, Home
        0x25 or 0x26 or 0x27 or 0x28 or // Arrows
        0x2D or 0x2E or                 // Ins, Del
        0x5B or 0x5C or                 // LWin, RWin
        0xA3 or 0xA5;                   // RCtrl, RAlt

    public static ushort ParseVirtualKey(string key)
    {
        string k = key.Trim().ToLowerInvariant();
        if (k.Length == 1)
        {
            char c = char.ToUpperInvariant(k[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return c;
        }
        return k switch
        {
            "enter" or "return" => 0x0D,
            "esc" or "escape" => 0x1B,
            "tab" => 0x09,
            "space" or " " => 0x20,
            "backspace" or "back" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "ctrl" or "control" or "lctrl" => 0xA2,
            "rctrl" => 0xA3,
            "shift" or "lshift" => 0xA0,
            "rshift" => 0xA1,
            "alt" or "lalt" or "menu" => 0xA4,
            "ralt" => 0xA5,
            "win" or "lwin" or "meta" or "super" => 0x5B,
            "rwin" => 0x5C,
            "capslock" => 0x14,
            "printscreen" or "prtsc" => 0x2C,
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
            "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
            "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            "-" or "minus" => 0xBD,
            "=" or "equal" or "plus" => 0xBB,
            "[" => 0xDB, "]" => 0xDD, "\\" => 0xDC,
            ";" => 0xBA, "'" => 0xDE, "," => 0xBC, "." => 0xBE, "/" => 0xBF, "`" => 0xC0,
            _ => throw new ArgumentException($"Unsupported key name: {key}")
        };
    }

    public static List<WindowInfo> ListVisibleWindows()
    {
        IntPtr fg = GetForegroundWindow();
        var list = new List<WindowInfo>();
        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0) return true;
            var sb = new StringBuilder(len + 1);
            _ = GetWindowTextW(hwnd, sb, sb.Capacity);
            string title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;

            var cls = new StringBuilder(128);
            _ = GetClassNameW(hwnd, cls, cls.Capacity);
            GetWindowRect(hwnd, out var rect);
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w <= 0 || h <= 0) return true;

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            string procName = "";
            try { procName = Process.GetProcessById((int)pid).ProcessName; } catch { }

            list.Add(new WindowInfo
            {
                Hwnd = hwnd.ToInt64(),
                Title = title,
                ClassName = cls.ToString(),
                ProcessName = procName,
                ProcessId = (int)pid,
                Left = rect.Left,
                Top = rect.Top,
                Width = w,
                Height = h,
                IsForeground = hwnd == fg,
                IsMinimized = IsIconic(hwnd)
            });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static bool FocusWindow(long? hwnd, string? titleContains)
    {
        IntPtr target = IntPtr.Zero;
        if (hwnd.HasValue && hwnd.Value != 0)
        {
            target = new IntPtr(hwnd.Value);
        }
        else if (!string.IsNullOrWhiteSpace(titleContains))
        {
            var match = ListVisibleWindows().FirstOrDefault(w =>
                w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Contains(titleContains, StringComparison.OrdinalIgnoreCase));
            if (match != null) target = new IntPtr(match.Hwnd);
        }
        if (target == IntPtr.Zero) return false;
        if (IsIconic(target)) ShowWindow(target, 9); // SW_RESTORE
        return SetForegroundWindow(target);
    }
}
