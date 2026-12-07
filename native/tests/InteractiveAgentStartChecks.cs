using System.Runtime.InteropServices;
using AiDesktopSeat;

internal static class InteractiveAgentStartChecks
{
    internal static void Run(Action<bool, string> Check)
    {
        const string ownSid = "S-1-5-21-100-200-300-1001";
        const string administratorSid = "S-1-5-21-100-200-300-500";
        const string bootstrap = @"C:\Program Files\AgentDesk\AgentDesk.exe";
        const string controller = @"C:\Program Files\AgentDesk\backend\release-v09\MultiSessionSeatHost.exe";
        const string runtime = @"C:\Program Files\AgentDesk\.runtime";
        const int denied = unchecked((int)0x80070005);
        var packagedFiles = new HashSet<string> { controller, bootstrap, Path.Combine(runtime, "dotnet.exe") };
        var packagedDirectories = new HashSet<string> { runtime, Path.Combine(runtime, "host", "fxr"),
            Path.Combine(runtime, "shared", "Microsoft.WindowsDesktop.App") };
        var portable = InteractiveAgentStart.ResolveDeployment(controller, packagedFiles.Contains, packagedDirectories.Contains);
        var development = InteractiveAgentStart.ResolveDeployment(controller, path => path == controller, _ => false);
        var context = new InteractiveAgentContext(ownSid, true, false, true, 3, () => 1, portable,
            () => 8, session => session == 8);

        void ExpectNoTask(InteractiveAgentContext candidate, string code, string seat = "seat-02")
        {
            var scheduler = new InteractiveAgentMockScheduler();
            var result = InteractiveAgentStart.StartCore(candidate, seat, scheduler);
            Check(!result.Dispatched && result.Code == code, $"Expected {code}, received {result}.");
            Check(scheduler.Events.Count == 0, "Rejected authorization, session, or context must not register a task.");
        }

        ExpectNoTask(context with { CurrentAuthorizedSession = () => null }, "rdp_proof_required");
        ExpectNoTask(context with { CurrentAuthorizedSession = () => 0 }, "rdp_proof_required");
        ExpectNoTask(context with { CurrentAuthorizedSession = () => 3 }, "rdp_proof_required");
        ExpectNoTask(context with { CurrentConsoleSession = () => 8 }, "rdp_proof_required");
        ExpectNoTask(context with { CurrentConsoleSession = () => uint.MaxValue }, "rdp_proof_required");
        ExpectNoTask(context with { IsCurrentAccountRdpSession = _ => false }, "rdp_proof_required");
        ExpectNoTask(context with { InteractiveDesktop = false }, "interactive_desktop_required");
        ExpectNoTask(context with { UserSid = "S-1-5-18" }, "interactive_desktop_required");
        ExpectNoTask(context with { UserSid = "S-1-5-19" }, "interactive_desktop_required");
        ExpectNoTask(context with { UserSid = "S-1-5-20" }, "interactive_desktop_required");
        ExpectNoTask(context with { UserSid = "unknown" }, "interactive_desktop_required");
        ExpectNoTask(context with { UserSid = administratorSid }, "target_privilege_unverified");
        ExpectNoTask(context with { UacEnabled = false }, "target_privilege_unverified");
        ExpectNoTask(context with { UacEnabled = null }, "target_privilege_unverified");
        ExpectNoTask(context with { Deployment = null }, "agent_bootstrap_unavailable");
        ExpectNoTask(context, "invalid_seat", "seat-02 extra-command");
        Check(portable is { Executable: bootstrap, Portable: true }, "Portable deployments must use the root bootstrap.");
        Check(development is { Executable: controller, Portable: false }, "Development deployments use the current fixed controller path.");
        Check(InteractiveAgentStart.ResolveDeployment(controller, path => path != bootstrap && packagedFiles.Contains(path),
            packagedDirectories.Contains) == null, "An incomplete portable deployment must never fall back to the system-runtime launch.");
        Check(InteractiveAgentStart.ResolveDeployment(@"C:\Other\MultiSessionSeatHost.exe", _ => true, _ => true) == null,
            "An executable that is not in the fixed backend layout cannot be started.");

        var normal = new InteractiveAgentMockScheduler();
        var success = InteractiveAgentStart.StartCore(context, "seat-02", normal);
        Check(success.Dispatched && success is { Code: "task_dispatched", CleanupError: null, CallerIsFullAdministrator: false },
            "A verified current-user RDP session should be dispatched without requesting elevation.");
        Check(normal.Events.SequenceEqual(new[] { "create", "dispatch", "delete" }), "The exact one-time registration should be deleted.");
        Check(normal.Task is { UserSid: ownSid, SessionId: 8, Executable: bootstrap }, "Use the same SID and the exact proven target session.");
        Check(normal.Task!.Arguments == "--start-seat-agent seat-02 3 8", "Only the fixed Bootstrap action may be run.");
        Check(normal.Task.Name.StartsWith("AgentDesk-Interactive-", StringComparison.Ordinal) &&
            Guid.TryParseExact(normal.Task.Name["AgentDesk-Interactive-".Length..], "N", out _), "Create a unique per-attempt registration.");

        var developer = new InteractiveAgentMockScheduler();
        var developerResult = InteractiveAgentStart.StartCore(context with { Deployment = development }, "seat-02", developer);
        Check(developerResult.Dispatched && developer.Task is { Executable: controller,
            Arguments: "--agent --seat seat-02 --parent-session 3 --expected-session 8" },
            "The fixed development action also carries the proven expected session.");

        var administrator = new InteractiveAgentMockScheduler();
        var elevated = InteractiveAgentStart.StartCore(context with
            { UserSid = administratorSid, CallerIsFullAdministrator = true, UacEnabled = false }, "seat-02", administrator);
        Check(elevated is { Dispatched: true, CallerIsFullAdministrator: true }, "An already-full Administrator need not request elevation.");
        Check(administrator.Task!.UserSid == administratorSid && administrator.Task.SessionId == 8 &&
            administrator.Task.Name != normal.Task.Name, "Use the original account and a fresh registration for the next attempt.");

        var expired = new InteractiveAgentMockScheduler();
        var reads = 0;
        var expiredResult = InteractiveAgentStart.StartCore(context with
            { CurrentAuthorizedSession = () => reads++ == 0 ? 8 : 9 }, "seat-02", expired);
        Check(expiredResult is { Dispatched: false, Code: "rdp_proof_expired" } &&
            expired.Events.SequenceEqual(new[] { "create", "delete" }), "Replaced proof cannot dispatch, but must clean its own registration.");

        var becameConsole = new InteractiveAgentMockScheduler();
        reads = 0;
        var nowConsole = InteractiveAgentStart.StartCore(context with
            { CurrentConsoleSession = () => reads++ == 0 ? 1u : 8u }, "seat-02", becameConsole);
        Check(nowConsole is { Dispatched: false, Code: "rdp_proof_expired" } &&
            becameConsole.Events.SequenceEqual(new[] { "create", "delete" }), "Recheck active console right before dispatch.");

        var refused = new InteractiveAgentMockScheduler { DispatchError = denied };
        var refusedResult = InteractiveAgentStart.StartCore(context, "seat-02", refused);
        Check(refusedResult is { Dispatched: false, Code: "task_dispatch_failed", Error: denied } &&
            refused.Events.SequenceEqual(new[] { "create", "dispatch", "delete" }), "Windows access denied must stop without any fallback or retry.");

        var refusedRegistration = new InteractiveAgentMockScheduler { CreateError = denied };
        var createResult = InteractiveAgentStart.StartCore(context, "seat-02", refusedRegistration);
        Check(createResult is { Dispatched: false, Code: "task_registration_failed", Error: denied } &&
            refusedRegistration.Events.SequenceEqual(new[] { "create" }), "Refused registration must not attempt to delete an unrelated task.");

        var notRunning = new InteractiveAgentMockScheduler { ReachedRunning = false };
        var notRunningResult = InteractiveAgentStart.StartCore(context, "seat-02", notRunning);
        Check(notRunningResult is { Dispatched: false, Code: "task_dispatch_failed" } &&
            notRunning.Events.SequenceEqual(new[] { "create", "dispatch", "delete" }), "An accepted but unstarted task is removed and reported as failed.");

        var failedCleanup = new InteractiveAgentMockScheduler { DeleteError = denied };
        var cleanupResult = InteractiveAgentStart.StartCore(context, "seat-02", failedCleanup);
        Check(cleanupResult is { Dispatched: true, CleanupError: denied } &&
            failedCleanup.Events.SequenceEqual(new[] { "create", "dispatch", "delete" }), "Cleanup errors must preserve the dispatch result and native code.");
    }
}

internal sealed class InteractiveAgentMockScheduler : IInteractiveAgentScheduler, IInteractiveAgentRegistration
{
    internal List<string> Events { get; } = [];
    internal InteractiveAgentTask? Task { get; private set; }
    internal int? CreateError { get; init; }
    internal int? DispatchError { get; init; }
    internal int? DeleteError { get; init; }
    internal bool ReachedRunning { get; init; } = true;

    public IInteractiveAgentRegistration Create(InteractiveAgentTask task)
    {
        Events.Add("create");
        if (CreateError is int error) throw new COMException("Fixture registration denied.", error);
        Task = task;
        return this;
    }

    public bool Dispatch()
    {
        Events.Add("dispatch");
        if (DispatchError is int error) throw new COMException("Fixture dispatch denied.", error);
        return ReachedRunning;
    }

    public void Delete()
    {
        Events.Add("delete");
        if (DeleteError is int error) throw new COMException("Fixture cleanup denied.", error);
    }
}
