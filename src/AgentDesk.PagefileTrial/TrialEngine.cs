namespace AgentDesk.PagefileTrial;

internal sealed record TrialState(int Version, string MachineId, string[] Original, string Phase)
{
    public string OriginalKind { get; init; } = "MultiString";
    internal RegistrySetting OriginalSetting => new(OriginalKind, Original);
}
internal interface ITrialStore
{
    IDisposable Acquire();
    TrialState? Read();
    void Create(TrialState state);
    void Replace(TrialState state);
}

internal sealed record TrialResult(int ExitCode, string Status, string Detail, RegistrySetting? Current = null,
    CapacityReading? Observed = null, PagefilePlan? Projection = null);

internal static class TrialEngine
{
    internal static TrialResult Preview(IPagefilePolicy policy, Func<CapacityReading> measure)
    {
        var current = policy.Read();
        var now = measure();
        var plan = PagefilePlans.Evaluate(current, now);
        if (current.EqualsSetting(PagefilePlans.Target))
            return new(0, plan.ActiveAllocationInTargetRange ? "target-capacity-observed" : "configured-capacity-unverified",
                "Compare the measured active allocation and commit limit after a normal restart before testing capacity.", current, now, plan);
        return plan.CanApply
            ? new(0, "preview", "Read-only baseline and projected disk and commit-limit effects.", current, now, plan)
            : Blocked(current, now, plan);
    }

    internal static TrialResult Run(string command, bool elevated, Func<string> machineId, Func<ITrialStore> openStore,
        IPagefilePolicy policy, Func<CapacityReading> measure)
    {
        if (command == "preview") return Preview(policy, measure);
        if (command is not ("apply" or "restore")) return new(2, "usage", "Commands: preview | apply | restore");
        if (!elevated) return new(3, "elevation-required", "Use an administrator console in the approved maintenance window.");
        var machine = machineId();
        var store = openStore();
        using var held = store.Acquire();
        var saved = store.Read();
        if (saved != null && (saved.Version != 1 || saved.MachineId != machine || saved.OriginalKind != "MultiString" ||
            saved.Phase is not ("prepared" or "applied" or "restored") || !PagefilePlans.IsSupportedOriginal(saved.Original)))
            return new(4, "invalid-backup", "The backup does not match this machine or the supported original configurations.");
        var current = policy.Read();
        if (command == "restore")
        {
            if (saved == null) return new(4, "no-tracked-trial", "There is no recorded trial to restore.", current);
            if (saved.OriginalSetting.EqualsSetting(current))
            {
                if (saved.Phase != "restored") store.Replace(saved with { Phase = "restored" });
                return new(0, "already-restored", "The exact recorded array is already present and the trial is closed.", current);
            }
            if (saved.Phase == "restored" || !current.EqualsSetting(PagefilePlans.Target)) return Drift(current);
            policy.Change(PagefilePlans.Target, saved.OriginalSetting, () => { });
            current = policy.Read();
            if (!current.EqualsSetting(saved.OriginalSetting)) return Drift(current);
            store.Replace(saved with { Phase = "restored" });
            return new(0, "restored", "Original REG_MULTI_SZ read back. Restart normally in the maintenance window and remeasure.", current);
        }

        if (current.EqualsSetting(PagefilePlans.Target))
        {
            if (saved?.Phase == "prepared")
            {
                store.Replace(saved with { Phase = "applied" });
                return new(0, "recovered-applied", "Prepared trial found at the recorded target.", current);
            }
            return saved?.Phase == "applied"
                ? new(0, "already-applied", "The recorded trial target is already configured.", current)
                : new(0, "already-configured", "The target is already configured outside this active trial. No new change was made.", current);
        }
        if (saved != null && (saved.Phase == "applied" || !current.EqualsSetting(saved.OriginalSetting))) return Drift(current);
        var now = measure();
        var plan = PagefilePlans.Evaluate(current, now);
        if (!plan.CanApply) return Blocked(current, now, plan);
        if (saved == null)
        {
            saved = new(1, machine, [.. current.Values!], "prepared");
            store.Create(saved);
        }
        else if (saved.Phase == "restored")
        {
            saved = saved with { Phase = "prepared" };
            store.Replace(saved);
        }
        bool writeStarted = false;
        try
        {
            // Refresh the disk and active page-file readings after the journal has reached disk.
            now = measure();
            plan = PagefilePlans.Evaluate(current, now);
            if (!plan.CanApply)
            {
                store.Replace(saved with { Phase = "restored" });
                return Blocked(current, now, plan);
            }
            policy.Change(current, PagefilePlans.Target, () => writeStarted = true);
            current = policy.Read();
            if (!current.EqualsSetting(PagefilePlans.Target)) return Drift(current);
            store.Replace(saved with { Phase = "applied" });
            return new(0, "applied", "Target REG_MULTI_SZ read back. Restart normally in the maintenance window and verify actual capacity.",
                current, now, plan);
        }
        catch (ConflictException)
        {
            if (!writeStarted) store.Replace(saved with { Phase = "restored" });
            return Drift(policy.Read());
        }
        catch (Exception error) when (Recoverable(error))
        {
            try
            {
                if (!writeStarted)
                {
                    // A second registry read may also fail. Close the known-unwritten intent first.
                    store.Replace(saved with { Phase = "restored" });
                    return new(6, "apply-failed-before-write", error.Message);
                }
                current = policy.Read();
                if (current.EqualsSetting(PagefilePlans.Target))
                {
                    policy.Change(PagefilePlans.Target, saved.OriginalSetting, () => { });
                    current = policy.Read();
                }
                if (current.EqualsSetting(saved.OriginalSetting))
                {
                    store.Replace(saved with { Phase = "restored" });
                    return new(6, "apply-failed-original-verified", error.Message, current);
                }
            }
            catch (Exception recovery) when (Recoverable(recovery))
            { return new(6, "apply-failed-review-backup", $"{error.Message} Recovery: {recovery.Message}"); }
            return new(6, "apply-failed-review-backup", error.Message, current);
        }
    }

    internal static bool Recoverable(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Security.SecurityException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or OverflowException;
    private static TrialResult Drift(RegistrySetting current) => new(5, "external-change", "The registry value differs from the expected tracked array.", current);
    private static TrialResult Blocked(RegistrySetting current, CapacityReading now, PagefilePlan plan) =>
        new(4, "baseline-or-capacity-blocked", string.Join(" ", plan.Blocks), current, now, plan);
}
