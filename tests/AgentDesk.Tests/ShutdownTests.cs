using System.Globalization;
using System.Text.Json;
using AgentDesk.Core;

static partial class Tests
{
    class ShutdownPeer : Fake, ISeatShutdownBackend
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Release;
        public readonly List<(string SeatId, BackendInfo Target)> Shutdowns = [];
        public bool LoseReceipt;

        public async Task ShutdownAsync(SeatConfig seat, BackendInfo expected)
        {
            Shutdowns.Add((seat.Id, expected));
            Entered.TrySetResult();
            if (Release != null) await Release.Task;
            if (LoseReceipt) throw new IOException("Lost the workstation's logoff receipt.");
            Offline.Add(seat.Id);
        }
    }

    sealed class ShutdownWakePeer : ShutdownPeer, IAgentWakeBackend
    {
        public Task<BackendInfo> VerifyReadyAsync(SeatConfig seat, string expectedIdentity) => ProbeAsync(seat);
        public Task<BackendInfo> AwaitUnlockAsync(SeatConfig seat, string expectedIdentity, CancellationToken stop) =>
            throw new InvalidOperationException("An unlock was not requested in this fixture.");
    }

    static BackendInfo ShutdownIncarnation(string id, int session = 2, int agentPid = 1501)
    {
        // The final tick is significant. JSON numbers on the browser side cannot represent it exactly.
        var birth = DateTime.UnixEpoch.Ticks + agentPid;
        return new($"{id}/S-1-5-21-1-2-3-1001/1/{session}/{agentPid}/{birth}", session, 1280, 800,
            ["screenshot", "keyboard_type", "native_login", "seat_shutdown"], ControllerPid: 1401,
            ControllerInstance: Guid.NewGuid().ToString("N"), AgentPid: agentPid, AgentStartUtcTicks: birth);
    }

    sealed class ShutdownFixture : IDisposable
    {
        public readonly string Dir = Directory.CreateTempSubdirectory("agentdesk-shutdown-").FullName;
        public readonly ShutdownPeer Backend;
        public readonly SeatConfig[] Configs;
        public Pool Pool;

        public ShutdownFixture(int count = 1, bool withWake = false)
        {
            Backend = withWake ? new ShutdownWakePeer() : new ShutdownPeer();
            Configs = Enumerable.Range(1, count).Select(n => new SeatConfig(SeatAddress.Id(n),
                $"http://127.0.0.1:{SeatAddress.Port(n)}")).ToArray();
            for (var i = 0; i < count; i++)
                Backend.Reports[Configs[i].Id] = ShutdownIncarnation(Configs[i].Id, 2 + i, 1501 + i);
            Pool = new(Dir, Configs, Backend);
        }

        public JsonElement Card => Pool.Snapshot("owner").GetProperty("seats")[0];
        public static ShutdownTarget Target(JsonElement card) =>
            card.GetProperty("shutdownTarget").Deserialize<ShutdownTarget>(DeskJson.Options)!;
        public Task Close(JsonElement card) => Pool.ShutdownAsync(Configs[0].Id, null, Gen(card), Target(card));
        public JsonElement Acquire() => Pool.Acquire(new("client", "agent", "isolated shutdown test"));
        public string Status(JsonElement task) => Str(Pool.Status(Str(task,"taskId"), Str(task,"leaseToken")), "status");
        public void Dispose() { Pool.Dispose(); Directory.Delete(Dir, true); }
    }

    static async Task ShutdownFences()
    {
        using var f = new ShutdownFixture();
        await f.Pool.RefreshAsync();
        var card = f.Card;
        var original = f.Backend.Reports["seat-01"];
        Check(card.GetProperty("canShutdown").GetBoolean() && ShutdownFixture.Target(card).AgentStartUtcTicks ==
            original.AgentStartUtcTicks!.Value.ToString(CultureInfo.InvariantCulture), "The close confirmation lost the original birth ticks.");
        f.Backend.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = f.Close(card);
        await f.Backend.Entered.Task;
        try
        {
            Check(Str(f.Card, "shutdownStatus") == "closing" && !f.Card.GetProperty("canShutdown").GetBoolean(),
                "A second close was offered before the reported Windows operation finished.");
            await Rejected(() => f.Close(card), 409);
            var queued = f.Acquire();
            Check(Str(queued, "status") == "queued", "Acquire assigned a desktop during logoff.");
            f.Backend.Release.SetResult();
            await closing;
            var closed = f.Card;
            Check(!closed.GetProperty("online").GetBoolean() && closed.GetProperty("lastSessionId").ValueKind == JsonValueKind.Null &&
                  closed.GetProperty("taskId").ValueKind == JsonValueKind.Null && f.Status(queued) == "queued",
                "Confirmed close retained an actionable session or assigned the queued task.");
            Check(f.Backend.Shutdowns.Count == 1 && f.Backend.Shutdowns[0] == ("seat-01", original),
                "Shutdown was sent twice or to a substituted controller.");

            f.Backend.Offline.Remove("seat-01");
            await f.Pool.RefreshAsync();
            Check(f.Status(queued) == "queued" && !f.Card.GetProperty("canShutdown").GetBoolean(),
                "One stale observation resurrected the child with a confirmed logoff.");
            f.Backend.Reports["seat-01"] = ShutdownIncarnation("seat-01", 3, 1509);
            await f.Pool.RefreshAsync();
            Check(f.Status(queued) == "running", "A freshly enrolled independent child could not serve queued work.");
        }
        finally { f.Backend.Release.TrySetResult(); await closing; }
    }

    static async Task ShutdownRecovery()
    {
        using var f = new ShutdownFixture();
        await f.Pool.RefreshAsync();
        var original = f.Backend.Reports["seat-01"];
        f.Backend.LoseReceipt = true;
        f.Backend.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = f.Close(f.Card);
        await f.Backend.Entered.Task;
        try
        {
            // Copy the durable state while native logoff is outstanding, exactly as an interrupted broker left it.
            using var restarted = new ShutdownFixture();
            restarted.Pool.Dispose();
            File.Copy(Path.Combine(f.Dir, "pool.json"), Path.Combine(restarted.Dir, "pool.json"), true);
            restarted.Backend.Reports["seat-01"] = original;
            restarted.Pool = new(restarted.Dir, restarted.Configs, restarted.Backend);
            await restarted.Pool.RefreshAsync();
            Check(Str(restarted.Card, "shutdownStatus") == "needs_attention" && restarted.Backend.Shutdowns.Count == 0 &&
                  Str(restarted.Acquire(), "status") == "queued",
                "An interrupted shutdown was replayed, treated as complete, or reassigned after restart.");
        }
        finally { f.Backend.Release.TrySetResult(); }
        await Rejected(() => close, 503);
        await f.Pool.RefreshAsync();
        Check(Str(f.Card, "shutdownStatus") == "needs_attention" && f.Card.GetProperty("lastSessionId").GetInt32() == original.SessionId,
            "Lost receipt discarded the original session evidence.");
        var pending = f.Acquire();
        f.Backend.Reports["seat-01"] = ShutdownIncarnation("seat-01", 3, 1511);
        await f.Pool.RefreshAsync();
        Check(!f.Card.GetProperty("canShutdown").GetBoolean() && f.Status(pending) == "queued" && f.Backend.Shutdowns.Count == 1,
            "A changed endpoint received a retry or a lease during an uncertain logoff.");
        f.Backend.Reports["seat-01"] = original;
        await f.Pool.RefreshAsync();
        Check(f.Card.GetProperty("canShutdown").GetBoolean(), "The exact original peer could not be explicitly reconfirmed.");
        f.Backend.LoseReceipt = false;
        await f.Close(f.Card);
        Check(f.Backend.Shutdowns.Count == 2 && !f.Card.GetProperty("online").GetBoolean() && f.Status(pending) == "queued",
            "Confirmed retry failed to resolve the original closure.");
    }

    static async Task ShutdownTargetGuards()
    {
        using var f = new ShutdownFixture(2);
        await f.Pool.RefreshAsync();
        var original = f.Card;
        var target = ShutdownFixture.Target(original);
        await Rejected(() => f.Pool.ShutdownAsync("seat-01", null, Gen(original) + 1, target), 409);
        await Rejected(() => f.Pool.ShutdownAsync("seat-01", null, Gen(original), target with { AgentPid = target.AgentPid + 1 }), 409);
        // A controller can change after confirmation and before the next scheduled refresh.
        var replacement = f.Backend.Reports["seat-01"] with { ControllerInstance = Guid.NewGuid().ToString("N") };
        f.Backend.ProbeInstead = seat => seat.Id == "seat-01" ? Task.FromResult(replacement) : null;
        await Rejected(() => f.Close(original), 409);
        Check(f.Backend.Shutdowns.Count == 0, "A stale confirmation reached the native close command before revalidation.");
        f.Backend.ProbeInstead = null;
        var registered = f.Backend.Reports["seat-01"];
        f.Backend.Reports["seat-01"] = registered with { Capabilities = ["screenshot"] };
        await f.Pool.RefreshAsync();
        Check(!f.Card.GetProperty("canShutdown").GetBoolean(), "Legacy controller without guarded logoff offered a close command.");
        f.Backend.Reports["seat-01"] = replacement;
        await f.Pool.RefreshAsync();
        await Rejected(() => f.Pool.ShutdownAsync("seat-01", null, Gen(f.Card), target), 409);
        target = ShutdownFixture.Target(f.Card);
        var other = f.Backend.Reports["seat-02"];
        f.Backend.Reports["seat-02"] = ShutdownIncarnation("seat-02", target.SessionId, 1550);
        await f.Pool.RefreshAsync();
        Check(!f.Card.GetProperty("canShutdown").GetBoolean(), "An ambiguous Windows session was offered for logoff.");
        await Rejected(() => f.Pool.ShutdownAsync("seat-01", null, Gen(f.Card), target), 409);
        f.Backend.Reports["seat-02"] = other;
        await f.Pool.RefreshAsync();
        await f.Pool.NativeLoginAsync("seat-01", null, Gen(f.Card), "owner", true);
        Check(!f.Card.GetProperty("canShutdown").GetBoolean(), "Operator-controlled Windows login could be closed.");
        await Rejected(() => f.Pool.ShutdownAsync("seat-01", null, Gen(f.Card), target), 409);
        await f.Pool.NativeLoginAsync("seat-01", null, Gen(f.Card), "owner", false);
        var task = f.Acquire();
        Check(Str(task,"seatId") == "seat-01" && !f.Card.GetProperty("canShutdown").GetBoolean(),
            "A running task was offered for workstation shutdown.");
        await Rejected(() => f.Pool.ShutdownAsync("seat-01", Str(task,"taskId"), Gen(f.Card), target), 409);
        Check(f.Backend.Shutdowns.Count == 0 && f.Status(task) == "running", "A rejected close reached the controller.");
    }

    static async Task ShutdownWakeReservations()
    {
        using var f = new ShutdownFixture(withWake: true);
        await f.Pool.RefreshAsync();
        var card = f.Card;
        var waiting = f.Acquire();
        Check(Str(f.Card,"taskWakePhase") == "reserved" && !f.Card.GetProperty("canShutdown").GetBoolean(),
            "A queued task's preparation reservation could be closed.");
        await Rejected(() => f.Pool.ShutdownAsync("seat-01", null, Gen(f.Card), ShutdownFixture.Target(card)), 409);
        f.Pool.MoveQueue(Str(waiting,"taskId"),"cancel");
        f.Backend.LoseReceipt = true;
        f.Backend.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = f.Close(f.Card);
        await f.Backend.Entered.Task;
        JsonElement next;
        try
        {
            next = f.Acquire();
            Check(f.Card.GetProperty("taskWakeTaskId").ValueKind == JsonValueKind.Null && f.Pool.BeginProvisionWork() == null,
                "A new cold-start reservation or native worker ran before logoff returned.");
        }
        finally { f.Backend.Release.TrySetResult(); }
        await Rejected(() => close,503);
        await f.Pool.RefreshAsync();
        Check(f.Status(next) == "queued" && f.Card.GetProperty("reservedTaskId").ValueKind == JsonValueKind.Null &&
              f.Pool.BeginProvisionWork() == null && f.Backend.Shutdowns.Count == 1,
            "A lost shutdown acknowledgement let the production wake scheduler start a new session.");
    }
}
