using System.Diagnostics;
using System.Text.Json;
using AiDesktopSeat.Core;

internal static class DesktopReadinessChecks
{
    internal static void Run(Action<bool, string> check)
    {
        static DesktopReadiness State(int parent = 1, int current = 2, int seen = 2, bool rdp = true, int state = 0,
            int flags = 1, string? station = "WinSta0", string? thread = "Default", string? input = "Default",
            int width = 1280, int height = 800, int buttons = 0, int keys = 0) =>
            DesktopReadiness.Evaluate(parent, current, seen, rdp, state, flags, station, thread, input,
                width, height, buttons, keys);
        var ready = State(buttons: 1, keys: 2);
        check(ready.DesktopReady && !ready.SessionLocked && ready.Width == 1280 && ready.Height == 800 &&
            ready.HeldButtons == 1 && ready.HeldKeys == 2, "ordinary active child reports geometry and held counts without releasing input");
        check(new[] { State(input: "Winlogon"), State(input: "Screen-saver"), State(input: null), State(station: null),
            State(station: "Service-0"), State(thread: "Winlogon"), State(flags: -1), State(state: 4),
            State(seen: 7), State(rdp: false), State(parent: 2), State(current: 0) }
            .All(r => !r.DesktopReady && !r.SessionLocked), "unknown, disconnected, wrong or secure desktops cannot qualify as ready or locked");
        var locked = State(flags: 0, input: null);
        check(!locked.DesktopReady && locked.SessionLocked, "positive WTS lock is distinct from an unreadable input desktop");
        check(locked.CanPresentLockedLogin() && !ready.CanPresentLockedLogin() &&
            !State(flags: -1).CanPresentLockedLogin() && !State(flags: 0, buttons: 1).CanPresentLockedLogin() &&
            !State(flags: 0, keys: 1).CanPresentLockedLogin(),
            "agent-initiated login presentation requires a current positive lock and no held input");
        check(new[] { State(flags: 0, state: 4), State(flags: 0, seen: 4), State(flags: 0, rdp: false),
            State(flags: 0, thread: null), State(flags: 0, parent: 2) }.All(r => !r.SessionLocked),
            "lock presentation requires an active identified remote child and ordinary agent thread");
        check(!State(width: 799).DesktopReady && !State(height: 2161).DesktopReady && State(width: 799).Width == 0,
            "unsupported display geometry cannot attest a ready seat");
        var fields = JsonSerializer.SerializeToElement(ready, SeatConstants.JsonOptions).EnumerateObject().Select(p => p.Name);
        check(fields.Order().SequenceEqual(new[] { "desktopReady", "height", "heldButtons", "heldKeys", "sessionLocked", "width" }),
            "readiness wire contract contains exactly two booleans, dimensions and input counts");
        using var current = Process.GetCurrentProcess();
        var rejected = DesktopReadiness.Observe(current.SessionId);
        check(!rejected.DesktopReady && !rejected.SessionLocked && rejected.Width == 0, "parent probe exits before opening an input desktop");
        check(SeatConstants.IsLoginManagementPath("/seat/readiness") &&
            !SeatConstants.IsLoginManagementPath("/screenshot") && !SeatConstants.IsLoginManagementPath("/input/release"),
            "credential mode permits read-only readiness and excludes capture and input release");
    }
}
