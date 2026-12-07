using AgentDesk.RendererTrial;

namespace AgentDesk.RendererTrial.Tests;

internal static class Program
{
    private const string Machine = "S-1-5-21-11-12-13";
    private static int passed;

    internal static int Main()
    {
        foreach (var original in new[] { PolicyValue.Absent, PolicyValue.Hardware })
        {
            var f = new Fixture(original);
            Check("preview is read-only", f.Run("preview").ExitCode == 0 && f.Store.Opens == 0 && f.Policy.Writes == 0);
            Check("apply records original and sets target", f.Run("apply").Status == "applied" && f.Store.State!.Original == original
                && f.Store.State.Phase == "applied" && f.Policy.Value == PolicyValue.Software);
            Check("repeat does not overwrite backup", f.Run("apply").Status == "already-applied" && f.Store.Creates == 1 && f.Policy.Writes == 1);
            Check("restore verifies original", f.Run("restore").Status == "restored" && f.Policy.Value == original);
            Check("idempotent restore", f.Run("restore").Status == "already-restored" && f.Policy.Writes == 2);
            f.Policy.Value = PolicyValue.Software;
            Check("closed trial leaves external zero alone", f.Run("restore").ExitCode == 5 && f.Policy.Writes == 2);
            Check("new apply leaves independently set zero and closed backup intact", f.Run("apply").Status == "already-software" &&
                f.Store.State!.Original == original && f.Store.State.Phase == "restored" && f.Store.Creates == 1);
            f.Policy.Value = original;
            Check("explicit new trial reuses same exact baseline", f.Run("apply").Status == "applied" && f.Store.Creates == 1);
        }
        var zero = new Fixture(PolicyValue.Software);
        Check("untracked zero makes no backup", zero.Run("apply").Status == "already-software" && zero.Store.State is null && zero.Policy.Writes == 0);
        Check("restore without tracked value", zero.Run("restore").Status == "no-tracked-trial" && zero.Policy.Writes == 0);
        foreach (var value in new[] { new PolicyValue("REG_TYPE_11", null), new("REG_TYPE_0", null), new("DWord", 2), new("DWord", -1) })
        {
            var f = new Fixture(value);
            Check("unsupported value rejected", f.Run("apply").ExitCode == 4 && f.Store.Creates == 0 && f.Policy.Writes == 0);
        }
        var denied = new Fixture(PolicyValue.Hardware);
        Check("apply elevation before store, machine ID or policy access", denied.Run("apply", false).ExitCode == 3 && denied.Store.Opens == 0 && denied.Policy.Reads == 0);
        Check("restore elevation before access", denied.Run("restore", false).ExitCode == 3 && denied.Store.Opens == 0 && denied.Policy.Reads == 0);
        var backup = new Fixture(PolicyValue.Hardware) { Store = { FailCreate = true } };
        Check("failed initial backup prevents writing", backup.Run("apply").ExitCode == 6 && backup.Policy.Writes == 0);
        var rollback = new Fixture(PolicyValue.Absent) { Policy = { FailAfterWriteOnce = true } };
        Check("failure after registry write rolls back", rollback.Run("apply").Status == "apply-failed-original-verified"
            && rollback.Policy.Value == PolicyValue.Absent && rollback.Store.State!.Original == PolicyValue.Absent);
        var journal = new Fixture(PolicyValue.Hardware) { Store = { FailOnApplied = true } };
        Check("journal mark failure after verified write rolls back", journal.Run("apply").Status == "apply-failed-original-verified"
            && journal.Policy.Value == PolicyValue.Hardware && journal.Store.State!.Original == PolicyValue.Hardware);
        var partial = new Fixture(PolicyValue.Software);
        partial.Store.State = new(1, Machine, false, null, "prepared");
        Check("reconcile buffered journal after crash", partial.Run("apply").Status == "recovered-applied" && partial.Policy.Writes == 0);
        Check("restore after recovery", partial.Run("restore").Status == "restored" && partial.Policy.Value == PolicyValue.Absent);
        var bad = new Fixture(PolicyValue.Absent);
        bad.Store.State = new(1, "foreign", true, 1, "applied");
        Check("foreign journal rejected", bad.Run("restore").Status == "invalid-backup" && bad.Policy.Writes == 0);
        bad.Store.State = new(1, Machine, false, 1, "prepared");
        Check("inconsistent journal rejected", bad.Run("apply").Status == "invalid-backup" && bad.Policy.Writes == 0);
        var drift = new Fixture(PolicyValue.Hardware);
        drift.Run("apply");
        drift.Policy.Value = new("DWord", 8);
        Check("external drift untouched", drift.Run("restore").ExitCode == 5 && drift.Policy.Writes == 1);
        drift.Policy.Value = PolicyValue.Hardware;
        Check("external return to original closes trial", drift.Run("restore").Status == "already-restored" && drift.Policy.Writes == 1);
        var race = new Fixture(PolicyValue.Absent) { Policy = { ExternalBeforeWrite = PolicyValue.Software } };
        Check("known pre-write conflict closes journal", race.Run("apply").ExitCode == 5 && race.Store.State!.Phase == "restored");
        Check("restore does not acquire external zero", race.Run("restore").ExitCode == 5 && race.Policy.Writes == 0);
        var restoreFailure = new Fixture(PolicyValue.Hardware);
        restoreFailure.Run("apply");
        restoreFailure.Policy.FailAfterWriteOnce = true;
        Check("failed restore leaves recoverable journal", restoreFailure.Run("restore").ExitCode == 6 && restoreFailure.Store.State!.Phase == "applied");
        Check("repeated restore reconciles actual original", restoreFailure.Run("restore").Status == "already-restored" && restoreFailure.Policy.Writes == 2);
        WindowsTrialStoreTests.Run();
        Console.WriteLine($"PASS {passed} transaction checks plus WindowsTrialStore security tests");
        return 0;
    }

    private static void Check(string name, bool condition)
    {
        if (!condition) throw new Exception("FAIL " + name);
        passed++;
    }

    private sealed class Fixture(PolicyValue initial)
    {
        public readonly FakeStore Store = new();
        public readonly FakePolicy Policy = new(initial);
        internal TrialResult Run(string command, bool elevated = true)
        {
            try
            {
                return TrialEngine.Run(command, elevated, () => elevated ? Machine : throw new Exception("nonadmin identity read"),
                    () => Store, Policy);
            }
            catch (IOException error) { return new(6, "operation-incomplete", error.Message); }
        }
    }

    private sealed class FakePolicy(PolicyValue initial) : IRendererPolicy
    {
        public PolicyValue Value = initial;
        public PolicyValue? ExternalBeforeWrite;
        public int Writes, Reads;
        public bool FailAfterWriteOnce;
        public PolicyValue Read() { Reads++; return Value; }
        public void Change(PolicyValue expected, PolicyValue desired, Action beforeWrite)
        {
            if (ExternalBeforeWrite is { } replacement) { Value = replacement; ExternalBeforeWrite = null; }
            if (Value != expected) throw new PolicyConflictException("External change");
            beforeWrite();
            Writes++;
            Value = desired;
            if (FailAfterWriteOnce) { FailAfterWriteOnce = false; throw new IOException("Flush failed"); }
        }
    }

    private sealed class FakeStore : ITrialStore, IDisposable
    {
        public TrialState? State;
        public int Opens, Creates;
        public bool FailCreate, FailOnApplied;
        public IDisposable Acquire() { Opens++; return this; }
        public void Dispose() { }
        public TrialState? Read() => State;
        public void Create(TrialState state)
        {
            if (FailCreate || State is not null) throw new IOException("Could not create initial backup");
            Creates++;
            State = state;
        }
        public void Replace(TrialState state)
        {
            if (FailOnApplied && state.Phase == "applied") throw new IOException("Could not mark applied");
            if (State?.Original != state.Original) throw new Exception("Original baseline replaced");
            State = state;
        }
    }
}
