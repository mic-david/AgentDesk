using System.Globalization;
using AgentDesk.Core;

namespace AiDesktopSeat;

internal readonly record struct DesktopSize(int Width, int Height)
{
    internal static DesktopSize Parse(string[] args)
    {
        var width = SeatLaunchOptions.Option(args, "--initial-width");
        var height = SeatLaunchOptions.Option(args, "--initial-height");
        if (width == null && height == null) return new(1280, 800);
        if (!SeatLaunchOptions.TryInteger(width, out int w) || w is < 800 or > 3840 ||
            !SeatLaunchOptions.TryInteger(height, out int h) || h is < 600 or > 2160)
            throw new ArgumentException("Provide both --initial-width (800–3840) and --initial-height (600–2160).");
        return new(w, h);
    }
}

internal sealed record SeatLaunchOptions(int Number, int[] Peers, DesktopSize InitialSize, bool EnableFrameBufferRedirection)
{
    internal int ControllerPort => SeatAddress.Port(Number);

    internal static SeatLaunchOptions Parse(int number, string[] args)
    {
        if (number is < 1 or > SeatAddress.MaxSeats)
            throw new ArgumentException($"Choose a seat number between 1 and {SeatAddress.MaxSeats}.");
        ValidatePort(number, Option(args, "--controller-port"));
        var configured = Option(args, "--peer-seats");
        // Older callers only enrolled the four legacy endpoints. Additional ports require explicit enrollment.
        var peers = new SortedSet<int> { number };
        if (configured == null)
        {
            peers.UnionWith(Enumerable.Range(1, 4));
        }
        else if (configured.Length != 0)
        {
            foreach (var value in configured.Split(','))
            {
                if (!TryInteger(value, out int peer) || peer is < 1 or > SeatAddress.MaxSeats)
                    throw new ArgumentException("Invalid managed seat number in --peer-seats.");
                peers.Add(peer);
            }
        }
        return new(number, peers.ToArray(), DesktopSize.Parse(args), ParseFrameBufferRedirection(args));
    }

    internal static bool ParseFrameBufferRedirection(string[] args)
    {
        const string flag = "--enable-frame-buffer-redirection";
        int index = Array.FindIndex(args, arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        if (Array.FindIndex(args, index + 1, arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase)) >= 0 ||
            index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{flag} is a switch and takes no value.");
        return true;
    }

    internal static int HostPort(string seatId, bool pool, string[] args)
    {
        bool canonical = SeatAddress.TryNumber(seatId, out int number);
        string? managed = Option(args, "--controller-port"), legacy = Option(args, "--port");
        if (managed != null)
        {
            if (!canonical || legacy != null) throw new ArgumentException("Invalid managed controller address.");
            return ValidatePort(number, managed);
        }
        if (pool && canonical) return ValidatePort(number, legacy);
        if (pool && seatId.StartsWith("seat-", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(seatId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new ArgumentException("Use a canonical seat ID in the supported range.");
        if (legacy == null)
        {
            if (pool) throw new ArgumentException("An external seat alias requires an explicit --port.");
            return canonical ? SeatAddress.Port(number) : AiDesktopSeat.Core.SeatConstants.DefaultHttpPort;
        }
        if (!TryInteger(legacy, out int port) || port is < 1 or > 65535 ||
            pool && (port == 17900 || Enumerable.Range(1, SeatAddress.MaxSeats).Any(n => SeatAddress.Port(n) == port)))
            throw new ArgumentException("Invalid controller port for this seat.");
        return port;
    }

    internal static int ValidatePort(int number, string? text)
    {
        int expected = SeatAddress.Port(number);
        if (text != null && (!TryInteger(text, out int given) || given != expected))
            throw new ArgumentException($"The controller port for {SeatAddress.Id(number)} must be {expected}.");
        return expected;
    }

    internal static bool TryInteger(string? text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    internal static string? Option(string[] args, string name)
    {
        bool Match(string arg) => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase);
        int index = Array.FindIndex(args, Match);
        if (index < 0) return null;
        if (index != Array.FindLastIndex(args, Match) || index + 1 >= args.Length ||
            args[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"Provide one value for {name}.");
        return args[index + 1];
    }
}
