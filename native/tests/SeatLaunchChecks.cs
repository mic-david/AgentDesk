using AgentDesk.Core;
using AiDesktopSeat;

internal static class SeatLaunchChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var expectedPorts = new[] { 17890, 17891, 17892, 17893 }
            .Concat(Enumerable.Range(18005, 12)).ToArray();
        check(SeatAddress.MaxSeats == 16 &&
            Enumerable.Range(1, 16).Select(SeatAddress.Port).SequenceEqual(expectedPorts),
            "all sixteen seats have distinct canonical ports outside the broker endpoint");
        check(Enumerable.Range(1, 16).All(n =>
            SeatAddress.Id(n) == $"seat-{n:D2}" && SeatAddress.TryNumber(SeatAddress.Id(n), out var roundTrip) && roundTrip == n),
            "all single- and double-digit canonical seat IDs round trip");
        check(new[] { "seat-0", "seat-00", "seat-1", "seat-010", "seat-17", "seat--1", "seat-01/", "SEAT-01", "" }
            .All(id => !SeatAddress.TryNumber(id, out _)), "malformed and out-of-range seat IDs are rejected");

        var legacy = SeatLaunchOptions.Parse(3, []);
        check(legacy.ControllerPort == 17892 && legacy.InitialSize == new DesktopSize(1280, 800)
            && legacy.Peers.Order().SequenceEqual(new[] { 1, 2, 3, 4 }), "legacy CLI uses the original four peers and display size");
        var expanded = SeatLaunchOptions.Parse(12,
            ["--controller-port", "18012", "--peer-seats", "10,1,10", "--initial-width", "800", "--initial-height", "600"]);
        check(expanded.ControllerPort == 18012 && expanded.Peers.Order().SequenceEqual(new[] { 1, 10, 12 })
            && expanded.InitialSize == new DesktopSize(800, 600), "non-contiguous peer list plus self and minimum display size");
        check(SeatLaunchOptions.Parse(16, ["--peer-seats", ""]).Peers.SequenceEqual(new[] { 16 }),
            "an explicitly empty peer list addresses only the requested seat");
        check(DesktopSize.Parse(["--initial-height", "2160", "--initial-width", "3840"]) == new DesktopSize(3840, 2160),
            "upper display bounds and reordered flags are accepted");
        const string redirect = "--enable-frame-buffer-redirection";
        check(!legacy.EnableFrameBufferRedirection && SeatLaunchOptions.Parse(4, [redirect]).EnableFrameBufferRedirection,
            "frame buffer redirection requires explicit opt-in");

        static bool Rejected(int number, params string[] arguments)
        {
            try { SeatLaunchOptions.Parse(number, arguments); return false; }
            catch (ArgumentException) { return true; }
        }
        check(Rejected(0) && Rejected(17), "invalid provisioning seat rejected");
        check(Rejected(11, "--controller-port", "17900") && Rejected(11, "--controller-port", "18012"),
            "broker and other seats' ports rejected");
        check(Rejected(4, redirect, redirect) && Rejected(4, redirect, "false"),
            "duplicate and valued frame buffer switches rejected");
        static bool HostRejected(string id, params string[] arguments)
        {
            try { SeatLaunchOptions.HostPort(id, true, arguments); return false; }
            catch (ArgumentException) { return true; }
        }
        check(HostRejected("seat-11", "--port", "17900") && HostRejected("seat-11", "--port", "17890")
            && SeatLaunchOptions.HostPort("seat-11", true, ["--port", "18011"]) == 18011,
            "pool-mode legacy port spelling enforces canonical address");
        check(HostRejected("custom-seat", "--port", "17900") && Enumerable.Range(1, 16)
            .All(n => HostRejected("custom-seat", "--port", SeatAddress.Port(n).ToString()))
            && SeatLaunchOptions.HostPort("custom-seat", true, ["--port", "19121"]) == 19121,
            "explicit custom pool endpoint cannot claim reserved addresses");
        check(new[] { "17", "0", "1,,2", "127.0.0.1:18012", "http://example.com", "1,2,17" }
            .All(value => Rejected(11, "--peer-seats", value)), "malformed peer identifiers rejected");
        check(Rejected(4, "--initial-width", "800") && Rejected(4, "--initial-height", "600") &&
            Rejected(4, "--initial-width", "800", "--initial-height", "600", "--initial-width", "900"),
            "incomplete or duplicate display arguments rejected");
        check(new[] { ("799", "600"), ("800", "599"), ("3841", "2160"), ("3840", "2161"), ("x", "600") }
            .All(size => Rejected(4, "--initial-width", size.Item1, "--initial-height", size.Item2)),
            "out-of-range and nonnumeric display dimensions rejected");
    }
}
