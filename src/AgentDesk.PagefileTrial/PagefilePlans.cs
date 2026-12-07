using System.Globalization;

namespace AgentDesk.PagefileTrial;

internal sealed record RegistrySetting(string Kind, string[]? Values)
{
    internal bool EqualsSetting(RegistrySetting other) => Kind == other.Kind &&
        (Values is null ? other.Values is null : other.Values is not null && Values.SequenceEqual(other.Values, StringComparer.Ordinal));
}

internal sealed record Estimate(ulong AdditionalDiskBytes, ulong? RemainingDiskBytes,
    ulong PredictedCommitLimitIncreaseBytes, ulong? PredictedCommitLimitBytes);
internal sealed record PagefilePlan(bool CanApply, bool ActiveAllocationInTargetRange, string[] Blocks,
    string MeasurementBasis, string GrowthTradeoff, Estimate? AtInitialSize, Estimate? AtMaximumSize);

internal static class PagefilePlans
{
    internal const ulong MiB = 1UL << 20;
    internal const ulong GiB = 1UL << 30;
    internal const uint InitialMiB = 36864, MaximumMiB = 49152;
    internal const string CanonicalPath = @"C:\pagefile.sys";
    internal static RegistrySetting Target => new("MultiString", [@"C:\pagefile.sys 36864 49152"]);

    internal static bool IsSupportedOriginal(string[]? original)
        => original is { Length: 1 } && TryOriginal(original[0], out _, out _);

    private static bool TryOriginal(string? value, out uint initial, out uint maximum)
    {
        initial = maximum = 0;
        if (string.Equals(value, @"?:\pagefile.sys", StringComparison.OrdinalIgnoreCase)) return true;
        if (value is null) return false;
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !string.Equals(parts[0], CanonicalPath, StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out initial) ||
            !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out maximum)) return false;
        return initial == 0 && maximum == 0 || initial > 0 && maximum >= initial &&
            initial <= InitialMiB && maximum <= MaximumMiB && (initial != InitialMiB || maximum != MaximumMiB);
    }

    internal static PagefilePlan Evaluate(RegistrySetting setting, CapacityReading now)
    {
        List<string> blocks = [];
        bool target = setting.EqualsSetting(Target);
        bool single = now.Pagefiles.Length == 1 && string.Equals(now.Pagefiles[0].Path, CanonicalPath, StringComparison.OrdinalIgnoreCase);
        ulong allocated = single ? now.Pagefiles[0].AllocatedBytes : 0;
        const string tradeoff = "A system-managed page file could grow beyond 48 GiB. The trial imposes an explicit 48 GiB maximum.";
        if (target)
            return new(false, single && allocated >= InitialMiB * MiB && allocated <= MaximumMiB * MiB, [],
                "The registry already specifies the trial sizes. See observed for the actual current allocation and commit limit.", tradeoff, null, null);
        if (setting.Kind != "MultiString" || !IsSupportedOriginal(setting.Values))
            blocks.Add("Unsupported original configuration, multiple paths, or an original explicit size would be reduced.");
        if (!single) blocks.Add("Expected exactly one active C:\\pagefile.sys.");
        if (single && allocated != 20480 * MiB)
            blocks.Add("The baseline measurement changed. This trial requires a 20480 MiB active page file.");
        if (single && setting.Values is [var value] && TryOriginal(value, out uint initial, out uint maximum) &&
            maximum > 0 && (allocated < initial * MiB || allocated > maximum * MiB))
            blocks.Add("Active allocation is inconsistent with the original numeric bounds. Check for a pending change.");
        if (now.PhysicalBytes == 0 || now.CommitLimitBytes == 0 || now.CommitBytes > now.CommitLimitBytes)
            blocks.Add("Performance measurements are incomplete or inconsistent.");
        Estimate? atInitial = single ? Project(InitialMiB * MiB, allocated, now) : null;
        Estimate? atMaximum = single ? Project(MaximumMiB * MiB, allocated, now) : null;
        if (single && atInitial?.RemainingDiskBytes is (null or < 16 * GiB)) blocks.Add("Less than 16 GiB would remain after the initial allocation.");
        if (single && atMaximum?.RemainingDiskBytes is (null or < 8 * GiB)) blocks.Add("Less than 8 GiB would remain at the maximum allocation.");
        return new(blocks.Count == 0, false,
            blocks.ToArray(), "All projections assume other disk and commit-limit factors remain constant. Observe actual capacity again after restart.",
            tradeoff, atInitial, atMaximum);
    }

    private static Estimate Project(ulong planned, ulong active, CapacityReading now)
    {
        ulong extra = planned > active ? planned - active : 0;
        return new(extra, now.DiskFreeBytes >= extra ? now.DiskFreeBytes - extra : null, extra,
            ulong.MaxValue - now.CommitLimitBytes >= extra ? now.CommitLimitBytes + extra : null);
    }
}
