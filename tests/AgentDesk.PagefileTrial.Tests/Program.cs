using System.Text;
using AgentDesk.PagefileTrial;

namespace AgentDesk.PagefileTrial.Tests;

internal static class Program
{
    const ulong GiB = PagefilePlans.GiB;
    static readonly RegistrySetting Auto = new("MultiString", [@"?:\pagefile.sys"]);
    static readonly CapacityReading Baseline = new([new(@"C:\pagefile.sys", 20 * GiB, 300 * PagefilePlans.MiB, 480 * PagefilePlans.MiB)],
        39 * GiB, 44 * GiB, 40 * GiB, 24 * GiB, 5 * GiB, 39 * GiB, DateTimeOffset.UtcNow);
    static int checks;
    static void Check(string description, bool ok) { if (!ok) throw new Exception("FAIL " + description); checks++; }

    internal static int Main()
    {
        var preview = new Fixture(Auto);
        var result = preview.Run("preview");
        Check("preview uses no store or write", result.ExitCode == 0 && preview.Store.Opens == 0 && preview.Policy.Writes == 0);
        Check("byte-accurate initial projection", result.Projection?.AtInitialSize == new Estimate(16 * GiB, 23 * GiB, 16 * GiB, 60 * GiB));
        Check("byte-accurate maximum projection", result.Projection?.AtMaximumSize == new Estimate(28 * GiB, 11 * GiB, 28 * GiB, 72 * GiB));
        foreach (var original in new[] { Auto, new("MultiString", [@"c:\PAGEFILE.SYS 0 0"]), new("MultiString", [@"c:\pagefile.SYS  020480 40960"]) })
        {
            var f = new Fixture(original);
            Check("supported source applied", f.Run("apply").Status == "applied" && f.Store.Saved!.OriginalSetting.EqualsSetting(original));
            Check("repeat retains first backup", f.Run("apply").Status == "already-applied" && f.Store.Creates == 1);
            Check("restore exact original including spelling and whitespace", f.Run("restore").Status == "restored" && f.Policy.Value.EqualsSetting(original));
            Check("idempotent restore", f.Run("restore").Status == "already-restored" && f.Policy.Writes == 2);
            f.Policy.Value = PagefilePlans.Target;
            Check("completed trial cannot restore unrelated target", f.Run("restore").ExitCode == 5 && f.Policy.Writes == 2);
        }
        foreach (var unsupported in new RegistrySetting[] {
            new("Absent",null), new("REG_TYPE_1",null), new("MultiString",[]), new("MultiString",[@"C:\pagefile.sys 0 0",@"D:\pagefile.sys 0 0"]),
            new("MultiString",[@"D:\pagefile.sys 0 0"]), new("MultiString",[@"C:\pagefile.sys 20000 72000"]),
            new("MultiString",[@"C:\pagefile.sys 40000 40000"]), new("MultiString",[@"C:\pagefile.sys 0 8"]),
            new("MultiString",[@"C:\pagefile.sys 20480 2"]), new("MultiString",[@"C:\pagefile.sys 999999999999999 8"]) })
        {
            var f = new Fixture(unsupported);
            Check("unsupported original refused before backup", f.Run("apply").ExitCode == 4 && f.Store.Creates == 0 && f.Policy.Writes == 0);
        }
        var pending = new Fixture(new("MultiString", [@"C:\pagefile.sys 4096 8192"]));
        Check("inconsistent numeric active state refused", pending.Run("apply").ExitCode == 4);
        foreach (var changed in new[] { Baseline with { DiskFreeBytes = 36 * GiB - 1 },
            Baseline with { DiskFreeBytes = 12 * GiB }, Baseline with { Pagefiles = [] },
            Baseline with { Pagefiles = [Baseline.Pagefiles[0], new(@"D:\pagefile.sys", GiB, 0, 0)] },
            Baseline with { Pagefiles = [Baseline.Pagefiles[0] with { AllocatedBytes = 21 * GiB }] },
            Baseline with { Pagefiles = [Baseline.Pagefiles[0] with { Path = @"D:\pagefile.sys" }] } })
        {
            var f = new Fixture(Auto) { Measure = () => changed };
            Check("unsafe current system refused", f.Run("apply").ExitCode == 4 && f.Store.Creates == 0 && f.Policy.Writes == 0);
        }
        var minimum = new Fixture(Auto) { Measure = () => Baseline with { DiskFreeBytes = 36 * GiB } };
        Check("exact disk safety threshold", minimum.Run("apply").Status == "applied");
        var calls = 0;
        var freeChanged = new Fixture(Auto) { Measure = () => calls++ == 0 ? Baseline : Baseline with { DiskFreeBytes = 30 * GiB } };
        Check("fresh disk guard after journal", freeChanged.Run("apply").ExitCode == 4 && freeChanged.Store.Saved!.Phase == "restored" && freeChanged.Policy.Writes == 0);
        var unavailable = new Fixture(Auto);
        var samples = 0;
        unavailable.Measure = () => {
            if (++samples == 1) return Baseline;
            unavailable.Policy.FailRead = true;
            throw new IOException("refresh failed");
        };
        Check("failed resample closes known-unwritten intent even if registry becomes unreadable",
            unavailable.Run("apply").Status == "apply-failed-before-write" && unavailable.Store.Saved!.Phase == "restored");
        unavailable.Policy.FailRead = false;
        unavailable.Policy.Value = PagefilePlans.Target;
        Check("unwritten intent cannot roll back future external target", unavailable.Run("restore").ExitCode == 5 && unavailable.Policy.Writes == 0);
        var denied = new Fixture(Auto) { Measure = () => throw new Exception("unauthorized measure") };
        Check("nonadmin apply and restore denied before reads", denied.Run("apply", false).ExitCode == 3 && denied.Run("restore", false).ExitCode == 3 &&
            denied.Store.Opens == 0 && denied.Policy.Reads == 0);
        var target = new Fixture(PagefilePlans.Target);
        Check("untracked target not newly applied", target.Run("apply").Status == "already-configured" && target.Store.Creates == 0);
        Check("untracked restore refused", target.Run("restore").Status == "no-tracked-trial" && target.Policy.Writes == 0);
        Check("configured target before reboot not treated as active", target.Run("preview").Status == "configured-capacity-unverified");
        target.Measure = () => Baseline with { Pagefiles = [Baseline.Pagefiles[0] with { AllocatedBytes = 38 * GiB }] };
        var postBoot = target.Run("preview");
        Check("after boot reports actual allocation only", postBoot.Status == "target-capacity-observed" && postBoot.Projection!.AtInitialSize is null && postBoot.Projection.Blocks.Length == 0);
        var backupFailure = new Fixture(Auto) { Store = { FailCreate = true } };
        Check("backup failure prevents registry writes", backupFailure.Run("apply").ExitCode == 6 && backupFailure.Policy.Writes == 0);
        var writeFailure = new Fixture(Auto) { Policy = { FailAfterChange = true } };
        Check("post-write failure restores exact baseline", writeFailure.Run("apply").Status == "apply-failed-original-verified" &&
            writeFailure.Policy.Value.EqualsSetting(Auto) && writeFailure.Store.Saved!.Phase == "restored");
        var lostPhase = new Fixture(Auto) { Store = { FailApplied = true } };
        Check("post-verification journal failure rolls back", lostPhase.Run("apply").Status == "apply-failed-original-verified" && lostPhase.Policy.Value.EqualsSetting(Auto));
        var race = new Fixture(Auto) { Policy = { ExternalBeforeWrite = PagefilePlans.Target } };
        Check("external target at last compare not adopted", race.Run("apply").ExitCode == 5 && race.Store.Saved!.Phase == "restored" &&
            race.Run("restore").ExitCode == 5 && race.Policy.Writes == 0);
        var drift = new Fixture(Auto);
        drift.Run("apply");
        drift.Policy.Value = new("MultiString", [@"c:\PAGEFILE.SYS 36864 49152"]);
        Check("case-only external registry change refused", drift.Run("restore").ExitCode == 5 && drift.Policy.Writes == 1);
        drift.Policy.Value = Auto;
        Check("external restoration reconciled", drift.Run("restore").Status == "already-restored");
        target.Store.Saved = new(1, "another-machine", Auto.Values!, "applied");
        Check("foreign backup refused", target.Run("restore").Status == "invalid-backup");
        target.Store.Saved = new(1, "machine", Auto.Values!, "prepared");
        Check("crash after registry write reconciled", target.Run("apply").Status == "recovered-applied" && target.Store.Creates == 0);
        target.Measure = () => throw new Exception("restore should work after actual page file size changed");
        target.Policy.FailAfterChange = true;
        Check("restore failure keeps recoverable record", target.Run("restore").ExitCode == 6 && target.Store.Saved.Phase == "applied");
        Check("restore retry verifies exact saved value", target.Run("restore").Status == "already-restored");
        var multi = Encoding.Unicode.GetBytes("one\0two\0\0");
        Check("REG_MULTI_SZ lossless order", WindowsPolicy.Decode(multi).EqualsSetting(new("MultiString", ["one","two"])));
        Check("malformed termination rejected", WindowsPolicy.Decode(Encoding.Unicode.GetBytes("one\0")).Kind == "MalformedMultiString");
        Check("interior null terminator rejected", WindowsPolicy.Decode(Encoding.Unicode.GetBytes("one\0\0two\0\0")).Kind == "MalformedMultiString");
        WindowsTrialStoreTests.Run();
        Console.WriteLine($"PASS {checks} pagefile transaction and capacity checks plus WindowsTrialStore tests");
        return 0;
    }

    sealed class Fixture(RegistrySetting original)
    {
        internal readonly FakePolicy Policy = new(original);
        internal readonly FakeStore Store = new();
        internal Func<CapacityReading> Measure = () => Baseline;
        internal TrialResult Run(string command, bool elevated = true)
        {
            try { return TrialEngine.Run(command, elevated, () => elevated ? "machine" : throw new Exception("nonadmin identity read"), () => Store, Policy, Measure); }
            catch (IOException ex) { return new(6, "operation-incomplete", ex.Message); }
        }
    }

    sealed class FakePolicy(RegistrySetting initial) : IPagefilePolicy
    {
        internal RegistrySetting Value = initial;
        internal RegistrySetting? ExternalBeforeWrite;
        internal bool FailAfterChange, FailRead;
        internal int Writes, Reads;
        public RegistrySetting Read() { Reads++; return FailRead ? throw new IOException("read failed") : Value; }
        public void Change(RegistrySetting expected, RegistrySetting desired, Action beforeWrite)
        {
            if (ExternalBeforeWrite is { } external) { Value = external; ExternalBeforeWrite = null; }
            if (!Value.EqualsSetting(expected)) throw new ConflictException("compare failure");
            beforeWrite();
            Writes++;
            Value = desired;
            if (FailAfterChange) { FailAfterChange = false; throw new IOException("flush failure"); }
        }
    }

    sealed class FakeStore : ITrialStore, IDisposable
    {
        internal TrialState? Saved;
        internal bool FailCreate, FailApplied;
        internal int Opens, Creates;
        public IDisposable Acquire() { Opens++; return this; }
        public void Dispose() { }
        public TrialState? Read() => Saved;
        public void Create(TrialState value)
        {
            if (FailCreate || Saved is not null) throw new IOException("backup creation failure");
            Creates++;
            Saved = value;
        }
        public void Replace(TrialState value)
        {
            if (FailApplied && value.Phase == "applied") throw new IOException("journal failure");
            if (!Saved!.OriginalSetting.EqualsSetting(value.OriginalSetting)) throw new Exception("initial snapshot was replaced");
            Saved = value;
        }
    }
}
