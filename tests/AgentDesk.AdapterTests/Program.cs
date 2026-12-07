using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AgentDesk.Broker;
using AgentDesk.Core;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// All requests go to this process's temporary loopback port. No real desktop is opened or used.
using var process = Process.GetCurrentProcess();
using var user = WindowsIdentity.GetCurrent();
var model = new TestController(user.User!.Value, process.SessionId);
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
await using var web = builder.Build();
model.Register(web);
await web.StartAsync();
var address = web.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
var seat = new SeatConfig("adapter-test", address);
string receipts = Path.Combine(Path.GetTempPath(), "AgentDesk.AdapterTests-" + Guid.NewGuid().ToString("N"));
string testTokens = Path.Combine(receipts,"controllers");
var backend = new ControllerBackend(receipts);
var peer = await backend.ProbeAsync(seat);
var empty = DeskJson.Element(new { });
var owner = DeskJson.Element(new { taskId = "first-task" });
var other = DeskJson.Element(new { taskId = "another-task" });

try
{
    Ensure(peer.SessionId == model.ChildSession && !peer.Capabilities.Contains("resize") && peer.Capabilities.Contains("native_login"),
        "Wrong legacy workstation capabilities.");
    model.ForeignAccount = true;
    await Expect<DeskException>(() => backend.ProbeAsync(seat));
    model.ForeignAccount = false;
    await Expect<DeskException>(() => backend.CallAsync(seat, "obsolete", "mouse_click", empty));
    await Expect<DeskException>(() => backend.CallAsync(seat, peer.Identity, "mouse_click", DeskJson.Element(new { action = "down" })));
    model.DropAfterStatus = true;
    await Expect<HttpRequestException>(() => backend.CallAsync(seat, peer.Identity, "mouse_click", empty));
    model.DropAfterStatus = false;
    Ensure(model.Buttons.Count == 0, "A rejected command reached the controller.");
    Console.WriteLine("PASS account, lease identity, bounded input and no reconnect/replay");

    model.WindowOpen = true;
    await Expect<DeskException>(() => backend.CallAsync(seat, peer.Identity, "selftest_open", owner));
    Ensure(model.WindowMutations == 0 && model.WindowOpen, "A pre-existing window was touched.");
    model.WindowOpen = false;
    await backend.CallAsync(seat, peer.Identity, "selftest_open", owner);
    await Expect<DeskException>(() => backend.CallAsync(seat, peer.Identity, "selftest_close", other));
    await Expect<DeskException>(() => backend.CleanupAsync(seat, peer.Identity, "another-task", []));
    Ensure(model.WindowOpen && model.WindowMutations == 1, "A different task changed the window.");
    Console.WriteLine("PASS pre-existing window protection and ownership isolation");

    model.IgnoreClose = true;
    await Expect<IOException>(() => backend.CleanupAsync(seat, peer.Identity, "first-task", []));
    Ensure(model.WindowOpen && Directory.GetFiles(receipts).Length == 1, "An unconfirmed close erased ownership.");
    model.IgnoreClose = false;
    var restarted = new ControllerBackend(receipts);
    await restarted.CleanupAsync(seat, peer.Identity, "first-task", []);
    Ensure(!model.WindowOpen && Directory.GetFiles(receipts).Length == 0, "Restarted cleanup was not verified.");
    await restarted.ReleaseAsync(seat, peer.Identity);
    Ensure(model.Buttons.SequenceEqual(["left:up", "middle:up", "right:up"]), "Missing button-up acknowledgement.");
    Console.WriteLine("PASS failed cleanup retention, recovery from disk and input release");

    await Expect<DeskException>(() => restarted.OpenLoginAsync(seat, "obsolete"));
    Ensure(model.LoginOperations.Count == 0, "A stale authentication window was opened.");
    await restarted.OpenLoginAsync(seat, peer.Identity);
    Ensure(model.Visible && !model.ViewOnly, "Native monitor was not made interactive.");
    await Expect<DeskException>(() => restarted.ProbeAsync(seat));
    await Expect<DeskException>(() => restarted.ReleaseAsync(seat, peer.Identity));
    await Expect<DeskException>(() => restarted.CleanupAsync(seat, peer.Identity, "operator", []));
    await Expect<DeskException>(() => restarted.CallAsync(seat, peer.Identity, "mouse_click", empty));
    model.BlackFrame = true;
    await Expect<IOException>(() => restarted.ReturnLoginAsync(seat, peer.Identity));
    Ensure(model.Visible && model.ViewOnly && !model.LoginOperations.Contains("hide"), "Unverified desktop was hidden.");
    await restarted.OpenLoginAsync(seat, peer.Identity);
    model.BlackFrame = false;
    model.MismatchedImage = true;
    await Expect<IOException>(() => restarted.ReturnLoginAsync(seat, peer.Identity));
    Ensure(model.Visible && model.ViewOnly, "Inconsistent desktop dimensions were accepted.");
    model.MismatchedImage = false;
    await restarted.OpenLoginAsync(seat, peer.Identity);
    model.ForeignAccount = true;
    await Expect<DeskException>(() => restarted.ReturnLoginAsync(seat, peer.Identity));
    model.ForeignAccount = false;
    var returned = await restarted.ReturnLoginAsync(seat, peer.Identity);
    Ensure(returned.Identity == peer.Identity && !model.Visible && model.ViewOnly, "Desktop return failed.");
    Ensure(model.LoginOperations.TakeLast(3).SequenceEqual(["view-only", "frame", "hide"]),
        "The monitor was hidden or captured before input was revoked.");
    Console.WriteLine("PASS native login reservation, input isolation, frame verification and return");

    Directory.CreateDirectory(testTokens);
    string tokenFile = Path.Combine(testTokens,seat.Id+".token");
    await File.WriteAllTextAsync(tokenFile,new string('0',64));
    model.Guarded = true;
    var guarded = new ControllerBackend(receipts,testTokens);
    await Expect<IOException>(() => guarded.OpenLoginAsync(seat,peer.Identity));
    Ensure(!model.Visible && model.ViewOnly, "A wrong native controller credential was accepted.");
    await File.WriteAllTextAsync(tokenFile,model.Token);
    await guarded.OpenLoginAsync(seat,peer.Identity);
    Ensure(model.LoginOperations.Last()=="native-login" && model.LoginReserved, "Dedicated guarded login was not used.");
    model.CloseLoginWindow();
    await Expect<DeskException>(() => guarded.ProbeAsync(seat));
    await Expect<DeskException>(() => guarded.CallAsync(seat,peer.Identity,"mouse_click",empty));
    await guarded.OpenLoginAsync(seat,peer.Identity);
    model.CloseLoginWindow();
    await guarded.ReturnLoginAsync(seat,peer.Identity);
    Ensure(!model.LoginReserved && !model.Visible && model.ViewOnly, "Closing the Windows viewer prematurely released the reservation.");
    Console.WriteLine("PASS guarded login credentials, dedicated route and protected titlebar close");

    await TestCleanupReport(guarded,seat,model,tokenFile);
    Console.WriteLine("PASS read-only cleanup reports, original controller and child proof, guarded before/after queries");
    await SystemWindowTests.Run(seat,model,receipts,testTokens);

    await ExpectCode(()=>guarded.VerifyReadyAsync(seat,peer.Identity),"unsupported_action");
    model.WakeCap=true;
    model.LoginOperations.Clear();
    int inputs=model.Buttons.Count;
    Ensure(peer.TaskWakeAttemptId==null && peer.ControllerPid==null,"A legacy controller supplied a fabricated cold-launch receipt.");
    model.TaskWakeAttemptId="12345678-abcd-abcd-abcd-123456789abc";
    await ExpectCode(()=>guarded.ProbeAsync(seat),"backend_identity");
    model.TaskWakeAttemptId="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    model.ControllerPid=0;
    await ExpectCode(()=>guarded.ProbeAsync(seat),"backend_identity");
    model.ControllerPid=701;
    var reported=await guarded.ProbeAsync(seat);
    Ensure(reported.TaskWakeAttemptId==model.TaskWakeAttemptId && reported.ControllerPid==701 && reported.AgentPid==model.AgentProcessId &&
        reported.AgentStartUtcTicks==model.AgentStartUtcTicks,"Probe did not report the same live controller and UTC child epoch.");
    const string finalAttempt="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    model.ChangeReceiptAfterHiddenFrame(finalAttempt,702);
    var verified=await guarded.VerifyReadyAsync(seat,peer.Identity);
    Ensure(verified.Capabilities.Contains("agent_wake") && verified.TaskWakeAttemptId==finalAttempt && verified.ControllerPid==702 &&
        verified.AgentPid==model.AgentProcessId && verified.AgentStartUtcTicks==model.AgentStartUtcTicks,
        "Hidden verification returned a stale launch receipt.");
    Ensure(model.LoginOperations.SequenceEqual(["desktop-probe","frame","desktop-probe"]),"Readiness did not bracket a fresh frame.");
    model.BlackPixels=true; // Controller falsely reports that an all-black PNG has visible content.
    await Expect<InvalidDataException>(()=>guarded.VerifyReadyAsync(seat,peer.Identity));
    model.BlackPixels=false;
    model.CorruptPixels=true;
    await Expect<InvalidDataException>(()=>guarded.VerifyReadyAsync(seat,peer.Identity));
    model.CorruptPixels=false;
    model.LoginOperations.Clear();
    model.HeldKeys=1;
    await ExpectCode(()=>guarded.AwaitUnlockAsync(seat,peer.Identity,default),"input_release_unverified");
    model.HeldKeys=0;
    model.Desktop="unknown";
    await ExpectCode(()=>guarded.AwaitUnlockAsync(seat,peer.Identity,default),"desktop_unverified");
    await ExpectCode(()=>guarded.AwaitUnlockAsync(seat,"obsolete",default),"backend_identity");
    model.Desktop="locked";
    await ExpectCode(()=>guarded.VerifyReadyAsync(seat,peer.Identity),"desktop_locked");
    Ensure(!model.LoginOperations.Contains("native-login") && !model.LoginOperations.Contains("frame"),
        "An unverified, busy or stale desktop caused sign-in or capture.");
    Console.WriteLine("PASS hidden readiness, active desktop and release attestation, decoded frame validation");

    model.LoginOperations.Clear();
    model.UnlockJustBeforeOpen=true;
    var raced=await guarded.AwaitUnlockAsync(seat,peer.Identity,default);
    Ensure(raced.Identity==peer.Identity && !model.LoginOperations.Contains("native-login") && model.LoginOperations.Contains("frame"),
        "Viewer opened despite the guarded host finding the user had already unlocked.");
    model.LoginOperations.Clear();
    model.Desktop="locked";
    model.LockedPoll=new(TaskCreationOptions.RunContinuationsAsynchronously);
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var unlocking=guarded.AwaitUnlockAsync(seat,peer.Identity,deadline.Token);
    await model.LockedPoll.Task.WaitAsync(deadline.Token);
    Ensure(!unlocking.IsCompleted && model.LoginReserved && model.Visible && !model.LoginOperations.Contains("frame"),
        "Captured or released the workstation during Windows sign-in.");
    const string unlockedAttempt="cccccccccccccccccccccccccccccccc";
    model.ChangeReceiptAfterHiddenFrame(unlockedAttempt,703);
    model.Desktop="ready";
    var ready=await unlocking;
    Ensure(ready.Identity==peer.Identity && model.ViewOnly && !model.Visible && !model.LoginReserved &&
        model.LoginOperations.Count(x=>x=="native-login")==1 && model.LoginOperations.TakeLast(3).SequenceEqual(["desktop-probe","frame","desktop-probe"]),
        "Unlocked viewer returned before fresh hidden readiness verification.");
    Ensure(ready.TaskWakeAttemptId==unlockedAttempt && ready.ControllerPid==703 && ready.AgentPid==model.AgentProcessId &&
        ready.AgentStartUtcTicks==model.AgentStartUtcTicks,"Unlock returned the outer probe's receipt instead of the final hidden verifier's receipt.");

    model.LoginOperations.Clear();
    model.Desktop="locked";
    model.LockedPoll=new(TaskCreationOptions.RunContinuationsAsynchronously);
    using var cancel=new CancellationTokenSource();
    var pending=guarded.AwaitUnlockAsync(seat,peer.Identity,cancel.Token);
    await model.LockedPoll.Task.WaitAsync(deadline.Token);
    cancel.Cancel();
    await Expect<OperationCanceledException>(()=>pending);
    Ensure(model.ViewOnly && !model.Visible && !model.LoginReserved && !model.LoginOperations.Contains("frame"),"Cancellation left the viewer interactive.");
    model.LoginOperations.Clear();
    model.LockedPoll=new(TaskCreationOptions.RunContinuationsAsynchronously);
    var changed=guarded.AwaitUnlockAsync(seat,peer.Identity,deadline.Token);
    await model.LockedPoll.Task.WaitAsync(deadline.Token);
    model.ForeignAccount=true;
    await ExpectCode(()=>changed,"wake_fence_unconfirmed");
    Ensure(!model.LoginOperations.Contains("hide") && !model.LoginOperations.Contains("view-only") && !model.LoginOperations.Contains("frame"),
        "Recovery touched a controller with a different identity.");
    model.ForeignAccount=false;
    model.Desktop="ready";
    await guarded.ReturnLoginAsync(seat,peer.Identity);
    Ensure(model.Buttons.Count==inputs,"Wake injected mouse input.");
    Console.WriteLine("PASS explicit locked-peer sign-in, read-only wait, fenced cancellation and stale-peer refusal");
    await TestOperatorDesktop(guarded,seat,model,receipts);
    await TestGuardedShutdown(guarded,seat,model);
}
finally
{
    await web.StopAsync();
    if (Directory.Exists(testTokens)) {
        File.Delete(Path.Combine(testTokens,seat.Id+".token"));
        Directory.Delete(testTokens);
    }
    if (Directory.Exists(receipts) && Directory.GetFiles(receipts).Length == 0) Directory.Delete(receipts);
}

static void Ensure(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task TestOperatorDesktop(ControllerBackend backend,SeatConfig seat,TestController model,string root)
{
    model.ControllerInstance=Guid.NewGuid().ToString("N");
    foreach(var controls in new[]{false,true})
    {
        model.OperatorControls=controls;
        var peer=await backend.ProbeAsync(seat);
        var controller=ControllerStamp.From(peer)!;
        Ensure(peer.Capabilities.Contains("native_operator"),"Missing native operator capability.");
        await ExpectCode(()=>backend.OpenOperatorAsync(seat,peer.Identity,controller with {Pid=controller.Pid+1}),"backend_identity");
        model.HeldKeys=1;
        await ExpectCode(()=>backend.OpenOperatorAsync(seat,peer.Identity,controller),"input_release_unverified");
        model.HeldKeys=0;
        string dir=Path.Combine(root,Guid.NewGuid().ToString("N"));
        try
        {
            using var pool=new Pool(dir,[seat],backend);
            await pool.RefreshAsync();
            JsonElement Row()=>pool.Snapshot("owner").GetProperty("seats")[0];
            Task Open(bool open)=>pool.NativeLoginAsync(seat.Id,null,Row().GetProperty("leaseGeneration").GetInt64(),"owner",open);
            await Open(true);
            var waiting=pool.Acquire(new("test","worker","waiting for operator"));
            await pool.RefreshAsync();
            await Expect<DeskException>(()=>pool.FrameAsync(seat.Id,null,null));
            await Expect<DeskException>(()=>backend.CallAsync(seat,peer.Identity,"mouse_click",DeskJson.Element(new{})));
            await Expect<DeskException>(()=>backend.ReturnOperatorAsync(seat,peer.Identity,controller,true));
            Ensure(model.Visible && !model.ViewOnly && model.LoginReserved && waiting.GetProperty("status").GetString()=="queued",
                "A visible independent desktop became available to an agent.");
            model.LoginOperations.Clear();
            model.CloseLoginWindow();
            model.Desktop="locked";
            await pool.RefreshAsync();
            Ensure(Row().GetProperty("nativeLogin").GetString()=="needs_attention" && !model.LoginOperations.Contains("frame"),
                "A locked return attempted capture or recycled the seat.");
            model.Desktop="ready";
            await Open(true);
            model.CloseLoginWindow();
            var original=model.ControllerInstance;
            model.ControllerInstance=Guid.NewGuid().ToString("N");
            await pool.RefreshAsync();
            Ensure(Row().GetProperty("nativeLogin").GetString()=="needs_attention" && model.LoginReserved && !model.LoginOperations.Contains("frame"),
                "An unrelated controller returned the closed window.");
            model.ControllerInstance=original;
            await Open(true);
            model.CloseLoginWindow();
            await pool.RefreshAsync();
            var work=pool.BeginProvisionWork() ?? throw new InvalidOperationException(
                "The returned desktop was not reserved for FIFO readiness verification: "+Row().GetRawText());
            await pool.FinishWakeAsync(seat.Id,work.Context,null,default);
            pool.ReleaseWakeWorker(work.Context.WakeAttemptId!);
            Ensure(!model.Visible && model.ViewOnly && !model.LoginReserved && model.LoginOperations.Contains("frame") &&
                Row().GetProperty("taskId").GetString()==waiting.GetProperty("taskId").GetString(),
                "The closed, verified independent desktop did not return to the FIFO queue.");
            var task=waiting.GetProperty("taskId").GetString()!;
            var token=waiting.GetProperty("leaseToken").GetString()!;
            await pool.AgentActionAsync(task,token,Row().GetProperty("leaseGeneration").GetInt64(),"keyboard_type",
                DeskJson.Element(new {text="test"}),null);
            model.LoginOperations.Clear();
            await pool.NativeLoginAsync(seat.Id,task,Row().GetProperty("leaseGeneration").GetInt64(),"owner",true);
            Ensure(model.LoginOperations.First()=="release" && model.LoginReserved,"The native window opened before input release.");
            model.CloseLoginWindow();
            await pool.RefreshAsync();
            Ensure(Row().GetProperty("taskId").GetString()==task && Row().GetProperty("status").GetString()=="paused",
                "An interrupted task resumed on window close.");
        }
        finally { if(Directory.Exists(dir)) Directory.Delete(dir,true); }
        Console.WriteLine($"PASS {(controls?"v09":"v06")} native operator owner, guarded closure, credential fence, controller replacement and paused task");
    }
}

static async Task Expect<T>(Func<Task> call) where T : Exception
{
    try { await call(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

static async Task ExpectCode(Func<Task> call,string code)
{
    try { await call(); }
    catch(DeskException error) when(error.Code==code) { return; }
    throw new InvalidOperationException("Expected "+code);
}

static async Task TestGuardedShutdown(ControllerBackend backend,SeatConfig seat,TestController model)
{
    model.ControllerInstance=Guid.NewGuid().ToString("N");
    model.ControllerPid=701;
    model.Guarded=true;
    model.WakeCap=true;
    var legacy=await backend.ProbeAsync(seat);
    Ensure(!legacy.Capabilities.Contains("seat_shutdown"),"Older controllers offered session shutdown.");
    await ExpectCode(()=>backend.ShutdownAsync(seat,legacy),"unsupported_action");
    model.GuardedShutdown=true;
    var target=await backend.ProbeAsync(seat);
    Ensure(target.Capabilities.Contains("seat_shutdown"),"New guarded controller did not advertise shutdown.");
    foreach(var stale in new[]{ target with {ControllerInstance=Guid.NewGuid().ToString("N")},
        target with {ControllerPid=702}, target with {SessionId=target.SessionId+1}, target with {AgentPid=1},
        target with {AgentStartUtcTicks=target.AgentStartUtcTicks+1}, target with {Identity="stale"} })
        await ExpectCode(()=>backend.ShutdownAsync(seat,stale),"backend_identity");
    model.ForeignAccount=true;
    await ExpectCode(()=>backend.ShutdownAsync(seat,target),"backend_identity");
    model.ForeignAccount=false;
    model.HeldKeys=1;
    await ExpectCode(()=>backend.ShutdownAsync(seat,target),"input_release_unverified");
    model.HeldKeys=0;
    model.GuardedShutdown=false;
    await ExpectCode(()=>backend.ShutdownAsync(seat,target),"backend_identity");
    model.GuardedShutdown=true;
    model.UnknownLoginReservation=true;
    Ensure(!(await backend.ProbeAsync(seat)).Capabilities.Contains("seat_shutdown"),"Missing operator evidence enabled shutdown.");
    await ExpectCode(()=>backend.ShutdownAsync(seat,target),"backend_identity");
    model.UnknownLoginReservation=false;
    model.AfterReadiness=()=>model.ControllerInstance=Guid.NewGuid().ToString("N");
    await Expect<IOException>(()=>backend.ShutdownAsync(seat,target));
    model.ControllerInstance=target.ControllerInstance;
    Ensure(model.ShutdownOperations.Count==0,"Stale identity, legacy protocol or unreleased input reached logoff.");

    model.LoginOperations.Clear();
    await backend.ShutdownAsync(seat,target);
    foreach(string missing in new[]{"loggedOff","operationId","controllerInstance","controllerPid","sessionId","agentPid","agentStartUtcTicks"})
    {
        model.OmitShutdownEvidence=missing;
        await Expect<InvalidDataException>(()=>backend.ShutdownAsync(seat,target));
    }
    model.OmitShutdownEvidence=null;
    model.ReplayShutdownReceipt=true;
    await Expect<InvalidDataException>(()=>backend.ShutdownAsync(seat,target));
    model.ReplayShutdownReceipt=false;
    model.DropShutdownResponse=true;
    await Expect<HttpRequestException>(()=>backend.ShutdownAsync(seat,target));
    Ensure(model.ShutdownOperations.Count==10 && model.ShutdownOperations.Distinct().Count()==10 &&
        model.LoginOperations.All(op=>op=="desktop-probe"),"Session shutdown replayed a command or operated the desktop.");
    Console.WriteLine("PASS guarded shutdown: exact child, release state and incarnation, operation-bound receipt, no fallback or retry");
}

static async Task TestCleanupReport(ControllerBackend backend,SeatConfig seat,TestController model,string tokenFile)
{
    model.ControllerPid=600;
    model.ControllerInstance="99999999999999999999999999999999";
    var stamp=await backend.ProbeAsync(seat);
    var operationCount=model.LoginOperations.Count;
    var inputCount=model.Buttons.Count;
    var mutationCount=model.WindowMutations;
    Task<CleanupWindowRead> Read(BackendInfo expected) => backend.ReadCleanupWindowsAsync(seat,stamp.Identity,expected);
    Ensure(stamp.ControllerInstance==model.ControllerInstance,"Controller startup instance was not reported.");
    var read=await Read(stamp);
    var window=read.Windows.EnumerateArray().Single();
    Ensure(read.Peer.ControllerInstance==stamp.ControllerInstance && read.Peer.Identity==stamp.Identity &&
        window.GetProperty("hwnd").GetInt64()==561 && window.GetProperty("className").GetString()=="#32770" &&
        window.GetProperty("isForeground").GetBoolean() && window.GetProperty("extra").GetProperty("preserve").GetBoolean(),
        "Cleanup windows lost native fields or the verified identity.");
    Ensure(model.ReportRequests.SequenceEqual(["status","windows","status"]),"A cleanup report missed a guarded proof.");
    model.ReportRequests.Clear();
    foreach(var invalid in new[] {
        stamp with {ControllerPid=null}, stamp with {ControllerPid=608}, stamp with {ControllerInstance=null},
        stamp with {ControllerInstance="66666666666666666666666666666666"}, stamp with {AgentPid=601},
        stamp with {AgentStartUtcTicks=42}, stamp with {SessionId=stamp.SessionId+1}, stamp with {Identity="stale"}
    })
        await ExpectCode(()=>Read(invalid),"backend_identity");
    model.Guarded=false;
    await ExpectCode(()=>Read(stamp),"backend_identity");
    model.Guarded=true;
    await File.WriteAllTextAsync(tokenFile,new string('0',64));
    await Expect<IOException>(()=>Read(stamp));
    await File.WriteAllTextAsync(tokenFile,model.Token);
    Ensure(model.ReportRequests.Count==0,"An unproven identity reached the guarded windows endpoint.");
    model.TaskWakeAttemptId="11111111111111111111111111111111";
    var cold=await backend.ProbeAsync(seat);
    var oldReceipt=cold with {ControllerInstance=null};
    await Read(oldReceipt); // A historical native receipt can predate the persisted controller GUID.
    await ExpectCode(()=>Read(oldReceipt with {TaskWakeAttemptId="22222222222222222222222222222222"}),"backend_identity");
    model.AfterReportWindows=()=>model.ControllerInstance="77777777777777777777777777777777";
    await ExpectCode(()=>Read(oldReceipt),"backend_identity");
    model.ControllerInstance=cold.ControllerInstance;
    model.AfterReportWindows=()=>model.ControllerPid=601;
    await ExpectCode(()=>Read(cold),"backend_identity");
    model.ControllerPid=cold.ControllerPid;
    model.AfterReportWindows=()=>model.TaskWakeAttemptId="33333333333333333333333333333333";
    await ExpectCode(()=>Read(cold),"backend_identity");
    model.TaskWakeAttemptId=cold.TaskWakeAttemptId;
    model.AfterReportWindows=()=>model.ForeignAccount=true;
    await ExpectCode(()=>Read(cold),"backend_identity");
    model.ForeignAccount=false;
    await Read(cold);
    Ensure(operationCount==model.LoginOperations.Count && inputCount==model.Buttons.Count && mutationCount==model.WindowMutations,
        "Reporting changed desktop state.");
    model.ControllerPid=null;
    model.TaskWakeAttemptId=null;
    model.ControllerInstance=null;
}

sealed class TestController(string sid, int parentSession)
{
    const int AgentPid = 314159;
    readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5));
    string started => startedAt.ToString("O");
    public int AgentProcessId => AgentPid;
    public long AgentStartUtcTicks => startedAt.UtcTicks;
    public string? TaskWakeAttemptId { get; set; }
    public int? ControllerPid { get; set; }
    public string? ControllerInstance { get; set; }
    public Action? AfterReportWindows { get; set; }
    public List<string> ReportRequests { get; } = [];
    public Queue<JsonElement> WindowSamples { get; } = new();
    (string Attempt,int Pid)? nextReceipt;
    bool sampledHiddenFrame;
    public int ChildSession { get; } = parentSession + 100;
    public bool ForeignAccount { get; set; }
    public bool DropAfterStatus { get; set; }
    public bool WindowOpen { get; set; }
    public bool IgnoreClose { get; set; }
    public bool Visible { get; private set; }
    public bool ViewOnly { get; private set; } = true;
    public bool BlackFrame { get; set; }
    public bool MismatchedImage { get; set; }
    public bool BlackPixels { get; set; }
    public bool CorruptPixels { get; set; }
    public bool WakeCap { get; set; }
    public bool OperatorControls { get; set; }
    public bool GuardedShutdown { get; set; }
    public bool UnknownLoginReservation { get; set; }
    public string? OmitShutdownEvidence { get; set; }
    public bool ReplayShutdownReceipt { get; set; }
    public bool DropShutdownResponse { get; set; }
    public List<string> ShutdownOperations { get; } = [];
    public Action? AfterReadiness { get; set; }
    public int HeldKeys { get; set; }
    public string Desktop { get; set; }="ready";
    public bool UnlockJustBeforeOpen { get; set; }
    public TaskCompletionSource? LockedPoll { get; set; }
    public bool Guarded { get; set; }
    public bool LoginReserved { get; private set; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public int WindowMutations { get; private set; }
    public List<string> Buttons { get; } = [];
    public List<string> LoginOperations { get; } = [];

    public void ChangeReceiptAfterHiddenFrame(string attempt,int pid)
    {
        nextReceipt=(attempt,pid);
        sampledHiddenFrame=false;
    }

    public void CloseLoginWindow()
    {
        Visible = false;
        ViewOnly = true;
    }

    public void Register(WebApplication web)
    {
        web.Use(async (context,next) => {
            if (Guarded && context.Request.Path!="/status" &&
                (!context.Request.Path.StartsWithSegments("/guarded") ||
                 context.Request.Headers["X-Seat-Token"]!=Token ||
                 context.Request.Headers["X-Seat-Agent-Started"]!=started ||
                 context.Request.Headers["X-Seat-Session"]!=ChildSession.ToString())) {
                context.Response.StatusCode=401;
                return;
            }
            await next(context);
        });
        object Status(HttpContext context) {
            if (DropAfterStatus) context.Response.Headers.Connection = "close";
            if (context.Request.Path=="/guarded/status") ReportRequests.Add("status");
            return new { ok = true, data = new {
                seatId = "adapter-test", backend = "ordinary-wts", build = Guarded ? "agentdesk-pool-v1" : "same-account-multiple-experiment-20261206",
                capabilities = new { guardedRequests=Guarded,localToken=Guarded,nativeLogin=Guarded,
                    desktopReadiness=WakeCap,releaseInput=WakeCap,operatorControls=OperatorControls,guardedShutdown=GuardedShutdown },
                taskWakeAttemptId=TaskWakeAttemptId,controllerPid=ControllerPid,controllerInstance=ControllerInstance,
                nativeLoginReserved=UnknownLoginReservation?(bool?)null:LoginReserved, nativeLoginWindowOpen=LoginReserved && Visible,
                rdpConnected = true, agentOnline = true, windowVisibleOnScreen = Visible,
                sameAccountDifferentSessions = true, viewOnly = ViewOnly, hostUserSid = sid, hostSessionId = parentSession,
                childSessionId = ChildSession, agent = new {
                    sessionId = ChildSession, processId = AgentPid, startedAtUtc = started, userSid = ForeignAccount ? "another-user" : sid,
                    isRemoteSession = true, screenWidth = 1, screenHeight = 1
                }
            }};
        }
        web.MapGet("/status",Status);
        web.MapPost("/guarded/status",Status);
        web.MapPost("/guarded/windows", () => {
            ReportRequests.Add("windows");
            AfterReportWindows?.Invoke();
            AfterReportWindows=null;
            return new {ok=true,data=WindowSamples.TryDequeue(out var sample)?sample:DeskJson.Element(new[] {new {hwnd=561L,className="#32770",title="Save changes?",processId=535,
                processName="ReportFixture",left=10,top=12,width=120,height=80,isForeground=true,isMinimized=false,
                extra=new {preserve=true}}})};
        });
        web.MapPost("/guarded/seat/readiness", () => {
            LoginOperations.Add("desktop-probe");
            AfterReadiness?.Invoke();
            AfterReadiness=null;
            if(sampledHiddenFrame && nextReceipt is { } receipt)
            {
                TaskWakeAttemptId=receipt.Attempt;
                ControllerPid=receipt.Pid;
                nextReceipt=null;
            }
            string desktop=Desktop;
            if(LoginReserved && desktop=="locked") LockedPoll?.TrySetResult();
            return new { ok=true,data=new {desktopReady=desktop=="ready",sessionLocked=desktop=="locked",
                width=1,height=1,heldKeys=HeldKeys,heldButtons=0} };
        });
        web.MapPost("/guarded/seat/shutdown",async (HttpContext context) => {
            var body=await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
            var op=body.GetProperty("operationId").GetString();
            var birth=AgentStartUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if(!GuardedShutdown || !Guarded || HeldKeys!=0 || LoginReserved || Visible || !ViewOnly ||
                context.Request.Headers["X-Seat-Controller"]!=ControllerInstance || !Guid.TryParseExact(op,"N",out _) ||
                !body.GetProperty("confirm").GetBoolean() || body.GetProperty("controllerInstance").GetString()!=ControllerInstance ||
                body.GetProperty("controllerPid").GetInt32()!=ControllerPid || body.GetProperty("sessionId").GetInt32()!=ChildSession ||
                body.GetProperty("agentPid").GetInt32()!=AgentPid || body.GetProperty("agentStartUtcTicks").GetString()!=birth)
                return Results.Conflict();
            ShutdownOperations.Add(op!);
            if(DropShutdownResponse) {context.Abort();return Results.Empty;}
            var proof=new Dictionary<string,object?> {["loggedOff"]=true,["operationId"]=ReplayShutdownReceipt?ShutdownOperations[0]:op,
                ["controllerInstance"]=ControllerInstance,["controllerPid"]=ControllerPid,["sessionId"]=ChildSession,
                ["agentPid"]=AgentPid,["agentStartUtcTicks"]=birth};
            if(OmitShutdownEvidence!=null) proof.Remove(OmitShutdownEvidence);
            return Results.Json(new{ok=true,data=proof});
        });
        web.MapPost("/guarded/seat/operator", (HttpRequest request) => {
            if(!OperatorControls || request.Headers["X-Seat-Controller"]!=ControllerInstance) return Results.Conflict();
            LoginOperations.Add("operator-open");
            LoginReserved=true; Visible=true; ViewOnly=false;
            return Results.Json(new {ok=true,data=new{}});
        });
        web.MapPost("/guarded/keyboard/type",()=> new {ok=true,data=new {typed=true}});
        web.MapPost("/guarded/input/release",()=> {
            LoginOperations.Add("release");
            return new {ok=true,data=new {released=true}};
        });
        web.MapPost("/guarded/seat/operator-hide",async (HttpRequest request) => {
            var body=await JsonSerializer.DeserializeAsync<JsonElement>(request.Body);
            if(!OperatorControls || request.Headers["X-Seat-Controller"]!=ControllerInstance ||
               body.GetProperty("onlyIfClosed").GetBoolean() && Visible) return Results.Conflict();
            CloseLoginWindow();
            return Results.Json(new {ok=true,data=new{}});
        });
        web.MapPost("/guarded/seat/login", async (HttpRequest request) => {
            var body=await JsonSerializer.DeserializeAsync<JsonElement>(request.Body);
            if(body.TryGetProperty("requireLocked",out var required) && required.GetBoolean())
            {
                if(UnlockJustBeforeOpen) { Desktop="ready"; UnlockJustBeforeOpen=false; }
                if(Desktop!="locked" || HeldKeys!=0) return Results.Conflict(new {ok=false,error="Lock was not confirmed."});
            }
            LoginOperations.Add("native-login");
            LoginReserved = true;
            Visible = true;
            ViewOnly = false;
            return Results.Json(new { ok = true, data = new { nativeLoginWindowOpen = true } });
        });
        web.MapPost("/seat/show", () => {
            LoginOperations.Add("show");
            Visible = true;
            return new { ok = true, data = new { windowVisibleOnScreen = true } };
        });
        IResult Hide() {
            LoginOperations.Add("hide");
            Visible = false;
            if(LoginReserved) ViewOnly=true;
            return Results.Json(new { ok = true, data = new { windowVisibleOnScreen = false } });
        }
        async Task<IResult> SetViewOnly(HttpRequest request) {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body);
            ViewOnly = body.GetProperty("viewOnly").GetBoolean();
            if (ViewOnly) LoginReserved = false;
            LoginOperations.Add(ViewOnly ? "view-only" : "interactive");
            return Results.Json(new { ok = true, data = new { viewOnly = ViewOnly } });
        }
        IResult Screenshot() {
            if (!ViewOnly || LoginReserved || WakeCap && Desktop!="ready") throw new InvalidOperationException("Unsafe capture during operator input");
            LoginOperations.Add("frame");
            if(!Visible && nextReceipt!=null) sampledHiddenFrame=true;
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4//8/AAX+Av4N70a4AAAAAElFTkSuQmCC");
            if (MismatchedImage) png[19] = 2;
            if (BlackPixels) png=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYGAAAAAEAAH2FzhVAAAAAElFTkSuQmCC");
            if (CorruptPixels) png[41]=0;
            return Results.Json(new { ok = true, data = new { width = 1, height = 1, mimeType = "image/png", isAllBlack = BlackFrame, imageBase64 = png } });
        }
        foreach (string prefix in new[] { "", "/guarded" }) {
            web.MapPost(prefix+"/seat/hide",Hide);
            web.MapPost(prefix+"/seat/viewonly",SetViewOnly);
            web.MapPost(prefix+"/screenshot",Screenshot);
        }
        web.MapPost("/selftest/read", () => new { ok = true, data = new { open = WindowOpen } });
        web.MapPost("/selftest/open", () => {
            WindowMutations++;
            WindowOpen = true;
            return new { ok = true, data = new { hwnd = 17 } };
        });
        web.MapPost("/selftest/close", () => {
            WindowMutations++;
            if (!IgnoreClose) WindowOpen = false;
            return new { ok = true, data = new { closed = true } };
        });
        web.MapPost("/windows", () => new { ok = true, data = WindowOpen
            ? new[] { new { hwnd = 17, processId = AgentPid, title = "AiDesktopSeat SelfTest" } } : Array.Empty<object>() });
        web.MapPost("/mouse/click", async (HttpRequest request) => {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body);
            string button = body.TryGetProperty("button", out var b) ? b.GetString()! : "left";
            string action = body.TryGetProperty("action", out var a) ? a.GetString()! : "click";
            Buttons.Add(button + ":" + action);
            return new { ok = true, data = new { button, action } };
        });
    }
}
