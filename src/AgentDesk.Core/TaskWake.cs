namespace AgentDesk.Core;

public sealed partial class Pool
{
    private readonly Func<SeatConfig,string?> taskWakeUnavailable;
    private readonly TimeSpan unlockTimeout;
    private sealed record WakeWorker(string SeatId,CancellationTokenSource Cancellation);
    private readonly Dictionary<string,WakeWorker> wakeWorkers=[];
    private readonly List<CancellationTokenSource> cancelledWakes=[];
    private bool WakeEnabled=>backend is IAgentWakeBackend;
    // Revocation detaches the task before its helper has finished. Keep its seat visible while it drains.
    private bool WakeCancellationPending(SeatRecord s)=>s.TaskWakePhase=="quarantined" &&
        wakeWorkers.Values.Any(worker=>worker.SeatId==s.Id);
    private static bool ValidWakeState(SeatRecord s,PoolState data)
    {
        if(s.TaskWakeReceipt!=null && !s.TaskWakeReceipt.Valid(s.Id)) return false;
        if(s.TaskWakePhase=="quarantined") return s.TaskWakeTaskId==null && s.TaskWakeAttemptId==null;
        if(s.TaskWakeTaskId==null || !data.Tasks.TryGetValue(s.TaskWakeTaskId,out var t) ||
            !(s.ReservedTaskId==t.Id && t.Status=="queued" && s.TaskId==null || s.TaskId==t.Id && t.Status=="paused")) return false;
        return s.TaskWakePhase switch {
            "reserved" or "blocked"=>s.TaskWakeAttemptId==null,
            "starting" or "verifying" or "unlocking"=>Guid.TryParseExact(s.TaskWakeAttemptId,"N",out _),
            _=>false
        };
    }
    private string? QueueReason(DeskTask task)
    {
        if(task.Status!="queued" || !WakeEnabled || state.Seats.Values.Any(s=>s.TaskWakeTaskId==task.Id)) return null;
        if(Expired(task)) return "Waiting for the requesting agent heartbeat.";
        if(state.Settings.Panic || state.Settings.AllocationPaused) return "Workstation allocation is paused.";
        if(AllocationGateReason() is string gateReason) return gateReason;
        var candidate=state.Seats.Values.FirstOrDefault(s=>WakeCandidate(s) && !live.ContainsKey(s.Id));
        return candidate==null?"Waiting for an available workstation within the configured capacity.":
            taskWakeUnavailable(configs[candidate.Id]) ?? "Waiting for workstation preparation.";
    }

    private void SetWakePhase(SeatRecord s,string phase,string message)
    {
        s.TaskWakePhase=phase; s.TaskWakeMessage=message; s.SetupMessage=message;
        s.SetupStatus=phase switch { "reserved"=>"requested","blocked" or "quarantined"=>"waiting_setup",_=>"starting" };
    }
    private void ClearWake(SeatRecord s,bool keepEvidence=false)
    {
        s.TaskWakeTaskId=null; s.TaskWakeAttemptId=null; s.TaskWakeAttempted=false; s.TaskWakeCanUnlock=false;
        if(!keepEvidence) { s.TaskWakeIdentity=null; s.TaskWakeReceipt=null; }
        s.TaskWakeUnlockRequested=false; s.TaskWakeColdOnly=false; s.TaskWakePhase=null; s.TaskWakeMessage=null;
        s.SetupStatus=null; s.SetupMessage=null;
    }
    private void RevokeWake(SeatRecord s,string reason)
    {
        var taskId=s.TaskWakeTaskId;
        bool exposed=s.TaskWakeAttempted || s.TaskWakeAttemptId!=null || s.TaskWakePhase=="blocked";
        if(s.TaskWakeAttemptId is string attempt && wakeWorkers.TryGetValue(attempt,out var worker))
            cancelledWakes.Add(worker.Cancellation);
        ClearWake(s,keepEvidence:exposed);
        if(s.ReservedTaskId==taskId) s.ReservedTaskId=null;
        if(s.TaskId!=null && s.TaskId==taskId) Attention(s,TaskById(taskId!),reason);
        else s.LeaseGeneration++;
        if(exposed) SetWakePhase(s,"quarantined",reason);
    }
    private bool CancelOccupiedWake(DeskTask t)
    {
        if(t.SeatId==null || Seat(t.SeatId) is not {TaskWakeTaskId:not null} s || s.TaskWakeTaskId!=t.Id) return false;
        RevokeWake(s,"The task ended during desktop preparation. Verify the workstation before completing cleanup.");
        t.PendingOutcome="ended";
        Save();
        return true;
    }
    private void RecoverWake(SeatRecord s)
    {
        if(s.TaskWakePhase=="quarantined") return;
        if(s.TaskWakeTaskId==null || !state.Tasks.TryGetValue(s.TaskWakeTaskId,out var t) ||
            t.Status!="queued" || s.ReservedTaskId!=t.Id || s.TaskId!=null)
        { RevokeWake(s,"AgentDesk restarted during preparation. The workstation needs operator verification."); return; }
        s.TaskWakeAttemptId=null; s.TaskWakeUnlockRequested=false; s.TaskWakeCanUnlock=false;
        s.LeaseGeneration++; t.LeaseGeneration++;
        SetWakePhase(s,"blocked","AgentDesk restarted. The original task must reconnect and explicitly retry this reservation.");
    }
    private object? WakeView(DeskTask t)
    {
        var s=state.Seats.Values.FirstOrDefault(s=>s.TaskWakeTaskId==t.Id);
        if (s==null) return null;
        bool canRetry=s.TaskWakePhase=="blocked" && !Expired(t) && !Retiring(s) && !state.Settings.Panic &&
            !state.Settings.AllocationPaused && AllocationGateReason()==null;
        return new { seatId=s.Id,phase=s.TaskWakePhase,message=s.TaskWakeMessage,canRetry,
            canRequestUnlock=canRetry && s.TaskWakeCanUnlock && s.TaskWakeIdentity!=null && taskWakeUnavailable(configs[s.Id])==null };
    }
    private bool OrphanedEmptySetup(SeatRecord s) => s.OperatorSetup && s.SetupOwner==null && s.SetupStatus=="waiting_setup" &&
        s.NativeLogin==null && s.LastSessionId==0 && s.LastIdentity==null && s.PreviousSetupIdentity==null &&
        s.PreviousSetupSession==null && s.InterruptedSetupIdentity==null && s.InterruptedSetupSession==null &&
        s.NativeLoginIdentity==null && s.NativeLoginOwner==null && s.ManualOwner==null && !live.ContainsKey(s.Id);
    private bool WakeCandidate(SeatRecord s)
    {
        if(Retiring(s) || s.ShutdownStatus!=null || s.NativeLogin!=null || s.TaskId!=null || s.ReservedTaskId!=null || s.TaskWakePhase!=null ||
            transitions.ContainsKey(s.Id)) return false;
        if(s.OperatorSetup) return OrphanedEmptySetup(s);
        return s.SetupStatus==null || s.SetupStatus=="waiting_setup" && !s.SetupAttempted;
    }
    private bool UniquePeer(SeatRecord s,BackendInfo b) =>
        (s.LastClosedIdentityTag==null || s.LastClosedIdentityTag!=DeskJson.Hash(b.Identity)) &&
        !live.Any(kv=>kv.Key!=s.Id && (kv.Value.SessionId==b.SessionId || kv.Value.Identity==b.Identity)) &&
        !HeldByOtherSeat(s,b);

    private bool ReconcileWakeReservations()
    {
        bool changed=false;
        string? gateReason=AllocationGateReason();
        foreach(var s in state.Seats.Values.Where(s=>s.TaskWakeTaskId!=null))
        {
            var t=TaskById(s.TaskWakeTaskId!);
            bool queued=t.Status=="queued" && s.ReservedTaskId==t.Id;
            bool occupied=s.TaskId==t.Id && t.Status=="paused";
            if (gateReason!=null && s.TaskWakePhase is ("reserved" or "blocked"))
            {
                RevokeWake(s,gateReason);
                changed=true;
                continue;
            }
            if((queued || occupied) && !Expired(t) && !Retiring(s) && !state.Settings.Panic && !state.Settings.AllocationPaused) continue;
            RevokeWake(s,"Preparation was withdrawn. Any late desktop must be verified before reuse.");
            changed=true;
        }
        if(state.Settings.Panic || state.Settings.AllocationPaused || gateReason!=null) return changed;
        foreach(var id in state.Queue)
        {
            var task=TaskById(id);
            if(Expired(task) || state.Seats.Values.Any(s=>s.TaskWakeTaskId==id)) continue;
            var preempted=state.Seats.Values.FirstOrDefault(s=>s.ReservedTaskId==id);
            if(preempted!=null && (preempted.TaskId!=null || preempted.ShutdownStatus!=null || preempted.NativeLogin!=null || preempted.OperatorSetup ||
                preempted.TaskWakePhase!=null || transitions.ContainsKey(preempted.Id) || Retiring(preempted))) continue;
            var s=preempted ?? state.Seats.Values.Where(WakeCandidate)
                .OrderByDescending(x=>live.ContainsKey(x.Id))
                .FirstOrDefault(x=>live.TryGetValue(x.Id,out var b)?UniquePeer(x,b):taskWakeUnavailable(configs[x.Id])==null);
            if(s==null) continue;
            s.TaskWakeColdOnly=OrphanedEmptySetup(s);
            if(s.TaskWakeColdOnly) { s.OperatorSetup=false; s.SetupAttempted=false; s.SetupOwner=null; }
            s.TaskWakeIdentity=live.GetValueOrDefault(s.Id)?.Identity;
            s.ReservedTaskId=task.Id; s.TaskWakeTaskId=task.Id; s.LeaseGeneration++;
            SetWakePhase(s,"reserved","Task reserved this workstation. Waiting for the serial startup worker.");
            changed=true;
        }
        return changed;
    }

    private string? DispatchWake()
    {
        if(state.Settings.Panic || state.Settings.AllocationPaused || AllocationGateReason()!=null || wakeWorkers.Count!=0) return null;
        var candidates=state.Seats.Values.Where(s=>s.TaskWakePhase=="reserved" && s.TaskWakeTaskId!=null && !Retiring(s));
        var s=candidates.OrderBy(s=>s.TaskId!=null?-1:state.Queue.IndexOf(s.TaskWakeTaskId!)).FirstOrDefault();
        if(s==null || Expired(TaskById(s.TaskWakeTaskId!))) return null;
        var attempt=Guid.NewGuid().ToString("N");
        s.TaskWakeAttemptId=attempt; s.TaskWakeAttempted=true;
        if(s.TaskWakeUnlockRequested) SetWakePhase(s,"unlocking","Checking the same desktop. If Windows requests credentials, enter them in its local window.");
        else if(s.TaskWakeIdentity!=null || s.TaskWakeReceipt!=null) SetWakePhase(s,"verifying","Verifying the reserved desktop, input gate, and fresh frame.");
        else SetWakePhase(s,"starting","Starting the reserved workstation. Windows may request credentials in its local window.");
        wakeWorkers.Add(attempt,new(s.Id,new()));
        Save(); return s.Id;
    }
    public CancellationToken GetWakeCancellation(string id,string attempt)
    {
        lock(sync) return Seat(id).TaskWakeAttemptId==attempt && wakeWorkers.TryGetValue(attempt,out var worker)
            ?worker.Cancellation.Token:new CancellationToken(true);
    }
    public void ReleaseWakeWorker(string attempt)
    {
        lock(sync)
        {
            if(!wakeWorkers.Remove(attempt,out var worker)) return;
            worker.Cancellation.Dispose();
            if(!storageFault && Pump()) Save();
        }
    }
    private bool CurrentWake(SeatRecord s,ProvisionContext c) =>
        c.WakeAttemptId!=null && s.TaskWakeAttemptId==c.WakeAttemptId && s.TaskWakeTaskId==c.WakeTaskId &&
        c.WakeTaskId!=null && !Expired(TaskById(c.WakeTaskId)) && !Retiring(s) && !state.Settings.Panic && !state.Settings.AllocationPaused &&
        (s.ReservedTaskId==c.WakeTaskId && TaskById(c.WakeTaskId).Status=="queued" ||
         s.TaskId==c.WakeTaskId && TaskById(c.WakeTaskId).Status=="paused");

    public async Task FinishWakeAsync(string id,ProvisionContext context,string? error,CancellationToken stop,WakeReceipt? receipt=null)
    {
        if(context.WakeAttemptId==null) throw new ArgumentException("A wake attempt is required.");
        var lane=lanes[id]; bool entered=false;
        try
        {
            await lane.WaitAsync(stop); entered=true;
            SeatRecord s; string? identity; WakeReceipt? expectedReceipt;
            lock(sync)
            {
                s=Seat(id);
                if(!CurrentWake(s,context)) return;
                if(error!=null) throw Unavailable(error);
                if(context.WakeIdentity!=s.TaskWakeIdentity || context.UnlockOnly!=s.TaskWakeUnlockRequested)
                    throw Conflict("Task preparation intent changed.");
                expectedReceipt=s.TaskWakeReceipt;
                if(s.TaskWakeIdentity==null && expectedReceipt==null)
                {
                    if(receipt==null || !receipt.Valid(id) || receipt.AttemptId!=context.WakeAttemptId)
                        throw Conflict("The native helper did not confirm this task's workstation and controller incarnation.");
                    s.TaskWakeReceipt=expectedReceipt=receipt;
                    Save();
                }
                identity=s.TaskWakeIdentity;
            }
            var cfg=configs[id];
            var wake=(IAgentWakeBackend)backend;
            var peer=await backend.ProbeAsync(cfg);
            lock(sync)
            {
                if(!CurrentWake(s,context)) return;
                if(peer.SessionId<=0 || !UniquePeer(s,peer) || identity!=null && peer.Identity!=identity ||
                    expectedReceipt!=null && !expectedReceipt.Matches(peer))
                    throw Conflict("The child identity or independent Windows session could not be verified.");
                identity=peer.Identity;
                s.TaskWakeIdentity=identity;
                if(!context.UnlockOnly) SetWakePhase(s,"verifying","Verifying a fresh frame, the child input desktop and the controller input gate.");
                Save();
            }
            BackendInfo ready;
            if(context.UnlockOnly)
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(unlockTimeout);
                try { ready=await wake.AwaitUnlockAsync(cfg,identity,deadline.Token); }
                catch(OperationCanceledException) when(!stop.IsCancellationRequested && deadline.IsCancellationRequested)
                { throw Conflict("Windows sign-in timed out. The task retains its reservation and other workstations can start."); }
            }
            else ready=await wake.VerifyReadyAsync(cfg,identity);
            lock(sync)
            {
                Writable();
                if(!CurrentWake(s,context) || stop.IsCancellationRequested) return;
                if(ready.Identity!=identity || ready.SessionId!=peer.SessionId || ready.Width<=0 || ready.Height<=0 || !UniquePeer(s,ready) ||
                    expectedReceipt!=null && !expectedReceipt.Matches(ready))
                    throw Conflict("Desktop identity changed during readiness verification.");
                live[id]=ready; errors.Remove(id);
                if(s.LastIdentity!=identity || s.Width!=ready.Width || s.Height!=ready.Height) s.DisplayGeneration++;
                s.LastIdentity=identity; s.LastSessionId=ready.SessionId; s.Width=ready.Width; s.Height=ready.Height;
                var task=TaskById(context.WakeTaskId!);
                ClearWake(s);
                if (AllocationGateReason() is string reason)
                {
                    // Readiness completed, but the host can no longer accept this lease.
                    // Keep a queued ticket queued and an occupied lease paused.
                    s.ReservedTaskId=null;
                    if (s.TaskId==null) s.LeaseGeneration++;
                    else { task.Error=reason; Bump(s,task); }
                }
                else if(s.TaskId==null) Assign(s,task);
                else { task.Status=task.PriorStatus=="waiting"?"waiting":"running"; task.Error=null; task.PriorStatus=null; Bump(s,task); }
                Save();
            }
        }
        catch(Exception ex)
        {
            lock(sync)
            {
                if(storageFault) throw;
                var s=Seat(id);
                if(!CurrentWake(s,context)) return;
                s.TaskWakeCanUnlock=ex is DeskException {Code:"desktop_locked"} && s.TaskWakeIdentity!=null;
                s.TaskWakeAttemptId=null; s.TaskWakeUnlockRequested=false;
                SetWakePhase(s,"blocked",ex.Message);
                Event($"{id} · task startup blocked: {ex.Message}"); Save();
            }
        }
        finally
        {
            if(entered) lane.Release();
            ReleaseWakeWorker(context.WakeAttemptId);
        }
    }

    public System.Text.Json.JsonElement RetryStartup(string id,string token,long generation,bool requestUnlock)
    {
        lock(sync)
        {
            Writable();
            var task=Auth(id,token); Generation(task,generation);
            RequireAllocationPermission();
            if(Expired(task) || state.Settings.Panic || state.Settings.AllocationPaused || !WakeEnabled) throw Conflict("Startup is currently unavailable.");
            var s=state.Seats.Values.FirstOrDefault(s=>s.TaskWakeTaskId==id);
            if(s==null && requestUnlock && task.SeatId!=null && task.Status is ("running" or "waiting"))
            {
                s=Seat(task.SeatId); Stable(s);
                if(Retiring(s) || s.ReservedTaskId!=null || task.PendingAction!=null || task.CheckpointRequestId!=null ||
                    task.HasInput!=false && !task.InputReleaseConfirmed || taskWakeUnavailable(configs[s.Id])!=null ||
                    !live.TryGetValue(s.Id,out var b) || b.Identity!=task.SeatIdentity)
                    throw Conflict("Cannot establish an exclusive input-safe login for this task.");
                s.TaskWakeTaskId=id; s.TaskWakeIdentity=task.SeatIdentity;
                task.PriorStatus=task.Status; task.Status="paused"; Bump(s,task);
                // First prove whether this exact desktop is locked. A ready desktop returns automatically.
                s.TaskWakeUnlockRequested=false;
            }
            else
            {
                if(s==null || Retiring(s) || s.TaskWakePhase!="blocked") throw Conflict("This task has no blocked reservation to retry.");
                if(requestUnlock && (!s.TaskWakeCanUnlock || s.TaskWakeIdentity==null || taskWakeUnavailable(configs[s.Id])!=null))
                    throw Conflict("A locked desktop and a safe native login have not been verified.");
                // Older state files did not record dispatch separately. A blocked retry may already have exposed a desktop.
                s.TaskWakeAttempted=true; s.TaskWakeUnlockRequested=requestUnlock; s.TaskWakeCanUnlock=false;
                s.LeaseGeneration++; task.LeaseGeneration++;
            }
            SetWakePhase(s,"reserved","The owning task requested preparation again.");
            Save();
            return Detail(task);
        }
    }
}
