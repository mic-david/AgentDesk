using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace AiDesktopSeat.Core;

public sealed record DesktopReadiness(
    [property: JsonRequired] bool DesktopReady, [property: JsonRequired] bool SessionLocked,
    [property: JsonRequired] int Width, [property: JsonRequired] int Height,
    [property: JsonRequired] int HeldButtons, [property: JsonRequired] int HeldKeys)
{
    public bool CanPresentLockedLogin() => SessionLocked && !DesktopReady && HeldButtons == 0 && HeldKeys == 0;

    public static DesktopReadiness Evaluate(int parent, int current, int reportedSession, bool rdp,
        int state, int flags, string? station, string? threadDesktop, string? inputDesktop,
        int width, int height, int heldButtons, int heldKeys)
    {
        bool sameChild = NativeWts.CanStartAgent(current, parent, rdp) && reportedSession == current;
        bool ordinaryThread = string.Equals(station, "WinSta0", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(threadDesktop, "Default", StringComparison.OrdinalIgnoreCase);
        bool active = sameChild && state == 0 && ordinaryThread;
        bool dimensions = width is >= 800 and <= 3840 && height is >= 600 and <= 2160;
        bool ready = active && flags == 1 && dimensions &&
            string.Equals(inputDesktop, "Default", StringComparison.OrdinalIgnoreCase);
        return new(ready, active && flags == 0, active && dimensions ? width : 0,
            active && dimensions ? height : 0, heldButtons, heldKeys);
    }

    public static DesktopReadiness Observe(int parent)
    {
        using var process = Process.GetCurrentProcess();
        int session = process.SessionId;
        var held = NativeInput.HeldCounts();
        uint console = NativeWts.WTSGetActiveConsoleSessionId();
        if (session <= 0 || parent <= 0 || session == parent || console == uint.MaxValue || console == session)
            return new(false, false, 0, 0, held.Buttons, held.Keys);
        var (reportedSession, state, flags) = SessionState(session);
        bool rdp = IsRdp(session);
        string? station = ObjectName(GetProcessWindowStation());
        string? thread = ObjectName(GetThreadDesktop(GetCurrentThreadId()));
        string? input = null;
        // A locked session normally denies OpenInputDesktop. Explicit lock comes from WTSInfoEx.
        if (rdp && reportedSession == session && state == 0 && flags == 1)
        {
            nint desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
            if (desktop != 0)
            {
                try { input = ObjectName(desktop); }
                finally { CloseDesktop(desktop); }
            }
        }
        var (_, _, width, height, _) = NativeInput.GetVirtualScreenMetrics();
        return Evaluate(parent, session, reportedSession, rdp, state, flags, station, thread,
            input, width, height, held.Buttons, held.Keys);
    }

    private static (int Session, int State, int Flags) SessionState(int session)
    {
        // The packaged x64 ABI aligns WTSINFOEXW.Data (a union containing LARGE_INTEGER) on 8 bytes.
        // Read only its level and the three leading DWORDs of WTSINFOEX_LEVEL1_W.
        if (!Environment.Is64BitProcess || !OperatingSystem.IsWindowsVersionAtLeast(6, 2) ||
            !WTSQuerySessionInformationW(0, session, 25, out var buffer, out int size))
            return (-1, -1, -1);
        try
        {
            if (buffer == 0 || size < 20 || Marshal.ReadInt32(buffer) != 1) return (-1, -1, -1);
            return (Marshal.ReadInt32(buffer, 8), Marshal.ReadInt32(buffer, 12), Marshal.ReadInt32(buffer, 16));
        }
        finally { WTSFreeMemory(buffer); }
    }

    private static bool IsRdp(int session)
    {
        if (!WTSQuerySessionInformationW(0, session, 16, out var buffer, out int size)) return false;
        try { return buffer != 0 && size >= sizeof(short) && Marshal.ReadInt16(buffer) == 2; }
        finally { WTSFreeMemory(buffer); }
    }

    private static string? ObjectName(nint handle)
    {
        if (handle == 0) return null;
        var text = new StringBuilder(256);
        return GetUserObjectInformationW(handle, 2, text, text.Capacity * sizeof(char), out _) ? text.ToString() : null;
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, int session, int info, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder text, int bytes, out int needed);
}
