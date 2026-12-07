using System.Text.Json;
using AgentDesk.Core;

static partial class Tests
{
    static async Task OperatorStartup()
    {
        await StartPreviouslyEnrolledSeat();
        await RetryInterruptedStartup();
        await RespectStartupAvailability();
        await ReclaimClosedOperatorTab();
        await ShrinkBeforeStart();
        await ReclaimAfterNativeHandoff();
        await ContinueVerifiedLiveController(false,false);
        await ContinueVerifiedLiveController(true,false);
        await ContinueVerifiedLiveController(false,true);
    }

    static Task RequestStartup(Fixture f, string seat, long generation, string owner)
    {
        return f.P.RequestStartLoginAsync(seat, null, generation, owner);
    }

    static JsonElement StartupSeat(Fixture f, string id, string owner = "operator") =>
        f.P.Snapshot(owner).GetProperty("seats").EnumerateArray().Single(s => Str(s,"id") == id);

    sealed class OpeningLogin(Fake backend) : ISeatBackend, INativeLoginBackend
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<BackendInfo> ProbeAsync(SeatConfig seat) => backend.ProbeAsync(seat);
        public Task<JsonElement> CallAsync(SeatConfig seat,string identity,string action,JsonElement args) =>
            backend.CallAsync(seat,identity,action,args);
        public Task ReleaseAsync(SeatConfig seat,string identity) => backend.ReleaseAsync(seat,identity);
        public Task CleanupAsync(SeatConfig seat,string identity,string owner,IReadOnlyList<OwnedApp> apps) =>
            backend.CleanupAsync(seat,identity,owner,apps);
        public async Task OpenLoginAsync(SeatConfig seat,string identity)
        {
            Entered.TrySetResult();
            await Proceed.Task;
            await backend.OpenLoginAsync(seat,identity);
        }
        public Task<BackendInfo> ReturnLoginAsync(SeatConfig seat,string identity) => backend.ReturnLoginAsync(seat,identity);
    }

    static async Task StartPreviouslyEnrolledSeat()
    {
        const string owner = "operator";
        using var f = new Fixture();
        var gate = new OpeningLogin(f.Backend);
        f.P.Dispose();
        f.P = new Pool(f.Dir,f.Configs,gate);
        await f.Ready();
        var online = StartupSeat(f,"s1");
        Check(!online.GetProperty("canStartLogin").GetBoolean(), "Ready monitor offered start-and-login.");
        await Rejected(() => RequestStartup(f,"s1",Gen(online),owner),409);
        await Rejected(() => RequestStartup(f,"unknown",0,owner),404);

        f.Backend.Offline.Add("s1");
        await f.Ready();
        var offline = StartupSeat(f,"s1");
        Check(offline.GetProperty("previouslyEnrolled").GetBoolean() && offline.GetProperty("lastSessionId").GetInt32() == 2,
            "Offline seat lost its previously verified Windows session.");
        Check(offline.GetProperty("canStartLogin").GetBoolean(), "Offline seat did not allow operator startup.");
        await Rejected(() => RequestStartup(f,"s1",Gen(offline)-1,owner),409);
        Check(f.P.BeginProvision() == null, "A rejected request armed startup.");

        await RequestStartup(f,"s1",Gen(offline),owner);
        var reserved = StartupSeat(f,"s1");
        Check(Gen(reserved) > Gen(offline), "Startup reservation did not revoke the previous view generation.");
        Check(Str(reserved,"setupStatus")=="requested" && reserved.GetProperty("operatorSetup").GetBoolean() &&
            reserved.GetProperty("setupOwner").GetBoolean() && !StartupSeat(f,"s1","another-viewer").GetProperty("setupOwner").GetBoolean(),
            "Setup ownership was lost or exposed to a different viewer.");
        await Rejected(() => RequestStartup(f,"s1",Gen(reserved),"another-viewer"),409);
        Check(f.P.BeginProvision() == "s1" && f.P.BeginProvision() == null, "One explicit request should start exactly one controller.");
        Check(Str(StartupSeat(f,"s1"),"setupStatus")=="starting", "The controller launch was not visible while in progress.");
        var context = f.P.GetProvisionContext("s1");
        Check(context.OperatorRequested && context.PreviousSession==2 && context.PreviousIdentity=="pinned-s1",
            "Provisioner did not receive the previously verified controller identity.");

        var waiting = f.Get("wait for operator login");
        f.Backend.Offline.Remove("s1");
        await f.Ready();
        Check(f.StatusName(waiting) == "queued" && !f.Backend.Calls.Contains("s1/open-login"),
            "Discovery assigned the reserved workstation before startup completed.");
        var opening = f.P.FinishProvisionAsync("s1",null);
        await gate.Entered.Task;
        var racer = f.Get("arrived while native login was opening");
        Check(!opening.IsCompleted && f.StatusName(waiting)=="queued" && f.StatusName(racer)=="queued",
            "Another request acquired the seat while the native viewer was opening.");
        gate.Proceed.SetResult();
        await opening;
        var opened = StartupSeat(f,"s1");
        Check(f.StatusName(waiting) == "queued" && Str(opened,"nativeLogin") == "active" &&
            opened.GetProperty("nativeLoginOwner").GetBoolean() && !StartupSeat(f,"s1","another-viewer").GetProperty("nativeLoginOwner").GetBoolean() &&
            f.Backend.Calls.Count(c => c == "s1/open-login") == 1, "Successful startup did not open the requesting operator's native viewer.");
        await Rejected(() => f.P.NativeLoginAsync("s1",null,Gen(opened),"another-viewer",false),409);
        await f.P.NativeLoginAsync("s1",null,Gen(opened),owner,false);
        Check(f.StatusName(waiting) == "running", "Verified operator return did not release the workstation to the queue.");
    }

    static async Task RetryInterruptedStartup()
    {
        using var f = new Fixture();
        f.Backend.Offline.Add("s1");
        await f.Ready();
        var initial = StartupSeat(f,"s1");
        Check(!initial.GetProperty("previouslyEnrolled").GetBoolean(), "New workstation was presented as a previously verified session.");
        Check(initial.GetProperty("lastSessionId").ValueKind==JsonValueKind.Null, "New workstation was assigned a fictitious Windows session.");
        await RequestStartup(f,"s1",Gen(initial),"operator");
        Check(f.P.BeginProvision() == "s1", "Operator startup depended on an Agent queue ticket.");
        await f.P.FinishProvisionAsync("s1","simulated controller launch failure");
        var failed = StartupSeat(f,"s1");
        Check(Str(failed,"setupStatus") == "waiting_setup" && failed.GetProperty("operatorSetup").GetBoolean() &&
            failed.GetProperty("canStartLogin").GetBoolean() &&
            !f.Backend.Calls.Contains("s1/open-login") && f.P.BeginProvision() == null,
            "Failed startup opened a viewer, re-launched automatically or disabled explicit retry.");

        await RequestStartup(f,"s1",Gen(failed),"operator");
        Check(f.P.BeginProvision() == "s1", "Failed startup did not accept explicit retry.");
        var pending = f.Get("must remain queued through broker restart");
        f.P.Dispose();
        f.P = new Pool(f.Dir,f.Configs,f.Backend);
        await f.Ready();
        var recovered = StartupSeat(f,"s1","new-operator");
        Check(Str(recovered,"setupStatus") == "waiting_setup" && recovered.GetProperty("operatorSetup").GetBoolean() &&
            !recovered.GetProperty("setupOwner").GetBoolean() && recovered.GetProperty("canStartLogin").GetBoolean() &&
            f.P.BeginProvision() == null && f.StatusName(pending) == "queued", "Restart repeated an interrupted controller startup.");
        await RequestStartup(f,"s1",Gen(recovered),"new-operator");
        Check(f.P.BeginProvision() == "s1", "Recovered startup could not be reclaimed explicitly.");
    }

    static async Task RespectStartupAvailability()
    {
        using var f = new Fixture(3);
        f.Backend.Offline.UnionWith(["s1","s2","s3"]);
        f.P.Dispose();
        f.P = new Pool(f.Dir,f.Configs,f.Backend,provisionUnavailable: seat => seat.Id=="s1" ? "controller unavailable" : null);
        await f.P.SettingsAsync(3,null,null);
        await f.Ready();
        Check(!StartupSeat(f,"s1").GetProperty("canStartLogin").GetBoolean(), "Missing launcher offered an unusable operator action.");
        await Rejected(() => RequestStartup(f,"s1",Gen(StartupSeat(f,"s1")),"operator"),422);
        var selected = StartupSeat(f,"s3");
        await RequestStartup(f,"s3",Gen(selected),"operator");
        var queued = f.Get("request that must not steal the chosen startup");
        Check(f.P.BeginProvision() == "s3" && f.StatusName(queued) == "queued", "Provisioner did not prioritize the operator's selected seat.");
    }

    static async Task ReclaimClosedOperatorTab()
    {
        using var f=new Fixture();
        f.Backend.Offline.Add("s1");
        var clock=new TestClock();
        f.P.Dispose();
        f.P=new Pool(f.Dir,f.Configs,f.Backend,clock:clock);
        await f.Ready();
        await RequestStartup(f,"s1",Gen(StartupSeat(f,"s1")),"first");
        Check(f.P.BeginProvision()=="s1","setup not started");
        clock.Now+=TimeSpan.FromMinutes(3);
        Check(!StartupSeat(f,"s1","second").GetProperty("canStartLogin").GetBoolean(),"in-flight native login was stolen");
        // The owner was present on the failed card, then closed the tab.
        await f.P.FinishProvisionAsync("s1","recovery unavailable");
        var failed=StartupSeat(f,"s1","first");
        await Rejected(()=>RequestStartup(f,"s1",Gen(failed),"second"),409);
        clock.Now+=TimeSpan.FromMinutes(2);
        var stale=StartupSeat(f,"s1","second");
        Check(stale.GetProperty("setupReclaimable").GetBoolean(),"closed tab permanently retained failed startup");
        await RequestStartup(f,"s1",Gen(stale),"second");
        await Rejected(()=>RequestStartup(f,"s1",Gen(failed),"first"),409);
        Check(StartupSeat(f,"s1","second").GetProperty("setupOwner").GetBoolean(),"reclaimed owner not fenced");
    }

    static async Task ShrinkBeforeStart()
    {
        using var f=new Fixture(2);
        f.Backend.Offline.Add("s2");
        await f.Ready();
        await RequestStartup(f,"s2",Gen(StartupSeat(f,"s2")),"operator");
        await f.P.SettingsAsync(1,null,null);
        Check(!f.P.Snapshot("operator").GetProperty("seats").EnumerateArray().Any(s=>Str(s,"id")=="s2") && f.P.BeginProvision()==null,
            "retiring seat proceeded with undispatched startup");
        await f.P.SettingsAsync(2,null,null);
        Check(StartupSeat(f,"s2").GetProperty("canStartLogin").GetBoolean(),"retired startup reservation stranded seat");
    }
    static async Task ReclaimAfterNativeHandoff()
    {
        using var f=new Fixture(); var clock=new TestClock();
        f.P.Dispose(); f.P=new Pool(f.Dir,f.Configs,f.Backend,clock:clock);
        await f.Ready();
        await f.P.NativeLoginAsync("s1",null,Gen(SeatView(f)),"first",true);
        await Rejected(()=>f.P.NativeLoginAsync("s1",null,Gen(SeatView(f,"second")),"second",true),409);
        clock.Now+=TimeSpan.FromMinutes(2);
        var stale=SeatView(f,"second");
        Check(stale.GetProperty("nativeLoginReclaimable").GetBoolean(),"closed browser stranded native exposure");
        await Rejected(()=>f.P.NativeLoginAsync("s1",null,Gen(stale),"second",false),409);
        await f.P.NativeLoginAsync("s1",null,Gen(stale),"second",true);
        var adopted=SeatView(f,"second");
        await Rejected(()=>f.P.NativeLoginAsync("s1",null,Gen(adopted),"first",false),409);
        await f.P.NativeLoginAsync("s1",null,Gen(adopted),"second",false);
    }

    static async Task ContinueVerifiedLiveController(bool replacedAfterRestart,bool helperFailed)
    {
        using var f=new Fixture();
        var previous=new BackendInfo("agent-session3",3,1280,800,["screenshot","native_login"]);
        var newSession=previous with { Identity="agent-session4",SessionId=4 };
        f.Backend.Reports["s1"]=previous;
        await f.Ready();
        f.Backend.Offline.Add("s1"); await f.Ready();
        await RequestStartup(f,"s1",Gen(SeatView(f)),"previous-tab");
        Check(f.P.BeginProvision()=="s1","expected initial helper");
        var ticket=f.Get("wait for desktop");
        f.Backend.Offline.Clear();
        f.Backend.Reports["s1"]=newSession; await f.Ready();
        Check(f.P.GetProvisionContext("s1").PreviousSession==3 && SeatView(f).GetProperty("lastSessionId").GetInt32()==4,
            "fixture did not reproduce old session 3 and newly verified session 4");
        if(helperFailed) await f.P.FinishProvisionAsync("s1","verified helper failure");
        long stale=Gen(SeatView(f));
        f.P.Dispose(); f.P=new Pool(f.Dir,f.Configs,f.Backend,provisionUnavailable:_=>replacedAfterRestart?null:"helper must not run");
        if(replacedAfterRestart) f.Backend.Reports["s1"]=newSession with { Identity="unexpected-replacement" };
        await f.Ready();
        var orphan=SeatView(f,"new-tab");
        if(replacedAfterRestart || helperFailed)
        {
            Check(!orphan.GetProperty("canContinueSetup").GetBoolean(),"substituted or failed startup accepted");
            if(helperFailed) Check(Str(orphan,"setupMessage")=="verified helper failure","helper failure forgotten at restart");
            await Rejected(()=>RequestStartup(f,"s1",Gen(orphan),"new-tab"),replacedAfterRestart?409:422);
            Check(f.P.BeginProvision()==null,"mismatched online peer caused helper retry");
            Check(f.Backend.LoginIdentities.IsEmpty && f.StatusName(ticket)=="queued","unverified native handoff or dispatch");
            return;
        }
        Check(orphan.GetProperty("canContinueSetup").GetBoolean() && orphan.GetProperty("canStartLogin").GetBoolean(),
            "verified live controller required the old startup helper");
        await Rejected(()=>RequestStartup(f,"s1",stale,"previous-tab"),409);
        await RequestStartup(f,"s1",Gen(orphan),"new-tab");
        var opened=SeatView(f,"new-tab");
        Check(f.P.BeginProvision()==null && f.Backend.LoginIdentities.Single()=="agent-session4" &&
            opened.GetProperty("nativeLoginOwner").GetBoolean() && f.StatusName(ticket)=="queued","handoff did not retain existing session/queue");
        await Rejected(()=>f.P.NativeLoginAsync("s1",null,Gen(opened),"previous-tab",false),409);
        await f.P.NativeLoginAsync("s1",null,Gen(opened),"new-tab",false);
        Check(f.StatusName(ticket)=="running","verified return did not start queue");
    }
}
