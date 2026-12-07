using System.Collections.Concurrent;
using System.Text.Json;
using AgentDesk.Core;

static partial class Tests
{
    static readonly JsonElement Empty=DeskJson.Element(new{});
    static string Str(JsonElement j,string key)=>j.GetProperty(key).GetString()!;
    static long Gen(JsonElement j)=>j.GetProperty("leaseGeneration").GetInt64();
    static void Check(bool ok,string reason) { if(!ok) throw new Exception(reason); }
    static async Task Rejected(Func<Task> run,int code)
    {
        try { await run(); } catch(DeskException ex) when(ex.Status==code) {return;}
        throw new Exception($"Expected rejection {code}.");
    }
    sealed class Fixture : IDisposable
    {
        public readonly string Dir=Path.Combine(Path.GetTempPath(),"agentdesk-tests-"+Guid.NewGuid().ToString("N"));
        public readonly Fake Backend=new();
        public readonly SeatConfig[] Configs;
        public Pool P;
        public Fixture(int seats=1)
        {
            Configs=Enumerable.Range(1,seats).Select(i=>new SeatConfig($"s{i}","fixture")).ToArray();
            P=new(Dir,Configs,Backend);
        }
        public Task Ready()=>P.RefreshAsync();
        public JsonElement Get(string title,string[]? caps=null)=>P.Acquire(new("test","test agent",title,caps));
        public JsonElement Status(JsonElement t)=>P.Status(Str(t,"taskId"),Str(t,"leaseToken"));
        public string StatusName(JsonElement t)=>Str(Status(t),"status");
        public Task Complete(JsonElement t)=>P.AgentFinishAsync(Str(t,"taskId"),Str(t,"leaseToken"),Gen(Status(t)),true);
        public Task Act(JsonElement t,string action,object args,long? display=null)=>P.AgentActionAsync(Str(t,"taskId"),
            Str(t,"leaseToken"),Gen(Status(t)),action,DeskJson.Element(args),display);
        public Task UI(JsonElement t,string action)=>P.ControlTaskAsync(Str(t,"taskId"),Gen(Status(t)),action);
        public void Dispose(){P.Dispose();Directory.Delete(Dir,true);}
    }
    class Fake : ISeatBackend,INativeLoginBackend
    {
        public bool FailClean,Duplicate,FailRelease,FailFrame;
        public int Width=1280;
        public readonly HashSet<string> Offline=[];
        public readonly Dictionary<string,BackendInfo> Reports=[];
        public Func<SeatConfig,Task<BackendInfo>?>? ProbeInstead { get; set; }
        public readonly ConcurrentQueue<string> LoginIdentities=new();
        public JsonElement Windows=DeskJson.Element(Array.Empty<object>());
        public TaskCompletionSource? ActionEntered,AllowAction;
        public readonly ConcurrentQueue<string> Calls=new();
        public Task<BackendInfo> ProbeAsync(SeatConfig s)
        {
            if(ProbeInstead?.Invoke(s) is {} sample) return sample;
            if (Offline.Contains(s.Id)) throw new IOException("offline");
            if (Reports.TryGetValue(s.Id,out var report)) return Task.FromResult(report);
            return Task.FromResult(new BackendInfo("pinned-"+s.Id,Duplicate?2:int.Parse(s.Id[1..])+1,Width,800,
                ["screenshot","keyboard_type","mouse_move","window_list","selftest_open","selftest_read","app_launch","resize","native_login"]));
        }
        public async Task<JsonElement> CallAsync(SeatConfig s,string identity,string action,JsonElement args)
        {
            Calls.Enqueue(s.Id+"/"+action);
            if (action=="window_list") return Windows;
            if (action=="keyboard_type" && AllowAction!=null)
            {ActionEntered!.TrySetResult();await AllowAction.Task;}
            if (action=="selftest_open") Calls.Enqueue("run/"+Str(args,"taskId"));
            if (action=="screenshot") return DeskJson.Element(new{width=Width,height=800});
            if (action=="resize") {Width=args.GetProperty("width").GetInt32();return args;}
            return Empty;
        }
        public Task ReleaseAsync(SeatConfig s,string identity)
        {
            Calls.Enqueue(s.Id+"/release");
            if(FailRelease) throw new IOException("held input unconfirmed");
            return Task.CompletedTask;
        }
        public Task OpenLoginAsync(SeatConfig s,string identity)
        {
            LoginIdentities.Enqueue(identity);
            Calls.Enqueue(s.Id+"/open-login");
            return Task.CompletedTask;
        }
        public Task<BackendInfo> ReturnLoginAsync(SeatConfig s,string identity)
        {
            Calls.Enqueue(s.Id+"/verify-login");
            if(FailFrame) throw new IOException("new screenshot failed");
            return ProbeAsync(s);
        }
        public async Task CleanupAsync(SeatConfig s,string identity,string owner,IReadOnlyList<OwnedApp> apps)
        {
            Calls.Enqueue("cleanup/"+owner);
            await Task.Yield();
            if (FailClean) throw new IOException("fixture cleanup unconfirmed");
        }
    }
    static async Task QueueAndAuth()
    {
        using var f=new Fixture(2);await f.Ready();
        var a=f.Get("A");var b=f.Get("B");var c=f.Get("C");var d=f.Get("D");
        Check(f.StatusName(c)=="queued" && Str(a,"seatId")!=Str(b,"seatId"),"distinct leases");
        await Rejected(()=>Task.FromResult(f.P.Status(Str(a,"taskId"),Str(b,"leaseToken"))),401);
        Check(!f.P.Snapshot("viewer").GetRawText().Contains(Str(a,"leaseToken")),"token leak");
        await f.Complete(b);Check(f.StatusName(c)=="running" && f.StatusName(d)=="queued","FIFO");
        await f.UI(a,"pause");Check(f.StatusName(d)=="queued","pause retains seat");
        await Rejected(()=>f.P.AgentFinishAsync(Str(a,"taskId"),Str(a,"leaseToken"),Gen(a),true),409);
        await f.UI(a,"end");Check(f.StatusName(a)=="ended" && f.StatusName(d)=="running","end versus completion");
        Check(!f.Backend.Calls.Any(x=>x.EndsWith("/release")),"read-only lease should not synthesize input");
    }
    static async Task Concurrency()
    {
        using var f=new Fixture();await f.Ready();
        var a=f.Get("A");var b=f.Get("B");
        f.Backend.AllowAction=new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Backend.ActionEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var active=f.Act(a,"keyboard_type",new{text="atomic"});
        await f.Backend.ActionEntered.Task;
        var queued=f.Act(a,"keyboard_type",new{text="stale"});
        var owner="viewer-a";
        var takeover=f.P.TakeoverAsync("s1",Str(a,"taskId"),Gen(a),owner,true);
        var panic=f.P.SettingsAsync(null,null,true);
        Check(!panic.IsCompleted && !takeover.IsCompleted,"panic must await concurrent transition and input");
        f.Backend.AllowAction.SetResult();
        await Rejected(()=>active,409);await Rejected(()=>queued,409);
        await takeover;await panic;
        Check(f.StatusName(a)=="paused" && f.StatusName(b)=="queued","panic reconciliation");
        Check(f.Backend.Calls.Count(x=>x.EndsWith("/keyboard_type"))==1,"late input dispatched");
        Check(f.Backend.Calls.Contains("s1/release"),"held input not released");
        await f.P.SettingsAsync(null,null,false);
        await f.P.SetWaitingAsync(Str(a,"taskId"),Str(a,"leaseToken"),Gen(f.Status(a)),true);
        await f.UI(a,"pause");await f.P.TakeoverAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),owner,true);
        await Rejected(()=>f.P.ManualInputAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),"wrong","keyboard_type",DeskJson.Element(new{text="!"}),null),409);
        await f.P.TakeoverAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),owner,false);
        await f.UI(a,"resume");Check(f.StatusName(a)=="waiting","wait status lost through manual control");
    }
    static async Task Reservations()
    {
        using var f=new Fixture(2);await f.Ready();
        var a=f.Get("A",["checkpoint"]);var busy=f.Get("busy");var c=f.Get("incoming");var other=f.Get("other");
        await f.Act(a,"selftest_open",new{});
        var original=Gen(a);
        await f.P.PreemptAsync(Str(c,"taskId"),"s1",Str(a,"taskId"),original,"checkpoint");
        Check(f.StatusName(a)=="running" && f.StatusName(c)=="queued","checkpoint was simulated");
        await Rejected(()=>f.P.ConfirmCheckpointAsync(Str(a,"taskId"),Str(a,"leaseToken"),original,"wrong","file1"),409);
        await f.Complete(busy);
        Check(f.StatusName(other)=="running" && f.StatusName(c)=="queued","reserved seat stolen");
        var req=Str(f.Status(a),"checkpointRequestId");
        await f.P.ConfirmCheckpointAsync(Str(a,"taskId"),Str(a,"leaseToken"),original,req,"saved-state");
        Check(f.StatusName(a)=="queued" && Str(f.Status(c),"seatId")=="s1","wrong preemption target");
        await f.Complete(other);
        Check(Str(f.Status(a),"seatId")=="s2" && Gen(f.Status(a))>original,"lease generation reused after move");
        Check(Str(f.Status(a),"checkpointRef")=="saved-state","lost checkpoint");
        await Rejected(()=>f.P.AgentFinishAsync(Str(a,"taskId"),Str(a,"leaseToken"),original,true),409);
        await f.Act(a,"selftest_open",new{});
        Check(f.Backend.Calls.Where(x=>x.StartsWith("run/")).Distinct().Count()==2,"cleanup run identity reused");
    }
    static async Task Recovery()
    {
        using var f=new Fixture();await f.Ready();
        var a=f.Get("A");var b=f.Get("B");
        f.Backend.FailClean=true;
        await Rejected(()=>f.Complete(a),503);
        Check(f.StatusName(a)=="needs_attention" && f.StatusName(b)=="queued","unconfirmed cleanup released seat");
        f.P.Dispose();f.P=new Pool(f.Dir,f.Configs,f.Backend);await f.Ready();
        Check(f.StatusName(a)=="needs_attention" && f.StatusName(b)=="queued","restart reassigned occupied seat");
        f.Backend.FailClean=false;
        await f.P.RetryCleanAsync("s1",Str(a,"taskId"),Gen(f.Status(a)));
        Check(f.StatusName(a)=="completed" && f.StatusName(b)=="running","retry lost intended outcome");
        var before=Gen(f.Status(b));
        f.P.Dispose();f.P=new Pool(f.Dir,f.Configs,f.Backend);await f.Ready();
        Check(f.StatusName(b)=="needs_attention" && Gen(f.Status(b))>before,"restart admitted old lease");
    }
    static async Task DisplayAndWindows()
    {
        using var f=new Fixture();await f.Ready();var a=f.Get("A");
        long oldDisplay=a.GetProperty("displayGeneration").GetInt64();
        f.Backend.Width=1600;
        await Rejected(()=>f.Act(a,"mouse_move",new{x=8,y=8},oldDisplay),409);
        Check(!f.Backend.Calls.Contains("s1/mouse_move"),"dispatched against obsolete display");
        await f.Act(a,"mouse_move",new{x=8,y=8},f.Status(a).GetProperty("displayGeneration").GetInt64());
        f.Backend.Windows=DeskJson.Element(new[]{new{hwnd=123,processId=42}});
        await Rejected(()=>f.Complete(a),503);
        Check(f.StatusName(a)=="needs_attention","unowned surviving window lost");
        var owner="remediation-viewer";
        await f.P.RemediateAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),owner,true);
        Check(f.Status(a).GetProperty("task").GetProperty("remediating").GetBoolean(),"missing remediation guard");
        await Rejected(()=>f.Act(a,"keyboard_type",new{text="forbidden"}),409);
        await Rejected(()=>f.P.TakeoverAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),owner,false),409);
        await Rejected(()=>f.P.RemediateAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),"other",false),409);
        await f.P.SettingsAsync(null,null,true);await f.P.SettingsAsync(null,null,false);
        Check(f.StatusName(a)=="needs_attention","panic returned quarantined task to agent");
        await f.P.RemediateAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),owner,true);
        await f.P.RemediateAsync("s1",Str(a,"taskId"),Gen(f.Status(a)),owner,false);
        f.Backend.Windows=DeskJson.Element(Array.Empty<object>());
        await f.P.RetryCleanAsync("s1",Str(a,"taskId"),Gen(f.Status(a)));
        Check(f.StatusName(a)=="completed","visible-window reconciliation");
    }
    static async Task ProvisioningAndCaps()
    {
        using var f=new Fixture(3);await f.P.SettingsAsync(3,null,null);
        f.Backend.Offline.UnionWith(["s2","s3"]);await f.Ready();
        var a=f.Get("A");var b=f.Get("B");
        Check(f.P.BeginProvision()=="s2","first missing controller");
        await f.P.FinishProvisionAsync("s2","sign in");Check(f.P.BeginProvision()=="s3","one failed setup blocked all seats");
        await f.P.FinishProvisionAsync("s3","sign in");Check(f.P.BeginProvision()==null,"setup retry storm");
        f.Backend.Offline.Clear();f.Backend.Duplicate=true;await f.Ready();
        Check(f.StatusName(b)=="queued","duplicate WTS assigned twice");
        f.Backend.Duplicate=false;await f.Ready();Check(f.StatusName(b)=="running","healthy seat unavailable");
        var c=f.Get("C");var d=f.Get("D");
        await f.P.SettingsAsync(2,null,null);
        Check(f.StatusName(c)=="running" && f.StatusName(d)=="queued","capacity decrease interrupted occupant");
        await f.Complete(c);Check(f.StatusName(d)=="queued","retired seat reused");
        await f.Complete(a);Check(f.StatusName(d)=="running","available in-capacity seat ignored");
    }
    static async Task ConcurrentAcquires()
    {
        using var f=new Fixture(2);await f.Ready();
        var jobs=await Task.WhenAll(Enumerable.Range(1,20).Select(i=>Task.Run(()=>f.Get(i.ToString()))));
        Check(jobs.Count(x=>Str(x,"status")=="running")==2,"over-allocation");
        Check(jobs.Select(x=>Str(x,"leaseToken")).Distinct().Count()==20,"token collision");
        var request=new AcquireRequest("client","agent","retry",null,new string('x',40));
        var first=f.P.Acquire(request);var repeat=f.P.Acquire(request);
        Check(Str(first,"leaseToken")==Str(repeat,"leaseToken") && Str(first,"taskId")==Str(repeat,"taskId"),"acquire retry duplicated lease");
    }
    static Task InvalidState()
    {
        using var f=new Fixture();f.P.Dispose();
        var path=Path.Combine(f.Dir,"pool.json");
        File.WriteAllText(path,"{}");
        try { using var unexpected=new Pool(f.Dir,f.Configs,f.Backend); }
        catch(InvalidDataException)
        {
            Check(File.ReadAllText(path)=="{}","corrupted state replaced");return Task.CompletedTask;
        }
        throw new Exception("Incomplete persisted state was accepted.");
    }
    static JsonElement SeatView(Fixture f,string owner="A")=>f.P.Snapshot(owner).GetProperty("seats")[0];
    static async Task LoginReservation()
    {
        using var f=new Fixture();await f.Ready();
        await f.P.NativeLoginAsync("s1",null,Gen(SeatView(f)),"A",true);
        var waiting=f.Get("wait for operator");
        Check(f.StatusName(waiting)=="queued" && Str(SeatView(f),"status")=="login","login did not reserve idle desktop");
        Check(SeatView(f).GetProperty("nativeLoginOwner").GetBoolean() && !SeatView(f,"B").GetProperty("nativeLoginOwner").GetBoolean(),"UI ownership leak");
        await Rejected(()=>f.P.NativeLoginAsync("s1",null,Gen(SeatView(f)),"B",false),409);
        await Rejected(()=>f.P.FrameAsync("s1",null,null),409);
        f.Backend.FailFrame=true;
        await Rejected(()=>f.P.NativeLoginAsync("s1",null,Gen(SeatView(f)),"A",false),503);
        Check(f.StatusName(waiting)=="queued" && Str(SeatView(f),"nativeLogin")=="needs_attention","failed verification recycled seat");
        f.P.Dispose();f.P=new Pool(f.Dir,f.Configs,f.Backend);await f.Ready();
        Check(f.StatusName(waiting)=="queued" && SeatView(f,"B").GetProperty("canLogin").GetBoolean(),"restart forgot reservation");
        await Rejected(()=>f.P.NativeLoginAsync("s1",null,Gen(SeatView(f)),"B",false),409);
        await f.P.NativeLoginAsync("s1",null,Gen(SeatView(f)),"B",true);
        f.Backend.FailFrame=false;
        await f.P.NativeLoginAsync("s1",null,Gen(SeatView(f)),"B",false);
        Check(f.StatusName(waiting)=="running","verified free seat not returned to FIFO");
    }
    static async Task LoginFences()
    {
        using var f=new Fixture();await f.Ready();
        var t=f.Get("in-flight");var id=Str(t,"taskId");
        f.Backend.AllowAction=new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Backend.ActionEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var current=f.Act(t,"keyboard_type",new{text="old"});
        await f.Backend.ActionEntered.Task;
        var late=f.Act(t,"keyboard_type",new{text="later"});
        var opening=f.P.NativeLoginAsync("s1",id,Gen(SeatView(f)),"A",true);
        Check(f.StatusName(t)=="paused" && !opening.IsCompleted && !f.Backend.Calls.Contains("s1/open-login"),"native window opened before input drain");
        f.Backend.AllowAction.SetResult();
        await Rejected(()=>current,409);await Rejected(()=>late,409);await opening;
        var timeline=f.Backend.Calls.ToList();
        Check(timeline.IndexOf("s1/release")<timeline.IndexOf("s1/open-login") && timeline.Count(x=>x=="s1/keyboard_type")==1,"input crossed login fence");
        await Rejected(()=>f.UI(t,"resume"),409);
        await Rejected(()=>f.Act(t,"screenshot",new{}),409);
        await Rejected(()=>f.Complete(t),409);
        await f.P.NativeLoginAsync("s1",id,Gen(SeatView(f)),"A",false);
        Check(f.StatusName(t)=="paused","agent resumed without operator consent");
        await f.UI(t,"resume");
        await f.Act(t,"keyboard_type",new{text="again"});
        f.Backend.FailRelease=true;
        int opens=f.Backend.Calls.Count(op=>op=="s1/open-login");
        await Rejected(()=>f.P.NativeLoginAsync("s1",id,Gen(SeatView(f)),"A",true),503);
        Check(f.StatusName(t)=="needs_attention" && Str(SeatView(f),"nativeLogin")=="needs_attention" &&
            f.Backend.Calls.Count(op=>op=="s1/open-login")==opens,"unconfirmed input release opened the native desktop");
        await Rejected(()=>f.P.NativeLoginAsync("s1",id,Gen(SeatView(f)),"A",false),503);
        Check(SeatView(f).GetProperty("inputReleasePending").GetBoolean(),"unconfirmed release cleared");
        f.Backend.FailRelease=false;
        await f.P.NativeLoginAsync("s1",id,Gen(SeatView(f)),"A",false);
        Check(f.StatusName(t)=="needs_attention" && !SeatView(f).GetProperty("inputReleasePending").GetBoolean(),"lost quarantine or input receipt");
    }
    sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    static async Task Heartbeats()
    {
        using var f=new Fixture();f.P.Dispose();
        var clock=new TestClock();f.P=new Pool(f.Dir,f.Configs,f.Backend,TimeSpan.FromSeconds(45),clock);
        await f.Ready();var a=f.Get("A");var b=f.Get("B");
        await f.Act(a,"keyboard_type",new{text="work"});
        clock.Now+=TimeSpan.FromSeconds(44);await f.P.HeartbeatAsync(Str(a,"taskId"),Str(a,"leaseToken"),Gen(a));
        clock.Now+=TimeSpan.FromSeconds(40);await f.P.ExpireHeartbeatsAsync();
        Check(f.StatusName(a)=="running","heartbeat did not renew");
        clock.Now+=TimeSpan.FromSeconds(6);await f.P.ExpireHeartbeatsAsync();
        Check(f.StatusName(a)=="paused" && f.StatusName(b)=="queued" && f.Backend.Calls.Contains("s1/release"),"orphan lease reused");
        await Rejected(()=>f.UI(a,"resume"),409);
        var gen=Gen(f.Status(a));await f.P.HeartbeatAsync(Str(a,"taskId"),Str(a,"leaseToken"),gen);
        await f.UI(a,"resume");
        await f.P.DisconnectAsync(Str(a,"taskId"),Str(a,"leaseToken"),Gen(f.Status(a)));
        Check(f.StatusName(a)=="paused","EOF did not retain + pause");
        var c=f.Get("new alive request");
        await f.UI(a,"end");
        Check(f.StatusName(b)=="queued" && f.StatusName(c)=="running","expired queue ticket took a seat");
        await f.P.DisconnectAsync(Str(b,"taskId"),Str(b,"leaseToken"),Gen(f.Status(b)));
        Check(f.StatusName(b)=="ended","queued disconnect left orphan request");
    }
    static async Task ExperimentalAllocationGate()
    {
        string dir=Path.Combine(Path.GetTempPath(),"agentdesk-gate-"+Guid.NewGuid().ToString("N"));
        var configs=new[]{new SeatConfig("s1","fixture"),new SeatConfig("s2","fixture")};
        var backend=new Fake();
        string? gateReason="实验模式尚未完成本机自测。";
        try
        {
            using var pool=new Pool(dir,configs,backend,allocationGate:()=>gateReason,
                hostCompatibility:()=>new{mode="experimental",selfTestStatus=gateReason==null?"passed":"pending"});
            await pool.RefreshAsync();
            var t1=pool.Acquire(new("c","agent","Task 1"));
            var t2=pool.Acquire(new("c","agent","Task 2"));
            var t3=pool.Acquire(new("c","agent","Task 3"));
            var t4=pool.Acquire(new("c","agent","Task 4"));
            Check(Str(t1,"status")=="queued" && Str(t2,"status")=="queued" && Str(t3,"status")=="queued" && Str(t4,"status")=="queued",
                "experimental gate must hold all tasks queued before local self-test passes");
            var snap=pool.Snapshot("viewer");
            Check(snap.GetProperty("compatibility").GetProperty("mode").GetString()=="experimental","experimental badge missing");
            // Preempt must also be blocked while gated
            var s1=snap.GetProperty("seats")[0];
            await Rejected(()=>pool.PreemptAsync(Str(t1,"taskId"),"s1",null,Gen(s1),"assign"),409);
            // Unlock gate after local self-test passes -> default 2 running + 2 queued!
            gateReason=null;
            pool.NotifyGateChanged();
            Check(Str(pool.Status(Str(t1,"taskId"),Str(t1,"leaseToken")),"status")=="running" &&
                  Str(pool.Status(Str(t2,"taskId"),Str(t2,"leaseToken")),"status")=="running" &&
                  Str(pool.Status(Str(t3,"taskId"),Str(t3,"leaseToken")),"status")=="queued" &&
                  Str(pool.Status(Str(t4,"taskId"),Str(t4,"leaseToken")),"status")=="queued",
                  "unlocking experimental gate must allocate 2 running + 2 queued");
            var running=pool.Status(Str(t1,"taskId"),Str(t1,"leaseToken"));
            var arguments=DeskJson.Element(new{text="fixture"});
            await pool.AgentActionAsync(Str(t1,"taskId"),Str(t1,"leaseToken"),Gen(running),"keyboard_type",arguments,null);
            int sent=backend.Calls.Count(x=>x=="s1/keyboard_type");
            gateReason="Windows session environment changed.";
            await Rejected(()=>pool.AgentActionAsync(Str(t1,"taskId"),Str(t1,"leaseToken"),Gen(running),"keyboard_type",arguments,null),409);
            Check(backend.Calls.Count(x=>x=="s1/keyboard_type")==sent,"An active lease dispatched input while gated.");
            await pool.ControlTaskAsync(Str(t1,"taskId"),Gen(running),"pause");
            var paused=pool.Status(Str(t1,"taskId"),Str(t1,"leaseToken"));
            await Rejected(()=>pool.ControlTaskAsync(Str(t1,"taskId"),Gen(paused),"resume"),409);
            Check(backend.Calls.Contains("s1/release"),"Cleanup could not release held input after revocation.");
            await pool.ControlTaskAsync(Str(t1,"taskId"),Gen(paused),"end");
            Check(Str(pool.Status(Str(t3,"taskId"),Str(t3,"leaseToken")),"status")=="queued",
                "Finishing an existing lease reopened a gated queue.");
        }
        finally { Directory.Delete(dir,true); }
    }
    static async Task SelfTestSeatReservation()
    {
        using var f=new Fixture(2);
        await f.Ready();
        bool committed=false;
        await Rejected(()=>f.P.WithSelfTestSeatsAsync(2, seats=>
        {
            var first=seats[0];
            f.Backend.Reports[first.Config.Id]=first.Info with {ControllerPid=9876};
            return Task.CompletedTask;
        }, _=>committed=true),409);
        Check(!committed,"A replaced controller retained the preceding joint proof.");
        f.Backend.Reports.Clear();
        var observed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checking=f.P.WithSelfTestSeatsAsync(2, async seats =>
        {
            Check(seats.Count==2 && seats.All(s=>s.Info.Width>0),"Missing online seat for examination.");
            observed.SetResult();
            await finish.Task;
        }, _=>committed=true);
        await observed.Task;
        var task=f.Get("waiting");
        Check(f.StatusName(task)=="queued","A task acquired a seat during self-test.");
        await Rejected(()=>f.P.WithSelfTestSeatsAsync(2,_=>Task.CompletedTask,_=>{}),409);
        await f.P.SettingsAsync(1,null,null);
        finish.SetResult();
        await Rejected(()=>checking,409);
        Check(!committed && f.StatusName(task)=="running","An obsolete receipt was committed or a seat remained reserved.");
        await Rejected(()=>f.P.WithSelfTestSeatsAsync(1,_=>throw new Exception("Busy seat was examined."),_=>{}),409);
    }
    public static async Task Main()
    {
        foreach(var test in new Func<Task>[]{QueueAndAuth,Concurrency,Reservations,Recovery,DisplayAndWindows,ProvisioningAndCaps,ConcurrentAcquires,Heartbeats,InvalidState,LoginReservation,LoginFences,OperatorStartup,DynamicCapacity,RetireCancelledWake,RetireIdleQuarantine,RetirePendingInput,RetireOperatorStartup,ShutdownFences,ShutdownRecovery,ShutdownTargetGuards,ShutdownWakeReservations,ColdWakeFifo,WakeOwnership,WakeRecovery,WakeIdentity,WakeLateFrame,GateClosesDuringWake,AssignedUnlock,ColdMigration,ColdReceiptFences,WakeUnlockDeadline,CleanupWindowReport,HistoricalCleanupWindowReport,SystemWindowAssessment,SystemWindowOwnedApplication,ExperimentalAllocationGate,SelfTestSeatReservation})
        {
            await test().WaitAsync(TimeSpan.FromSeconds(15));Console.WriteLine("PASS "+test.Method.Name);
        }
    }
}
