namespace AgentDesk.Core;

public record ProvisionContext(bool OperatorRequested,int? PreviousSession,string? PreviousIdentity,int InitialWidth,int InitialHeight,bool EnableFrameBufferRedirection,
    string? WakeAttemptId=null,string? WakeTaskId=null,bool UnlockOnly=false,string? WakeIdentity=null,bool VerifyOnly=false,
    string? OperatorOwner=null,long? OperatorGeneration=null);

public sealed partial class Pool
{
    private readonly Dictionary<string,DateTimeOffset> setupOwnerSeen=[];
    private bool SetupReclaimable(SeatRecord s)=>s.OperatorSetup && s.SetupStatus=="waiting_setup" &&
        (s.SetupOwner==null || !setupOwnerSeen.TryGetValue(s.Id,out var last) ||
            clock.GetUtcNow()-last>=TimeSpan.FromMinutes(2));
    private bool CanContinueSetup(SeatRecord s,string ownerHash) =>
        s.OperatorSetup && s.SetupStatus=="waiting_setup" && s.InterruptedSetupIdentity!=null &&
        s.TaskId==null && s.ReservedTaskId==null && s.NativeLogin==null &&
        (SetupReclaimable(s) || DeskJson.Equal(s.SetupOwner,ownerHash)) &&
        live.TryGetValue(s.Id,out var current) && current.Identity==s.InterruptedSetupIdentity &&
        current.SessionId==s.InterruptedSetupSession && CanLoginOwner(s,ownerHash,true);
    private bool ConflictingInterruptedPeer(SeatRecord s)=>s.OperatorSetup && s.InterruptedSetupIdentity!=null &&
        live.TryGetValue(s.Id,out var current) &&
        (current.Identity!=s.InterruptedSetupIdentity || current.SessionId!=s.InterruptedSetupSession);
    private string? StartupReason(SeatRecord s,string ownerHash)
    {
        if(ConflictingInterruptedPeer(s)) return "当前在线的控制器与中断前登记的独立桌面不符，请先核对原工位。";
        return CanContinueSetup(s,ownerHash)?null:configs.TryGetValue(s.Id,out var cfg)?provisionUnavailable(cfg):"工位已从配置中移除。";
    }
    private bool CanStartLogin(SeatRecord s,string owner)
    {
        if(s.TaskWakePhase!=null && (s.TaskWakePhase!="quarantined" || wakeWorkers.Count!=0)) return false;
        if (storageFault || s.ShutdownStatus!=null || backend is not INativeLoginBackend || !configs.TryGetValue(s.Id,out var cfg) ||
            (Retiring(s) && !s.OperatorSetup) || s.TaskId!=null || s.ReservedTaskId!=null ||
            s.NativeLogin!=null || transitions.ContainsKey(s.Id) || s.SetupStatus is "starting" or "requested") return false;
        if(CanContinueSetup(s,DeskJson.Hash(owner))) return true;
        if(Retiring(s)) return false;
        if(ConflictingInterruptedPeer(s)) return false;
        if(provisionUnavailable(cfg)!=null) return false;
        if (s.OperatorSetup) return s.SetupStatus=="waiting_setup" &&
            (SetupReclaimable(s) || DeskJson.Equal(s.SetupOwner,DeskJson.Hash(owner)));
        return !live.ContainsKey(s.Id);
    }
    public Task RequestStartLoginAsync(string id,string? expected,long gen,string owner)
    {
        lock(sync)
        {
            var s=Seat(id); Guard(s,expected,gen); Writable();
            bool continuation=CanContinueSetup(s,DeskJson.Hash(owner));
            if(ConflictingInterruptedPeer(s)) throw new DeskException(409,"seat_identity_mismatch",StartupReason(s,DeskJson.Hash(owner))!);
            if(!continuation && configs.TryGetValue(id,out var cfg) && provisionUnavailable(cfg) is string reason)
                throw new DeskException(422,"startup_unavailable",reason);
            if(!CanStartLogin(s,owner)) throw Conflict("工位已在线、正在使用或已有其他页面持有启动请求。");
            if(!s.OperatorSetup)
            {
                s.SetupAttempted=false;
                s.PreviousSetupIdentity=s.LastIdentity;
                s.PreviousSetupSession=s.LastSessionId>0?s.LastSessionId:null;
            }
            else if(!continuation && s.InterruptedSetupIdentity!=null && s.InterruptedSetupSession.HasValue)
            {
                s.PreviousSetupIdentity=s.InterruptedSetupIdentity;
                s.PreviousSetupSession=s.InterruptedSetupSession;
            }
            s.OperatorSetup=true;
            s.SetupOwner=DeskJson.Hash(owner);
            setupOwnerSeen[id]=clock.GetUtcNow();
            s.SetupStatus=continuation?"starting":"requested";
            s.SetupMessage=continuation?"已找到原生工位，正在打开已有的登录窗口。":"已保留此工位，等待启动 Windows 登录窗口。";
            if(!continuation) { s.InterruptedSetupIdentity=null; s.InterruptedSetupSession=null; }
            s.LeaseGeneration++;
            Event($"{id} · {s.SetupMessage}");
            Save();
            return continuation?FinishProvisionAsync(id,null):Task.CompletedTask;
        }
    }
    public string? BeginProvision()
    {
        lock(sync)
        {
            Writable();
            if(wakeWorkers.Count!=0 || state.Seats.Values.Any(s=>s.SetupStatus=="starting")) return null;
            var s=configs.Keys.Select(Seat).FirstOrDefault(s=>s.OperatorSetup && s.SetupStatus=="requested" &&
                s.SetupOwner!=null && !Retiring(s));
            if(s==null)
            {
                if(WakeEnabled) return DispatchWake();
                if (state.Settings.Panic || state.Settings.AllocationPaused || AllocationGateReason()!=null ||
                    state.Queue.All(q=>Expired(TaskById(q)) || state.Seats.Values.Any(s=>s.ReservedTaskId==q))) return null;
                s=configs.Keys.Select(Seat).FirstOrDefault(s=>!Retiring(s) && s.ShutdownStatus==null && !live.ContainsKey(s.Id) && !s.OperatorSetup &&
                    s.TaskId==null && s.NativeLogin==null && s.SetupStatus!="waiting_setup");
            }
            if (s==null) return null;
            if(s.OperatorSetup) s.SetupAttempted=true;
            s.SetupStatus="starting"; s.SetupMessage="正在连接桌面控制器。"; Save(); return s.Id;
        }
    }
    public ProvisionContext GetProvisionContext(string id)
    {
        lock(sync)
        {
            var s=Seat(id);
            bool preparingTask=s.TaskWakeTaskId!=null;
            return new(s.OperatorSetup,s.PreviousSetupSession,s.PreviousSetupIdentity,s.InitialWidth,s.InitialHeight,s.EnableFrameBufferRedirection,
                s.TaskWakeAttemptId,s.TaskWakeTaskId,s.TaskWakeUnlockRequested,preparingTask?s.TaskWakeIdentity:null,
                preparingTask && (s.TaskWakeIdentity!=null || s.TaskWakeReceipt!=null) && !s.TaskWakeUnlockRequested,
                s.OperatorSetup?s.SetupOwner:null,s.OperatorSetup?s.LeaseGeneration:null);
        }
    }
    public (string Id,ProvisionContext Context)? BeginProvisionWork()
    {
        lock(sync) { var id=BeginProvision(); return id==null?null:(id,GetProvisionContext(id)); }
    }
    public async Task FinishProvisionAsync(string id,string? error)
    {
        string owner; long generation;
        lock(sync)
        {
            var s=Seat(id);
            if(s.SetupStatus!="starting") return;
            if(error!=null || !live.ContainsKey(id))
            {
                s.SetupStatus="waiting_setup"; s.SetupMessage=error ?? "控制器尚未报告独立桌面就绪。";
                Event($"{id} · {s.SetupMessage}"); Save(); return;
            }
            if(!s.OperatorSetup)
            {
                s.SetupStatus=null; s.SetupMessage=null; Pump(); Save(); return;
            }
            if(s.SetupOwner==null) throw Conflict("启动请求没有有效的操作员。");
            owner=s.SetupOwner; generation=s.LeaseGeneration;
        }
        try { await NativeLoginOwnedAsync(id,null,generation,owner,true,true); }
        catch(Exception ex)
        {
            lock(sync)
            {
                var s=Seat(id);
                if(s.OperatorSetup && s.LeaseGeneration==generation && s.SetupOwner==owner)
                {
                    s.SetupStatus="waiting_setup"; s.SetupMessage=ex.Message;
                    Event($"{id} · 登录窗口尚未就绪。{ex.Message}"); Save();
                }
                // If native login already took ownership, its own recoverable error is visible on the card.
                if(storageFault) throw;
            }
        }
    }
}
