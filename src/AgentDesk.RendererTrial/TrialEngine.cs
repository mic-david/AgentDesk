namespace AgentDesk.RendererTrial;

internal sealed record PolicyValue(string Kind, int? Dword)
{
    internal static readonly PolicyValue Absent = new("Absent", null);
    internal static readonly PolicyValue Software = new("DWord", 0);
    internal static readonly PolicyValue Hardware = new("DWord", 1);
    internal bool Supported => this == Absent || this == Software || this == Hardware;
}

internal interface IRendererPolicy
{
    PolicyValue Read();
    void Change(PolicyValue expected, PolicyValue desired, Action beforeWrite);
}

internal sealed class PolicyConflictException(string message) : IOException(message);

internal sealed record TrialState(int Version, string MachineId, bool HadValue, int? OriginalDword, string Phase)
{
    public string OriginalKind { get; init; } = HadValue ? "DWord" : "Absent";
    internal PolicyValue Original => new(OriginalKind, OriginalDword);
}

internal interface ITrialStore
{
    IDisposable Acquire();
    TrialState? Read();
    void Create(TrialState state);
    void Replace(TrialState state);
}

internal sealed record TrialResult(int ExitCode, string Status, string Detail, PolicyValue? Current = null);

internal static class TrialEngine
{
    internal static TrialResult Preview(IRendererPolicy policy)
    {
        var current = policy.Read();
        if (!current.Supported) return Unsupported(current);
        if (current == PolicyValue.Software)
            return new(0, "already-software", "The policy already selects Microsoft Basic Render Driver for remote sessions.", current);
        return new(0, "preview", "Proposed HKLM64 policy value: DWORD 0. The active rendering adapter is not measured by this preview.", current);
    }

    internal static TrialResult Run(string command, bool elevated, Func<string> machineId,
        Func<ITrialStore> openStore, IRendererPolicy policy)
    {
        if (command == "preview") return Preview(policy);
        if (command is not ("apply" or "restore")) return new(2, "usage", "Commands: preview | apply | restore");
        if (!elevated) return new(3, "elevation-required", "Open an administrator console to run this command.");

        var machine = machineId();
        var store = openStore();
        using var held = store.Acquire();
        var saved = store.Read();
        if (saved is not null && (saved.Version != 1 || saved.MachineId != machine ||
            saved.Phase is not ("prepared" or "applied" or "restored") ||
            saved.Original != (saved.HadValue ? PolicyValue.Hardware : PolicyValue.Absent)))
            return new(4, "invalid-backup", "The backup is inconsistent or belongs to another machine.");

        var current = policy.Read();
        if (command == "restore")
        {
            if (saved is null) return new(4, "no-tracked-trial", "There is no recorded trial to restore.", current);
            return Restore(policy, store, saved, current);
        }

        if (saved is null)
        {
            if (!current.Supported) return Unsupported(current);
            if (current == PolicyValue.Software)
                return new(0, "already-software", "The policy was already DWORD 0. No trial backup or policy change was made.", current);
            saved = new(1, machine, current != PolicyValue.Absent, current.Dword, "prepared");
            store.Create(saved);
        }
        else if (saved.Phase == "applied")
        {
            return current == PolicyValue.Software
                ? new(0, "already-applied", "The recorded trial is already applied. Its original backup is intact.", current)
                : Drift(current);
        }
        else if (saved.Phase == "prepared" && current == PolicyValue.Software)
        {
            // A prior process may have exited between registry verification and marking the journal applied.
            store.Replace(saved with { Phase = "applied" });
            return new(0, "recovered-applied", "The prepared trial has the target value. Its original backup is intact.", current);
        }
        else if (saved.Phase == "restored" && current == PolicyValue.Software)
            return new(0, "already-software", "The policy already has DWORD 0. The closed trial and its original backup were left intact.", current);
        else if (current != saved.Original) return Drift(current);
        else if (saved.Phase == "restored")
        {
            saved = saved with { Phase = "prepared" };
            store.Replace(saved);
        }

        var writeStarted = false;
        try
        {
            policy.Change(saved.Original, PolicyValue.Software, () => writeStarted = true);
            if (policy.Read() != PolicyValue.Software)
                throw new PolicyConflictException("The value changed before verification.");
            store.Replace(saved with { Phase = "applied" });
            return new(0, "applied", "DWORD 0 was written and read back. Schedule a manual normal restart before testing.", PolicyValue.Software);
        }
        catch (PolicyConflictException)
        {
            // A rejected compare never owned a value an external writer placed there.
            if (!writeStarted) store.Replace(saved with { Phase = "restored" });
            return Drift(policy.Read());
        }
        catch (Exception error) when (Recoverable(error))
        {
            // The OS or durable journal can fail after the registry operation took effect.
            try
            {
                if (!writeStarted)
                {
                    store.Replace(saved with { Phase = "restored" });
                    return new(6, "apply-failed-before-write", error.Message, policy.Read());
                }
                current = policy.Read();
                if (current == PolicyValue.Software) policy.Change(PolicyValue.Software, saved.Original, () => { });
                current = policy.Read();
                if (current == saved.Original)
                {
                    store.Replace(saved with { Phase = "restored" });
                    return new(6, "apply-failed-original-verified", error.Message, current);
                }
            }
            catch (Exception recovery) when (Recoverable(recovery))
            {
                return new(6, "apply-failed-review-backup", $"{error.Message} Recovery: {recovery.Message}");
            }
            return new(6, "apply-failed-review-backup", error.Message, current);
        }
    }

    private static TrialResult Restore(IRendererPolicy policy, ITrialStore store, TrialState saved, PolicyValue current)
    {
        if (current == saved.Original)
        {
            if (saved.Phase != "restored") store.Replace(saved with { Phase = "restored" });
            return new(0, "already-restored", "The recorded original value is present and the trial is closed.", current);
        }
        if (saved.Phase == "restored" || current != PolicyValue.Software) return Drift(current);
        try
        {
            policy.Change(PolicyValue.Software, saved.Original, () => { });
            current = policy.Read();
            if (current != saved.Original) return Drift(current);
            store.Replace(saved with { Phase = "restored" });
            return new(0, "restored", "The original value was read back. Schedule a manual normal restart to test the restored configuration.", current);
        }
        catch (PolicyConflictException) { return Drift(policy.Read()); }
    }

    internal static bool Recoverable(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or System.ComponentModel.Win32Exception
        or System.Text.Json.JsonException or InvalidDataException;
    private static TrialResult Unsupported(PolicyValue value) => new(4, "unsupported-value", "Only an absent value, DWORD 0, and DWORD 1 are supported.", value);
    private static TrialResult Drift(PolicyValue current) => new(5, "external-change", "The policy no longer matches the recorded trial. Check the policy owner and backup before continuing.", current);
}
