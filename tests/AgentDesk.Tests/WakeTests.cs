using System.Text.Json;
using AgentDesk.Core;

static partial class Tests
{
    sealed class WBackend : ISeatBackend,IAgentWakeBackend,ICleanupReportBackend,ISystemWindowClassifier
    {
        internal Dictionary<string,BackendInfo> Live=[];
        internal bool Locked,Unverified;
        internal bool WaitForUnlock;
        internal int UnlockFences;
        internal Func<BackendInfo,BackendInfo>? FinalStatus;
        internal JsonElement Windows=DeskJson.Element(Array.Empty<object>());
        internal int ReportReads;
        internal TaskCompletionSource? ReportEntered,ReportContinue;
        internal Func<BackendInfo,BackendInfo>? ReportResult;
        internal Func<BackendInfo,IReadOnlyList<SystemWindowCandidate>,SystemWindowCheck>? Classification;
        internal int Classifications;
        public Task<SystemWindowCheck> CheckSystemWindowsAsync(SeatConfig config,string identity,BackendInfo expected,IReadOnlyList<SystemWindowCandidate> candidates)
        {
            Classifications++;
            return Task.FromResult(Classification?.Invoke(expected,candidates) ?? new(expected,Windows,[]));
        }
        internal int UnlockCalls,Verifications,Inputs;
        internal TaskCompletionSource? Entered,Proceed;
        public Task<BackendInfo> ProbeAsync(SeatConfig s)=>Live.TryGetValue(s.Id,out var b)?Task.FromResult(b):
            throw new IOException("Offline test peer");
        public async Task<BackendInfo> VerifyReadyAsync(SeatConfig s,string identity)
        {
            Verifications++;
            Entered?.TrySetResult();
            if(Proceed!=null) await Proceed.Task;
            var b=await ProbeAsync(s);
            if(b.Identity!=identity || Unverified) throw new IOException("Cannot attest identity or input desktop.");
            if(Locked) throw new DeskException(409,"desktop_locked","WTS confirms locked.");
            return FinalStatus?.Invoke(b) ?? b;
        }
        public async Task<BackendInfo> AwaitUnlockAsync(SeatConfig s,string identity,CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); UnlockCalls++;
            if(!Locked) throw new IOException("An unlock request must require a positively locked desktop.");
            if(WaitForUnlock)
            {
                try { await Task.Delay(Timeout.Infinite,token); }
                finally { UnlockFences++; }
            }
            Locked=false; return await VerifyReadyAsync(s,identity);
        }
        public Task<JsonElement> CallAsync(SeatConfig s,string identity,string action,JsonElement args)
        {
            if(action=="window_list") return Task.FromResult(Windows);
            Inputs++; return Task.FromResult(Empty);
        }
        public Task ReleaseAsync(SeatConfig s,string identity)=>Task.CompletedTask;
        public Task CleanupAsync(SeatConfig s,string identity,string task,IReadOnlyList<OwnedApp> apps)=>Task.CompletedTask;
        public async Task<CleanupWindowRead> ReadCleanupWindowsAsync(SeatConfig config,string identity,BackendInfo expected)
        {
            ReportReads++;ReportEntered?.TrySetResult();
            if(ReportContinue!=null) await ReportContinue.Task;
            return new(ReportResult?.Invoke(expected) ?? expected,Windows);
        }
    }
    sealed class WFixture:IDisposable
    {
        internal string Dir=Directory.CreateTempSubdirectory("agentdesk-waketest-").FullName;
        internal readonly WBackend B=new();
        internal readonly TestClock Clock=new();
        internal SeatConfig[] Configs;
        internal Pool P;
        internal string? GateReason;
        private readonly TimeSpan? timeout;
        internal WFixture(int n=1,TimeSpan? timeout=null)
        {
            this.timeout=timeout;
            Configs=Enumerable.Range(1,n).Select(i=>new SeatConfig($"s{i}","fixture")).ToArray();
            P=Load();
        }
        internal Pool Load()=>new(Dir,Configs,B,TimeSpan.FromSeconds(45),Clock,unlockTimeout:timeout,allocationGate:()=>GateReason);
        internal void Restart(){P.Dispose();P=Load();}
        internal JsonElement Acquire(string name)=>P.Acquire(new("client",name,name));
        internal JsonElement Status(JsonElement t)=>P.Status(Str(t,"taskId"),Str(t,"leaseToken"));
        internal JsonElement Startup(JsonElement t)=>Status(t).GetProperty("startup");
        internal string Phase(JsonElement t)=>Str(Startup(t),"phase");
        internal JsonElement Retry(JsonElement t,bool unlock=false)=>P.RetryStartup(Str(t,"taskId"),Str(t,"leaseToken"),Gen(Status(t)),unlock);
        internal (string Id,ProvisionContext Context) Begin()=>P.BeginProvisionWork() ?? throw new Exception("Missing wake worker");
        internal void Online(string id,int? session=null)=>B.Live[id]=new($"incarnation-{id}",session??int.Parse(id[1..])+1,1024,768,["agent_wake","screenshot","keyboard_type","window_list"]);
        internal WakeReceipt Receipt((string Id,ProvisionContext Context) w)
        {
            var b=B.Live[w.Id]; var n=int.Parse(w.Id[1..]);
            var r=new WakeReceipt(w.Id,w.Context.WakeAttemptId!,b.SessionId,400+n,500+n,DateTimeOffset.UnixEpoch.Ticks+n);
            B.Live[w.Id]=b with {TaskWakeAttemptId=r.AttemptId,ControllerPid=r.ControllerPid,AgentPid=r.AgentPid,AgentStartUtcTicks=r.AgentStartUtcTicks};
            return r;
        }
        internal Task Finish((string Id,ProvisionContext Context) w,string? error=null)
        {
            var receipt=!w.Context.VerifyOnly && !w.Context.UnlockOnly && error==null && B.Live.ContainsKey(w.Id)?Receipt(w):null;
            return P.FinishWakeAsync(w.Id,w.Context,error,P.GetWakeCancellation(w.Id,w.Context.WakeAttemptId!),receipt);
        }
        public void Dispose(){P.Dispose();Directory.Delete(Dir,true);}
    }
    static async Task ColdWakeFifo()
    {
        using var f=new WFixture(6);
        await f.P.SettingsAsync(6,null,null);
        var requests=Enumerable.Range(1,8).Select(i=>f.Acquire($"agent-{i}")).ToArray();
        Check(requests.All(t=>Str(t,"status")=="queued" && t.GetProperty("seatId").ValueKind==JsonValueKind.Null),"Unverified cold seat was leased");
        Check(requests.Take(6).Select(t=>Str(f.Startup(t),"seatId")).Distinct().Count()==6 &&
            requests.Skip(6).All(t=>f.Startup(t).ValueKind==JsonValueKind.Null),"Cold reservation exceeded capacity or shared a seat");
        for(int i=0;i<6;i++)
        {
            var w=f.Begin();
            Check(w.Context.WakeTaskId==Str(requests[i],"taskId") && w.Id==$"s{i+1}" && !w.Context.OperatorRequested && !w.Context.VerifyOnly,"FIFO/owner pairing lost");
            Check(f.P.BeginProvisionWork()==null,"Two native startup windows could open at once");
            f.Online(w.Id); await f.P.RefreshAsync();
            Check(Str(f.Status(requests[i]),"status")=="queued","Controller presence bypassed readiness proof");
            await f.Finish(w);
            Check(Str(f.Status(requests[i]),"status")=="running","Verified seat not assigned to requester");
        }
        Check(requests.Skip(6).All(t=>Str(f.Status(t),"status")=="queued") && f.B.Verifications==6 && f.B.Inputs==0,"Six running plus two queued failed");
        await f.P.AgentFinishAsync(Str(requests[0],"taskId"),Str(requests[0],"leaseToken"),Gen(f.Status(requests[0])),true);
        var reuse=f.Begin(); Check(reuse.Context.VerifyOnly && reuse.Context.WakeTaskId==Str(requests[6],"taskId"),"Released workstation ignored queue");
        await f.Finish(reuse); Check(Str(f.Status(requests[6]),"status")=="running","Fresh reuse verification failed");
    }
    static async Task WakeOwnership()
    {
        using var f=new WFixture(2);
        var a=f.Acquire("A"); var b=f.Acquire("B"); var w=f.Begin();
        var token=f.P.GetWakeCancellation(w.Id,w.Context.WakeAttemptId!);
        await f.P.DisconnectAsync(Str(a,"taskId"),Str(a,"leaseToken"),Gen(f.Status(a)));
        Check(token.IsCancellationRequested && Str(f.Status(a),"status")=="ended","Disconnected reservation not revoked");
        f.P.ReleaseWakeWorker(w.Context.WakeAttemptId!);
        f.Online(w.Id); await f.Finish(w); await f.P.RefreshAsync();
        var snapshot=f.P.Snapshot("owner").GetProperty("seats").EnumerateArray().Single(s=>Str(s,"id")==w.Id);
        Check(Str(snapshot,"taskWakePhase")=="quarantined" && snapshot.GetProperty("taskId").ValueKind==JsonValueKind.Null,"Cancelled helper's late workstation was reused");
        var next=f.Begin(); Check(next.Context.WakeTaskId==Str(b,"taskId") && next.Id!=w.Id,"Cancellation stalled other pending tasks");
        await f.Finish(next,"authentication unavailable");
        Check(f.Phase(b)=="blocked" && f.P.BeginProvisionWork()==null,"Failure caused an automatic credential retry");
        await Rejected(()=>Task.FromResult(f.P.RetryStartup(Str(b,"taskId"),Str(a,"leaseToken"),Gen(f.Status(b)),false)),401);
        await Rejected(()=>Task.FromResult(f.P.RetryStartup(Str(b,"taskId"),Str(b,"leaseToken"),Gen(f.Status(b))+1,false)),409);
        var before=Gen(f.Status(b)); f.Retry(b);
        Check(Gen(f.Status(b))!=before && f.Phase(b)=="reserved","Authenticated retry did not fence old generation");
    }
    static async Task WakeRecovery()
    {
        using var f=new WFixture();
        var task=f.Acquire("A"); var w=f.Begin(); f.Restart();
        Check(f.Phase(task)=="blocked" && f.P.BeginProvisionWork()==null,"Restart blindly retried a prior desktop startup");
        f.Online(w.Id); await f.P.RefreshAsync();
        Check(Str(f.Status(task),"status")=="queued","Fresh observation reassigned a recovered reservation");
        f.Retry(task); var retry=f.Begin();
        Check(retry.Context.WakeAttemptId!=w.Context.WakeAttemptId && !retry.Context.VerifyOnly,"Restart adopted unknown cold peer");
        await f.Finish(w); Check(f.Phase(task)=="starting","Stale callback changed retry state");
        f.Clock.Now+=TimeSpan.FromSeconds(46); await f.P.ExpireHeartbeatsAsync();
        Check(f.Status(task).GetProperty("task").GetProperty("disconnected").GetBoolean(),"Abandoned ticket remained live");
        await f.Finish(retry);
        Check(f.Startup(task).ValueKind==JsonValueKind.Null,"Expired lease kept its reservation");
    }
    static async Task WakeIdentity()
    {
        using var f=new WFixture(2);
        f.Online("s1"); await f.P.RefreshAsync(); var a=f.Acquire("A"); var w=f.Begin();
        f.B.Locked=true; await f.Finish(w);
        Check(f.Phase(a)=="blocked" && f.Startup(a).GetProperty("canRequestUnlock").GetBoolean() && f.B.UnlockCalls==0,"Unverified active seat or implicit unlock");
        f.Retry(a,true); var unlock=f.Begin(); Check(unlock.Context.UnlockOnly,"Missing task unlock intent");
        await f.Finish(unlock); Check(f.B.UnlockCalls==1 && Str(f.Status(a),"status")=="running","Human unlock failed automatic verified handoff");
        var b=f.Acquire("B"); var cold=f.Begin();f.Online(cold.Id,2);await f.Finish(cold);
        Check(f.Phase(b)=="blocked" && !f.Startup(b).GetProperty("canRequestUnlock").GetBoolean(),"Duplicate Windows session was leased");
        await Rejected(()=>Task.FromResult(f.Retry(b,true)),409);
        f.Retry(b); var pending=f.Begin();await f.P.SettingsAsync(1,null,null);await f.Finish(pending);
        Check(Str(f.Status(a),"status")=="running" && Str(f.Status(b),"status")=="queued" && f.Startup(b).ValueKind==JsonValueKind.Null,"Retired startup was assigned");
    }
    static async Task WakeLateFrame()
    {
        using var f=new WFixture();
        var a=f.Acquire("verify");
        var b=f.Acquire("waiting");
        var w=f.Begin();f.Online(w.Id);
        f.B.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.B.Proceed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifying=f.Finish(w);
        await f.B.Entered.Task;
        await f.P.AgentFinishAsync(Str(a,"taskId"),Str(a,"leaseToken"),Gen(f.Status(a)),false);
        f.B.Proceed.SetResult();await verifying;
        Check(Str(f.Status(a),"status")=="ended" && Str(f.Status(b),"status")=="queued" &&
            f.P.BeginProvisionWork()==null,"Late successful frame transferred a revoked reservation");
    }
    static async Task GateClosesDuringWake()
    {
        using var f=new WFixture();
        var task=f.Acquire("cold");
        var work=f.Begin();
        f.Online(work.Id);
        f.B.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.B.Proceed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending=f.Finish(work);
        await f.B.Entered.Task;
        f.GateReason="Compatibility changed during verification.";
        f.B.Proceed.SetResult();
        await pending;
        Check(Str(f.Status(task),"status")=="queued" && f.Startup(task).ValueKind==JsonValueKind.Null &&
            f.P.BeginProvisionWork()==null,"A cold worker leased a seat after the host gate closed.");
        f.GateReason=null;
        f.P.NotifyGateChanged();
        await f.Finish(f.Begin());
        Check(Str(f.Status(task),"status")=="running","The retained queue ticket could not reclaim a verified seat.");
        f.Retry(task,true);
        work=f.Begin();
        f.B.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.B.Proceed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending=f.Finish(work);
        await f.B.Entered.Task;
        f.GateReason="Changed during occupied verification.";
        f.B.Proceed.SetResult();
        await pending;
        Check(Str(f.Status(task),"status")=="paused" && f.Startup(task).ValueKind==JsonValueKind.Null,
            "A worker resumed an occupied desktop after the host gate closed.");
        await Rejected(()=>f.P.ControlTaskAsync(Str(task,"taskId"),Gen(f.Status(task)),"resume"),409);
        await Rejected(()=>Task.FromResult(f.Retry(task,true)),409);
    }
    static async Task AssignedUnlock()
    {
        using var f=new WFixture();
        f.Online("s1");await f.P.RefreshAsync();var a=f.Acquire("A");await f.Finish(f.Begin());
        long gen=Gen(f.Status(a));f.B.Locked=true; f.Retry(a,true);
        Check(Str(f.Status(a),"status")=="paused" && Gen(f.Status(a))!=gen,"Occupied startup did not fence prior generation");
        await Rejected(()=>f.P.AgentActionAsync(Str(a,"taskId"),Str(a,"leaseToken"),gen,"keyboard_type",DeskJson.Element(new{text="late"}),null),409);
        await f.Finish(f.Begin());Check(f.Phase(a)=="blocked" && f.B.UnlockCalls==0,"Running agent's first request opened an unverified native window");
        f.Retry(a,true);await f.Finish(f.Begin());Check(Str(f.Status(a),"status")=="running" && f.B.UnlockCalls==1 && f.B.Inputs==0,"Occupied unlock failed");
        f.B.Unverified=true;f.Retry(a,true);await f.Finish(f.Begin());
        Check(!f.Startup(a).GetProperty("canRequestUnlock").GetBoolean(),"Unknown desktop accepted credential input");
        await f.P.AgentFinishAsync(Str(a,"taskId"),Str(a,"leaseToken"),Gen(f.Status(a)),false);
        Check(Str(f.Status(a),"status")=="needs_attention","Cancelled occupied workspace lost cleanup evidence");
    }
    static async Task ColdMigration()
    {
        using var f=new WFixture(2);
        f.P.Dispose(); string path=Path.Combine(f.Dir,"pool.json");
        var json=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        foreach(var id in new[]{"s1","s2"})
        {
            var s=json["seats"]![id]!;
            s["operatorSetup"]=true; s["setupAttempted"]=true; s["setupStatus"]="waiting_setup";
        }
        json["seats"]!["s1"]!["lastSessionId"]=9;
        json["seats"]!["s1"]!["lastIdentity"]="previous-operator-desktop";
        File.WriteAllText(path,json.ToJsonString());
        f.P=f.Load(); await f.P.RefreshAsync();
        var job=f.Acquire("agent"); var work=f.Begin();
        Check(work.Id=="s2" && work.Context.WakeTaskId==Str(job,"taskId") && !work.Context.OperatorRequested &&
            !work.Context.VerifyOnly,"Migration took an old operator desktop or needed manual setup");
        var seats=f.P.Snapshot("new-tab").GetProperty("seats").EnumerateArray().ToArray();
        Check(seats.Single(s=>Str(s,"id")=="s1").GetProperty("operatorSetup").GetBoolean(),"Old operator session evidence was discarded");
        await f.Finish(work,"native rejected unknown orphan");
        Check(f.Phase(job)=="blocked" && f.P.BeginProvisionWork()==null,"Orphan triggered automatic retry");
    }
    static async Task ColdReceiptFences()
    {
        using var f=new WFixture(2);
        var a=f.Acquire("A");var b=f.Acquire("B");
        var first=f.Begin(); f.Online(first.Id); var proof=f.Receipt(first);
        var original=f.B.Live[first.Id];
        f.B.Live[first.Id]=original with {TaskWakeAttemptId=Guid.NewGuid().ToString("N"),ControllerPid=991};
        await f.P.FinishWakeAsync(first.Id,first.Context,null,CancellationToken.None,proof);
        Check(f.Phase(a)=="blocked" && f.B.Verifications==0,"A new peer was adopted between native helper success and first probe");
        f.Restart(); await f.P.RefreshAsync(); f.Retry(a);
        var restored=f.Begin();
        Check(restored.Context.VerifyOnly && restored.Id==first.Id,"Restart forgot the durable receipt and reran native startup");
        await f.Finish(restored);
        Check(f.Phase(a)=="blocked" && f.B.Verifications==0,"Retry forgot original receipt after restart");
        f.B.Live[first.Id]=original; f.Retry(a); await f.Finish(f.Begin());
        Check(Str(f.Status(a),"status")=="running","Matching original peer could not complete the reservation");
        f.Retry(b);
        var second=f.Begin();f.Online(second.Id);
        f.B.FinalStatus=info=>info with {AgentStartUtcTicks=info.AgentStartUtcTicks+1};
        await f.Finish(second);
        Check(f.Phase(b)=="blocked" && Str(f.Status(b),"status")=="queued","Fresh frame from a changed child incarnation was assigned");
        using var missing=new WFixture();var c=missing.Acquire("C");var noReceipt=missing.Begin();
        missing.Online(noReceipt.Id);
        await missing.P.FinishWakeAsync(noReceipt.Id,noReceipt.Context,null,CancellationToken.None);
        Check(missing.Phase(c)=="blocked" && missing.B.Verifications==0,"Cold helper success without proof was accepted");
    }
    static async Task WakeUnlockDeadline()
    {
        using var f=new WFixture(2,TimeSpan.FromMilliseconds(55));
        f.Online("s1"); await f.P.RefreshAsync();
        var first=f.Acquire("needs credential"); f.B.Locked=true;await f.Finish(f.Begin());
        f.Retry(first,true); var other=f.Acquire("second workstation");
        f.B.WaitForUnlock=true;await f.Finish(f.Begin());
        Check(f.Phase(first)=="blocked" && f.B.UnlockFences==1 && f.B.UnlockCalls==1,"Deadline failed to fence local native login");
        var second=f.Begin(); Check(second.Context.WakeTaskId==Str(other,"taskId"),"Held sign-in window indefinitely occupied the worker");
        f.B.Locked=false;f.Online(second.Id);await f.Finish(second);
        Check(Str(f.Status(other),"status")=="running" && f.P.BeginProvisionWork()==null,"Timeout caused a credential retry storm");
    }
}
