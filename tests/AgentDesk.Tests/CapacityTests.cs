using System.Text.Json;
using AgentDesk.Core;

static partial class Tests
{
    static string[] VisibleIds(Pool p)=>p.Snapshot("owner").GetProperty("seats").EnumerateArray()
        .Select(s=>Str(s,"id")).ToArray();
    static JsonElement Card(Pool p,int n)=>p.Snapshot("owner").GetProperty("seats").EnumerateArray().Single(s=>Str(s,"id")==SeatAddress.Id(n));
    static async Task RetireCancelledWake()
    {
        using var f=new WFixture(2);
        f.Online("s1");await f.P.RefreshAsync();
        var first=f.Acquire("work stays on s1");await f.Finish(f.Begin());
        var waiting=f.Acquire("holds s2 while preparing");var worker=f.Begin();
        f.Online(worker.Id);
        f.B.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.B.Proceed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishing=f.Finish(worker);
        await f.B.Entered.Task;
        try
        {
            await f.P.SettingsAsync(1,null,null);
            var draining=f.P.Snapshot("owner").GetProperty("seats")[1];
            Check(Str(draining,"id")=="s2" && draining.GetProperty("retiring").GetBoolean() &&
                draining.GetProperty("wakeCancellationPending").GetBoolean() && draining.GetProperty("transitionPending").GetBoolean(),
                "Retired startup disappeared before its helper returned.");
            Check(draining.GetProperty("taskId").ValueKind==JsonValueKind.Null && draining.GetProperty("reservedTaskId").ValueKind==JsonValueKind.Null &&
                Str(f.Status(waiting),"status")=="queued" && f.Startup(waiting).ValueKind==JsonValueKind.Null &&
                Str(f.Status(first),"status")=="running","Draining worker retained the task or disturbed the occupied seat.");
        }
        finally { f.B.Proceed.SetResult();await finishing; }
        Check(VisibleIds(f.P).SequenceEqual(["s1"]) && f.B.Live.ContainsKey("s2"),"Late verification resurrected or removed the retired desktop.");
        f.Restart();
        Check(VisibleIds(f.P).SequenceEqual(["s1"]) && Str(f.Status(waiting),"status")=="queued","Restart exposed the hidden workstation or lost the queue.");
        await f.P.RefreshAsync();
        await f.P.DisconnectAsync(Str(waiting,"taskId"),Str(waiting,"leaseToken"),Gen(f.Status(waiting)));
        await f.P.ControlTaskAsync(Str(first,"taskId"),Gen(f.Status(first)),"end");
        // A new controller on s1 now points into s2's quarantined Windows session.
        f.B.Live["s1"]=f.B.Live["s2"] with { Identity="different-controller-same-session" };
        await f.P.RefreshAsync();
        var retry=f.Acquire("requires a verified independent desktop");
        Check(f.Startup(retry).ValueKind==JsonValueKind.Null && f.P.BeginProvisionWork()==null,
            "Another endpoint adopted the hidden workstation through the saved Windows session.");
        await f.P.SettingsAsync(2,null,null);
        var restored=f.P.Snapshot("owner").GetProperty("seats")[1];
        Check(Str(restored,"id")=="s2" && Str(restored,"taskWakePhase")=="quarantined" && !restored.GetProperty("online").GetBoolean() &&
            !restored.GetProperty("wakeCancellationPending").GetBoolean() && !restored.GetProperty("eligibleForAssignment").GetBoolean(),
            "Expansion discarded quarantine evidence or trusted a stale frame.");
        var context=f.P.GetProvisionContext("s2");
        Check(context.WakeIdentity==null && !context.VerifyOnly && context.WakeAttemptId==null,
            "Quarantine history appeared as a new helper instruction.");
        f.Online("s1");await f.P.RefreshAsync();var fresh=f.Begin();
        Check(fresh.Id=="s1" && fresh.Context.WakeTaskId==Str(retry,"taskId"),"A genuinely independent seat did not resume queue service.");
        await f.Finish(fresh);
    }
    static async Task RetireIdleQuarantine()
    {
        using var f=new WFixture(3);
        await f.P.SettingsAsync(3,null,null);
        var first=f.Acquire("keep s1 occupied");var w=f.Begin();f.Online(w.Id);await f.Finish(w);
        var abandoned=f.Acquire("s2 blocked");await f.Finish(f.Begin(),"fixture startup failed");
        await f.P.DisconnectAsync(Str(abandoned,"taskId"),Str(abandoned,"leaseToken"),Gen(f.Status(abandoned)));
        var future=f.Acquire("s3 reserved but not started");
        Check(Str(f.Startup(future),"seatId")=="s3","fixture reused a quarantined workstation");
        await f.P.SettingsAsync(1,null,null);
        Check(VisibleIds(f.P).SequenceEqual(["s1"]) && f.P.BeginProvisionWork()==null && Str(f.Status(first),"status")=="running",
            "Inactive quarantine or an undispatched reservation still counted toward retired seats.");
        await f.P.SettingsAsync(3,null,null);
        var restored=f.P.Snapshot("owner").GetProperty("seats")[1];
        Check(Str(restored,"taskWakePhase")=="quarantined" && !restored.GetProperty("eligibleForAssignment").GetBoolean() &&
            Str(f.Startup(future),"seatId")=="s3","Expansion erased quarantine or stranded an unstarted seat.");
        await f.Finish(f.Begin(),"fixture recovery required");
        f.Retry(future);
        await f.P.SettingsAsync(1,null,null);
        await f.P.SettingsAsync(3,null,null);
        var retrySeat=f.P.Snapshot("owner").GetProperty("seats")[2];
        Check(Str(retrySeat,"taskWakePhase")=="quarantined" && f.Startup(future).ValueKind==JsonValueKind.Null,
            "Withdrawing a not-yet-dispatched retry erased the earlier startup exposure.");
    }
    static async Task RetirePendingInput()
    {
        using var f=new Fixture(2);await f.Ready();
        var first=f.Get("keep s1 occupied");var held=f.Get("input held on s2");
        await f.Act(held,"keyboard_type",new{text="fixture"});
        f.Backend.FailRelease=true;
        await Rejected(()=>f.UI(held,"end"),503);
        await f.P.SettingsAsync(1,null,null);
        var seat=f.P.Snapshot("owner").GetProperty("seats")[1];
        Check(Str(seat,"id")=="s2" && Str(seat,"status")=="needs_attention" && seat.GetProperty("retiring").GetBoolean() &&
            seat.GetProperty("inputReleasePending").GetBoolean() && !f.Backend.Calls.Any(c=>c.StartsWith("cleanup/")),
            "Shrink concealed unconfirmed input or started cleanup.");
        f.Backend.FailRelease=false;await f.UI(held,"end");
        Check(VisibleIds(f.P).SequenceEqual(["s1"]) && f.StatusName(held)=="ended" && f.StatusName(first)=="running",
            "Confirmed input release and cleanup did not finish retirement.");
    }
    static async Task RetireOperatorStartup()
    {
        using var f=new Fixture(2);
        f.Backend.Offline.Add("s2");await f.Ready();
        await f.P.RequestStartLoginAsync("s2",null,Gen(StartupSeat(f,"s2")),"owner");
        Check(f.P.BeginProvision()=="s2","Operator helper did not start.");
        await f.P.SettingsAsync(1,null,null);
        var starting=StartupSeat(f,"s2","owner");
        Check(starting.GetProperty("retiring").GetBoolean() && Str(starting,"setupStatus")=="starting",
            "Active operator startup disappeared during shrink.");
        f.Backend.Offline.Remove("s2");
        await f.P.VerifyProvisionedSeatAsync("s2");await f.P.FinishProvisionAsync("s2",null);
        var login=StartupSeat(f,"s2","owner");
        Check(Str(login,"nativeLogin")=="active" && login.GetProperty("retiring").GetBoolean(),
            "Retiring seat lost its handoff to the operator login window.");
        await f.P.NativeLoginAsync("s2",null,Gen(login),"owner",false);
        Check(VisibleIds(f.P).SequenceEqual(["s1"]) && f.Backend.LoginIdentities.Count==1,
            "Returning the verified login failed to finish retirement.");
    }
    static async Task DynamicCapacity()
    {
        using var f=new Fixture();
        f.P.Dispose();
        var existing=Path.Combine(f.Dir,"persisted-capacity");
        using(var fresh=new Pool(existing,[],f.Backend,managedCapacity:true))
        {
            Check(VisibleIds(fresh).SequenceEqual(["seat-01","seat-02"]),"Fresh managed pool did not default to two seats.");
            await fresh.SettingsAsync(4,null,null);
        }
        using(var reopened=new Pool(existing,[],f.Backend,managedCapacity:true))
            Check(VisibleIds(reopened).Length==4 && reopened.Snapshot("owner").GetProperty("settings").GetProperty("maxSeats").GetInt32()==4,
                "Loading an existing four-seat configuration replaced its chosen capacity with the new default.");
        var path=Path.Combine(f.Dir,"managed");
        using(var empty=new Pool(path,[],f.Backend))
            Check(empty.Snapshot("owner").GetProperty("settings").GetProperty("capacityLimit").GetInt32()==0,"empty allowlist did not disable enrollment");
        var claims=new List<string[]>();
        bool deny=false;
        Pool Open()=>new(path,[],f.Backend,managedCapacity:true,claimControllers:added=>
        {
            if(deny) throw new DeskException(409,"controller_in_use","conflicting controller");
            claims.Add(added.Select(c=>c.Id).ToArray());
        },supportsInitialSize:_=>true);
        f.P=Open();
        var all=Enumerable.Range(1,SeatAddress.MaxSeats).ToArray();
        Check(all.Select(SeatAddress.Port).Distinct().Count()==16 && !all.Select(SeatAddress.Port).Contains(17900) &&
            SeatAddress.Port(1)==17890 && SeatAddress.Port(4)==17893 && SeatAddress.Port(5)==18005 && SeatAddress.Port(16)==18016,"managed addresses collide");
        foreach(var n in all)
        {
            var seatId=SeatAddress.Id(n);
            f.Backend.Offline.Add(seatId);
            f.Backend.Reports[seatId]=new BackendInfo("verified-"+seatId,n+10,1280,800,["screenshot","native_login","mouse_move","window_list"]);
        }
        Check(VisibleIds(f.P).SequenceEqual(all.Take(2).Select(SeatAddress.Id)) && claims.Single().Length==2,"default pool should contain two slots");
        deny=true;
        await Rejected(()=>f.P.SettingsAsync(6,null,null),409);
        Check(VisibleIds(f.P).Length==2 && f.P.Snapshot("o").GetProperty("settings").GetProperty("maxSeats").GetInt32()==2,"failed claim partially enlarged pool");
        deny=false;
        await f.P.SettingsAsync(6,null,null);
        Check(VisibleIds(f.P).Length==6 && claims.Last().SequenceEqual(all.Skip(2).Take(4).Select(SeatAddress.Id)),"did not enroll requested new slots");
        Check(!Card(f.P,6).GetProperty("online").GetBoolean() && Card(f.P,6).GetProperty("sessionId").ValueKind==JsonValueKind.Null,"fabricated live desktop");
        await f.P.SettingsAsync(2,null,null);
        Check(VisibleIds(f.P).SequenceEqual(new[]{"seat-01","seat-02"}),"retired idle seats stayed on wall");
        await f.P.SettingsAsync(6,null,null);
        Check(VisibleIds(f.P).Length==6 && claims.Count==2,"re-expansion recreated existing claims");

        var four=Card(f.P,4);
        f.P.SeatSettings("seat-04",null,Gen(four),null,null,"owner",800,600,false);
        var profile=f.P.GetProvisionContext("seat-04");
        Check(profile.InitialWidth==800 && profile.InitialHeight==600 && !profile.EnableFrameBufferRedirection,"incorrect first trial profile");
        await Rejected(()=>Task.Run(()=>f.P.SeatSettings("seat-04",null,Gen(four),null,null,"owner",1024,768)),409);
        f.P.SeatSettings("seat-04",null,Gen(Card(f.P,4)),null,null,"owner",enableFrameBufferRedirection:true);
        Check(f.P.GetProvisionContext("seat-04").EnableFrameBufferRedirection && f.P.GetProvisionContext("seat-04").InitialWidth==800,"second trial changed first variable");
        foreach(int n in new[]{1,2,3,5,6})
            Check(f.P.GetProvisionContext(SeatAddress.Id(n)).InitialWidth==1280 && !f.P.GetProvisionContext(SeatAddress.Id(n)).EnableFrameBufferRedirection,"profile leaked across seats");
        f.P.Dispose();f.P=Open();
        Check(VisibleIds(f.P).Length==6 && claims.Last().Length==6 && f.P.GetProvisionContext("seat-04").EnableFrameBufferRedirection,"enrollment/profile not recovered");
        await f.P.RequestStartLoginAsync("seat-04",null,Gen(Card(f.P,4)),"first-operator");
        Check(f.P.BeginProvision()=="seat-04","missing offline workstation setup");
        await f.P.FinishProvisionAsync("seat-04","test fixture: controller unavailable");
        await Rejected(()=>Task.Run(()=>f.P.SeatSettings("seat-04",null,Gen(Card(f.P,4)),null,null,"other-operator",800,600,false)),409);
        f.P.Dispose();f.P=Open();
        f.P.SeatSettings("seat-04",null,Gen(Card(f.P,4)),null,null,"owner",800,600,false);
        Check(!f.P.GetProvisionContext("seat-04").EnableFrameBufferRedirection && f.P.GetProvisionContext("seat-04").InitialWidth==800,
            "recovered waiting_setup did not accept the isolated low-resolution profile");

        f.Backend.Offline.ExceptWith(["seat-05","seat-06"]);await f.Ready();
        var task=f.Get("retain occupied seat");var id=Str(task,"taskId");
        Check(Str(task,"seatId")=="seat-05","wrong occupied fixture seat");
        await f.P.TakeoverAsync("seat-05",id,Gen(task),"owner",true);
        await f.P.NativeLoginAsync("seat-06",null,Gen(Card(f.P,6)),"owner",true);
        await f.P.SettingsAsync(2,null,null);
        Check(VisibleIds(f.P).SequenceEqual(new[]{"seat-01","seat-02","seat-04","seat-05","seat-06"}) && f.StatusName(task)=="manual","retirement dropped active human work");
        await f.P.NativeLoginAsync("seat-06",null,Gen(Card(f.P,6)),"owner",false);
        await f.UI(task,"end");
        Check(VisibleIds(f.P).SequenceEqual(new[]{"seat-01","seat-02","seat-04"}) && !Card(f.P,4).GetProperty("canStartLogin").GetBoolean(),
            "retired offline evidence was discarded, or new recovery was allowed above the limit");
        await f.P.SettingsAsync(6,null,null);
        Check(!Card(f.P,5).GetProperty("online").GetBoolean() && !Card(f.P,6).GetProperty("online").GetBoolean(),"re-expansion trusted stale readiness");

        f.Backend.Offline.Add("seat-05");
        var delayed=new TaskCompletionSource<BackendInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Backend.ProbeInstead=c=>c.Id=="seat-06"?delayed.Task:null;
        var oldProbe=f.P.RefreshAsync();
        await f.P.SettingsAsync(2,null,null);
        var queued=f.Get("fresh probe required");
        f.Backend.Offline.Add("seat-06");
        await f.P.SettingsAsync(6,null,null);
        delayed.SetResult(f.Backend.Reports["seat-06"]);await oldProbe;
        Check(f.StatusName(queued)=="queued" && !Card(f.P,6).GetProperty("online").GetBoolean(),"pre-retirement probe dispatched on a reactivated seat");
        f.Backend.ProbeInstead=null;
        f.Backend.Offline.Remove("seat-06");await f.Ready();
        Check(Str(f.Status(queued),"seatId")=="seat-06","fresh healthy seat did not dispatch FIFO");
        await f.P.SettingsAsync(16,null,null);
        Check(VisibleIds(f.P).Length==16 && f.P.PeerNumbers().SequenceEqual(all),"capacity 16 / peer list mismatch");
        await Rejected(()=>f.P.SettingsAsync(17,null,null),400);
    }
}
