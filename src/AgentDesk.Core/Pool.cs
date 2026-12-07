using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentDesk.Core;

public sealed partial class Pool : IDisposable
{
    private readonly object sync = new();
    private readonly string statePath;
    private readonly FileStream instance;
    private readonly ISeatBackend backend;
    private readonly Dictionary<string, BackendInfo> live = [];
    private readonly Dictionary<string, string> errors = [];
    private readonly PoolState state;
    private readonly TimeSpan heartbeatTimeout;
    private readonly TimeProvider clock;
    private readonly Func<SeatConfig,string?> provisionUnavailable;
    private readonly Func<int,string?>? allocationGate;
    private readonly Func<int,object?>? hostCompatibility;
    private bool storageFault;

    public Pool(string directory, IEnumerable<SeatConfig> seats, ISeatBackend backend,
        TimeSpan? heartbeatTimeout=null,TimeProvider? clock=null,Func<SeatConfig,string?>? provisionUnavailable=null,
        bool managedCapacity=false,Action<IReadOnlyList<SeatConfig>>? claimControllers=null,Func<SeatConfig,bool>? supportsInitialSize=null,
        Func<SeatConfig,string?>? taskWakeUnavailable=null,TimeSpan? unlockTimeout=null,
        Func<string?>? allocationGate=null,Func<object?>? hostCompatibility=null,
        Func<int,string?>? capacityAllocationGate=null,Func<int,object?>? capacityHostCompatibility=null)
    {
        this.backend = backend;
        this.taskWakeUnavailable=taskWakeUnavailable ?? (_=>null);
        this.allocationGate=capacityAllocationGate ?? (_ => allocationGate?.Invoke());
        this.hostCompatibility=capacityHostCompatibility ?? (_ => hostCompatibility?.Invoke());
        this.unlockTimeout=unlockTimeout ?? TimeSpan.FromMinutes(3);
        if(this.unlockTimeout<=TimeSpan.Zero || this.unlockTimeout>TimeSpan.FromMinutes(3)) throw new ArgumentOutOfRangeException(nameof(unlockTimeout));
        this.clock=clock ?? TimeProvider.System;
        this.provisionUnavailable=provisionUnavailable ?? (_=>null);
        this.heartbeatTimeout=heartbeatTimeout ?? TimeSpan.FromSeconds(45);
        this.managedCapacity=managedCapacity;
        this.claimControllers=claimControllers;
        this.supportsInitialSize=supportsInitialSize ?? (_=>false);
        var initial=seats.ToDictionary(s=>s.Id);
        if(managedCapacity && initial.Count!=0) throw new ArgumentException("Managed pools derive endpoint addresses from the workstation number.");
        catalog=new Catalog(initial,initial.Keys.ToDictionary(k=>k,_=>new SemaphoreSlim(1,1)));
        Directory.CreateDirectory(directory);
        statePath = Path.Combine(directory, "pool.json");
        instance = new FileStream(Path.Combine(directory, "broker.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            state = File.Exists(statePath) ? ReadState(statePath) : new PoolState();
            if (state.Version != 1) throw new InvalidDataException("Unsupported state version.");
            if(managedCapacity)
            {
                if(state.Settings.MaxSeats==0) state.Settings.MaxSeats=PoolSettings.DefaultMaxSeats; // An explicit empty allowlist previously disabled this pool.
                int highWater=state.Seats.Keys.Select(id=>SeatAddress.TryNumber(id,out var n)?n:0).DefaultIfEmpty(0).Max();
                Materialize(Math.Max(highWater,state.Settings.MaxSeats));
            }
            else state.Settings.MaxSeats=CapacityLimit==0?0:Math.Clamp(state.Settings.MaxSeats,1,CapacityLimit);
            foreach (var id in configs.Keys) state.Seats.TryAdd(id, new SeatRecord { Id = id });
            foreach (var s in state.Seats.Values)
            {
                if(s.ShutdownStatus=="closing")
                {
                    s.ShutdownStatus="needs_attention";
                    s.ShutdownMessage="服务重启，尚未核实上次注销的结果。";
                    s.LeaseGeneration++; s.DisplayGeneration++;
                }
                if(s.TaskWakePhase!=null) RecoverWake(s);
                if (s.NativeLogin!=null)
                {
                    // UI session tokens are not kept across broker restarts. Preserve the reservation
                    // until an authenticated operator adopts the existing login and verifies its return.
                    s.NativeLogin="needs_attention";
                    s.NativeLoginOwner=null;
                    s.NativeLoginMessage="服务已重启。请重新打开此工位的登录窗口，确认桌面已解锁。";
                    s.LeaseGeneration++;
                    s.DisplayGeneration++;
                }
                if (s.OperatorSetup || s.SetupStatus=="starting")
                {
                    bool interrupted=s.SetupStatus is "starting" or "requested";
                    if(s.OperatorSetup && s.SetupStatus=="starting" && s.SetupAttempted)
                    {
                        s.InterruptedSetupIdentity=s.LastIdentity;
                        s.InterruptedSetupSession=s.LastSessionId>0?s.LastSessionId:null;
                    }
                    s.SetupOwner=null;
                    s.SetupStatus="waiting_setup";
                    if(interrupted) s.SetupMessage="连接过程被中断，请检查 Windows 登录后重试。";
                    s.LeaseGeneration++;
                }
                if (s.TaskId == null) continue;
                var t = state.Tasks[s.TaskId];
                if (t.SeatId != s.Id) throw new InvalidDataException("Invalid workstation occupancy.");
                if (t.PendingAction == "app_launch") t.LaunchUnconfirmed = true;
                Attention(s, t, "服务已重启，需核实任务并清理后再分配。");
            }
            Save();
        }
        catch { instance.Dispose(); throw; }
    }

    private static PoolState ReadState(string path)
    {
        using var json=JsonDocument.Parse(File.ReadAllBytes(path));
        var root=json.RootElement;
        foreach (var key in new[]{"version","secret","settings","tasks","seats","queue","events"})
            if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty(key,out _))
                throw new InvalidDataException($"Incomplete broker state: {key}.");
        var saved=root.Deserialize<PoolState>(DeskJson.Options) ?? throw new InvalidDataException("Empty broker state.");
        if (saved.Version!=1 || saved.Secret.Length!=64 || !saved.Secret.All(Uri.IsHexDigit) ||
            saved.Settings.MaxSeats is <0 or >SeatAddress.MaxSeats || saved.Queue.Count!=saved.Queue.Distinct().Count())
            throw new InvalidDataException("Invalid broker state header or queue.");
        var queued=saved.Queue.ToHashSet();
        if (queued.Any(id=>!saved.Tasks.ContainsKey(id))) throw new InvalidDataException("Queue contains an unknown task.");
        foreach(var (id,t) in saved.Tasks)
        {
            if(id!=t.Id || t.TokenHash.Length!=64 || !t.TokenHash.All(Uri.IsHexDigit) || (t.Status=="queued")!=queued.Contains(id))
                throw new InvalidDataException("Invalid persisted task identity or queue entry.");
            if(t.Status is "queued" or "completed" or "ended")
            {
                if(t.SeatId!=null) throw new InvalidDataException("Released task still occupies a workstation.");
            }
            else if(t.Status is not ("running" or "paused" or "manual" or "waiting" or "cleaning" or "needs_attention") ||
                t.SeatId==null || !saved.Seats.TryGetValue(t.SeatId,out var s) || s.TaskId!=id || string.IsNullOrWhiteSpace(t.SeatIdentity))
                throw new InvalidDataException("Occupied workstation cannot be reconciled with its task.");
        }
        foreach(var (id,s) in saved.Seats)
        {
            if((s.ShutdownStatus==null)!=(s.PendingShutdownTarget==null) ||
                s.PendingShutdownTarget is {} shutdown && (s.ShutdownStatus is not ("closing" or "needs_attention") ||
                    !shutdown.Valid() || s.LastIdentity==null || DeskJson.Hash(s.LastIdentity)!=shutdown.IdentityTag ||
                    s.LastSessionId!=shutdown.SessionId || s.TaskId!=null || s.ReservedTaskId!=null || s.NativeLogin!=null || s.OperatorSetup))
                throw new InvalidDataException("Invalid persisted workstation shutdown.");
            if(s.TaskWakePhase!=null && !ValidWakeState(s,saved))
                throw new InvalidDataException("Invalid persisted task startup reservation.");
            if(s.InitialWidth is <800 or >3840 || s.InitialHeight is <600 or >2160)
                throw new InvalidDataException("Invalid persisted initial workstation dimensions.");
            if(id!=s.Id || (s.TaskId!=null && (!saved.Tasks.TryGetValue(s.TaskId,out var t) || t.SeatId!=id)) ||
                (s.ReservedTaskId!=null && !queued.Contains(s.ReservedTaskId)))
                throw new InvalidDataException("Invalid workstation occupancy or reservation.");
            if(s.NativeLogin!=null && (s.NativeLogin is not ("opening" or "active" or "checking" or "needs_attention") ||
                string.IsNullOrWhiteSpace(s.NativeLoginIdentity) || s.LastIdentity!=s.NativeLoginIdentity || s.LastSessionId<=0))
                throw new InvalidDataException("Cannot reconcile the persisted native login reservation.");
        }
        return saved;
    }

    private static DeskException Conflict(string message) => new(409, "conflict", message);
    private static DeskException Invalid(string message) => new(400, "invalid_request", message);
    private static DeskException Unauthorized() => new(401, "invalid_token", "无效的任务凭证。");
    private static DeskException Unavailable(string message) => new(503, "backend_unavailable", message);
    private SeatRecord Seat(string id) => state.Seats.TryGetValue(id, out var s) ? s :
        throw new DeskException(404, "not_found", "工位不存在。");
    private DeskTask TaskById(string id) => state.Tasks.TryGetValue(id, out var t) ? t :
        throw new DeskException(404, "not_found", "任务不存在。");
    private DeskTask Auth(string id, string token)
    {
        if (!state.Tasks.TryGetValue(id, out var t) || !DeskJson.Equal(t.TokenHash, DeskJson.Hash(token)))
            throw Unauthorized();
        return t;
    }
    private void Writable()
    {
        if (storageFault) throw Unavailable("工位状态写入失败，服务已停止分配与输入。");
    }
    private void Save()
    {
        Writable();
        string temp=statePath+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            using (var stream = PrivateFiles.CreateNew(temp))
            {
                JsonSerializer.Serialize(stream, state, DeskJson.Options);
                stream.Flush(true);
            }
            File.Move(temp, statePath, true);
            foreach(var worker in cancelledWakes) _=worker.CancelAsync();
            cancelledWakes.Clear();
        }
        catch { storageFault = true; throw; }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
    private void Event(string text)
    {
        state.Events.Insert(0, new DeskEvent(DateTimeOffset.UtcNow, text));
        if (state.Events.Count > 200) state.Events.RemoveAt(200);
    }
    private static void Bump(SeatRecord s, DeskTask t)
    {
        s.LeaseGeneration=checked(Math.Max(s.LeaseGeneration,t.LeaseGeneration)+1);
        t.LeaseGeneration = s.LeaseGeneration;
    }
    private void Attention(SeatRecord s, DeskTask t, string reason)
    {
        Bump(s,t);
        s.ManualOwner = null;
        t.Status = "needs_attention";
        t.Remediating=false;
        t.Error = reason;
        if (t.CheckpointRequestId!=null) s.ReservedTaskId=null;
        t.CheckpointRequestId = null;
        t.CheckpointDeadline = null;
        Event($"{s.Id} · {t.Title} · {reason}");
    }
    private bool Eligible(SeatRecord s)
    {
        if (Retiring(s) || s.NativeLogin!=null || s.OperatorSetup || s.SetupStatus=="starting" || !live.TryGetValue(s.Id, out var info)) return false;
        if (s.TaskWakePhase!=null || s.ShutdownStatus!=null) return false;
        return !HeldByOtherSeat(s,info);
    }
    private bool HeldByOtherSeat(SeatRecord s,BackendInfo info) => state.Seats.Values.Any(other =>
        other.Id!=s.Id && (
            (other.TaskId!=null || other.NativeLogin!=null || other.OperatorSetup || other.ShutdownStatus!=null || other.TaskWakePhase=="quarantined") &&
                (other.LastSessionId==info.SessionId || other.LastIdentity==info.Identity) ||
            other.TaskWakePhase=="quarantined" &&
                (other.TaskWakeReceipt?.SessionId==info.SessionId || other.TaskWakeIdentity==info.Identity)));
    private void Assign(SeatRecord s, DeskTask t)
    {
        state.Queue.Remove(t.Id);
        s.TaskId = t.Id;
        s.ReservedTaskId = null;
        s.ManualOwner = null;
        t.SeatId = t.LastSeatId = s.Id;
        t.SeatIdentity = live[s.Id].Identity;
        t.AssignedController=ControllerStamp.From(live[s.Id]);
        t.RunId=Guid.NewGuid().ToString("N");
        t.Disconnected=false;
        t.HasInput=false; t.InputReleaseConfirmed=true; t.BaselineWindows=null;
        t.CleanupRetainedSystemWindows=null;
        t.Status = "running";
        t.StartedAt ??= DateTimeOffset.UtcNow;
        t.Error = t.PendingOutcome = t.PriorStatus = null;
        Bump(s,t);
        Event($"{s.Id} · {t.AgentName} 开始任务「{t.Title}」。");
    }
    private string? AllocationGateReason() => allocationGate?.Invoke(state.Settings.MaxSeats);
    private void RequireAllocationPermission()
    {
        if (AllocationGateReason() is string reason) throw Conflict(reason);
    }
    public int CurrentMaxSeats() { lock (sync) return state.Settings.MaxSeats; }
    public async Task WithSelfTestSeatsAsync(int limit, Func<IReadOnlyList<(SeatConfig Config,BackendInfo Info)>,Task> probe, Action<int> commit)
    {
        (SeatConfig Config, BackendInfo Info)[] seats;
        int capacity;
        lock(sync)
        {
            Writable();
            if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
            if (state.Settings.Panic) throw Conflict("请先解除全局暂停，再运行本机自测。");
            capacity = state.Settings.MaxSeats;
            seats = configs.Values.Where(c => !Retiring(Seat(c.Id)) && live.ContainsKey(c.Id))
                .Take(limit).Select(c => (c, live[c.Id])).ToArray();
            if (seats.Length == 0)
                throw new DeskException(409,"no_online_seat","请先登录至少一个工位，并从原生窗口返回监控室。");
            foreach (var (config, _) in seats)
            {
                var s = Seat(config.Id);
                Stable(s);
                if (s.TaskId != null || s.ReservedTaskId != null || s.SetupStatus != null || s.ManualOwner != null)
                    throw Conflict("请先归还正在使用的工位，再运行本机自测。");
            }
            foreach (var (config, _) in seats) StartTransition(config.Id);
        }

        // Pin these idle workstations across asynchronous observation and receipt publication.
        // Existing input, native-login, refresh and shutdown operations use these same lanes.
        var held = new List<SemaphoreSlim>(seats.Length);
        static bool SamePeer(BackendInfo current, BackendInfo expected) =>
            current.Identity == expected.Identity && current.SessionId == expected.SessionId &&
            current.AgentPid == expected.AgentPid && current.AgentStartUtcTicks == expected.AgentStartUtcTicks &&
            current.ControllerPid == expected.ControllerPid && current.ControllerInstance == expected.ControllerInstance &&
            current.TaskWakeAttemptId == expected.TaskWakeAttemptId;
        void Validate()
        {
            Writable();
            if (state.Settings.MaxSeats != capacity || state.Settings.Panic ||
                seats.Any(s => !live.TryGetValue(s.Config.Id, out var current) || !SamePeer(current, s.Info)))
                throw Conflict("自测过程中工位容量、会话或控制器已变化，请重新验证。");
        }
        try
        {
            foreach (var (config, _) in seats)
            {
                var lane = lanes[config.Id];
                await lane.WaitAsync();
                held.Add(lane);
            }
            lock(sync) Validate();
            await probe(seats);
            // A session may disconnect or its controller may restart outside this broker.
            // Recheck every participant immediately before publishing the joint result.
            var finalPeers = await Task.WhenAll(seats.Select(s=>backend.ProbeAsync(s.Config)));
            if (seats.Where((s,index)=>!SamePeer(finalPeers[index],s.Info)).Any())
                throw Conflict("自测后工位会话或控制器已变化，请重新验证。");
            lock(sync)
            {
                Validate();
                commit(capacity);
            }
        }
        finally
        {
            foreach (var lane in held) lane.Release();
            lock(sync)
            {
                foreach (var (config, _) in seats) EndTransition(config.Id);
                if (!storageFault && Pump()) Save();
            }
        }
    }
    public void NotifyGateChanged()
    {
        lock (sync)
        {
            if (storageFault) return;
            if (Pump()) Save();
        }
    }
    private bool Pump()
    {
        Writable();
        bool changed=ParkExpiredQueue();
        if (WakeEnabled) return ReconcileWakeReservations() || changed;
        if (state.Settings.Panic || state.Settings.AllocationPaused || AllocationGateReason()!=null) return changed;
        foreach (var s in state.Seats.Values.Where(s => s.TaskId == null && !transitions.ContainsKey(s.Id) && Eligible(s)))
        {
            string? id = s.ReservedTaskId ?? state.Queue.FirstOrDefault(q => !Expired(state.Tasks[q]) &&
                state.Seats.Values.All(other => other.ReservedTaskId != q));
            if (id == null || !state.Queue.Contains(id) || Expired(state.Tasks[id])) continue;
            Assign(s, state.Tasks[id]);
            changed = true;
        }
        return changed;
    }
    public Task RefreshAsync()
    {
        SeatConfig[] active;
        lock(sync) active=configs.Values.Where(c=>VisibleSeat(Seat(c.Id))).ToArray();
        return Task.WhenAll(active.Select(RefreshWorkstationAsync));
    }
    public Task VerifyProvisionedSeatAsync(string id) => RefreshSeatAsync(configs[id],true);
    private async Task RefreshSeatAsync(SeatConfig config,bool waitForLane)
    {
        var lane = lanes[config.Id];
        if (waitForLane) await lane.WaitAsync();
        else if (!await lane.WaitAsync(0)) return;
        try
        {
            long probeGeneration;
            lock(sync)
            {
                var s=Seat(config.Id);
                if (s.NativeLogin!=null || s.TaskWakePhase=="unlocking" || s.ShutdownStatus=="closing" || !VisibleSeat(s)) return;
                probeGeneration=s.LeaseGeneration;
            }
            BackendInfo? info = null;
            string? error = null;
            try { info = await backend.ProbeAsync(config); }
            catch (Exception ex) { error = ex.Message; }
            lock (sync)
            {
                Writable();
                var s = Seat(config.Id);
                if (s.NativeLogin!=null || s.TaskWakePhase=="unlocking" || s.ShutdownStatus=="closing" || !VisibleSeat(s) || s.LeaseGeneration!=probeGeneration) return;
                if(info!=null && (s.LastClosedIdentityTag!=null && s.LastClosedIdentityTag==DeskJson.Hash(info.Identity) ||
                    s.PendingShutdownTarget!=null && s.PendingShutdownTarget!=ShutdownTarget.From(s,info)))
                {
                    info=null;
                    error="控制器报告的身份与当前工位记录不符。";
                }
                var t = s.TaskId == null ? null : TaskById(s.TaskId);
                bool changed = false;
                if (info == null)
                {
                    live.Remove(s.Id);
                    errors[s.Id] = error ?? "工位离线。";
                    if (t != null && t.Status != "needs_attention")
                    {
                        Attention(s, t, errors[s.Id]);
                        changed = true;
                    }
                }
                else
                {
                    live[s.Id] = info;
                    errors.Remove(s.Id);
                    if (s.TaskWakePhase==null && !s.OperatorSetup && s.SetupStatus!=null && s.SetupStatus!="starting") { s.SetupStatus=null; s.SetupMessage=null; changed=true; }
                    if (t != null && t.SeatIdentity != info.Identity)
                    {
                        if (t.Status != "needs_attention")
                        {
                            Attention(s, t, "桌面身份已变化，原租约已停用。");
                            changed = true;
                        }
                    }
                    else
                    {
                        if (s.Width != info.Width || s.Height != info.Height || s.LastIdentity != info.Identity || s.LastSessionId!=info.SessionId)
                        {
                            s.Width = info.Width;
                            s.Height = info.Height;
                            s.LastIdentity = info.Identity;
                            s.LastSessionId = info.SessionId;
                            s.DisplayGeneration++;
                            changed = true;
                        }
                    }
                }
                if (t?.CheckpointDeadline < DateTimeOffset.UtcNow)
                {
                    t.CheckpointRequestId = null;
                    t.CheckpointDeadline = null;
                    s.ReservedTaskId = null;
                    Event($"{s.Id} · 原任务未确认保存进度，已取消插队预留。");
                    changed = true;
                }
                if (Pump() || changed) Save();
            }
        }
        finally { lane.Release(); }
    }
    private string MakeToken(string id)
    {
        return Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(state.Secret), Encoding.UTF8.GetBytes(id)));
    }
    public JsonElement Acquire(AcquireRequest req)
    {
        lock (sync)
        {
            Writable();
            static bool Bad(string? value,int max) => string.IsNullOrWhiteSpace(value) || value.Length > max;
            if (Bad(req.ClientId,128) || Bad(req.Title,256) || Bad(req.AgentName,128)) throw Invalid("请提供 clientId、agentName 和 title。");
            if (req.Capabilities is { Length: >32 } || req.Capabilities?.Any(c => Bad(c,64)) == true)
                throw Invalid("任务能力列表无效。");
            string? rh = null;
            if (req.RequestId != null)
            {
                if (req.RequestId.Length is <32 or >256) throw Invalid("requestId must contain 32–256 characters.");
                rh = DeskJson.Hash(req.ClientId + "\n" + req.RequestId);
                var prior = state.Tasks.Values.FirstOrDefault(t => t.RequestHash == rh);
                if (prior != null)
                {
                    if (prior.Title != req.Title || prior.AgentName != req.AgentName ||
                        !prior.Capabilities.SequenceEqual(req.Capabilities ?? []))
                        throw Conflict("该申请编号已用于不同的任务。");
                    return Detail(prior, MakeToken(prior.Id));
                }
            }
            var task = new DeskTask { ClientId=req.ClientId, AgentName=req.AgentName, Title=req.Title,
                Capabilities=req.Capabilities ?? [], RequestHash=rh,LastSeenAt=clock.GetUtcNow() };
            var token = MakeToken(task.Id);
            task.TokenHash = DeskJson.Hash(token);
            state.Tasks.Add(task.Id, task);
            state.Queue.Add(task.Id);
            Event($"{task.AgentName} 申请工位 · {task.Title}");
            Pump();
            Save();
            return Detail(task, token);
        }
    }
    private static object TaskView(DeskTask t) => new { t.Id,t.ClientId,t.AgentName,t.Title,t.Status,t.SeatId,t.LastSeatId,
        t.LeaseGeneration,t.Capabilities,t.CreatedAt,t.StartedAt,t.FinishedAt,t.Error,t.PendingOutcome,t.LastSeenAt,t.Disconnected,t.Remediating,
        checkpointRequested=t.CheckpointRequestId != null, hasCheckpoint=t.CheckpointRef != null };
    private JsonElement Detail(DeskTask t,string? leaseToken = null)
    {
        var s = t.SeatId == null ? null : Seat(t.SeatId);
        int position=state.Queue.IndexOf(t.Id);
        return DeskJson.Element(new { taskId=t.Id,t.Status,t.SeatId,t.LeaseGeneration,
            queuePosition=position<0?(int?)null:position+1,queueReason=QueueReason(t),
            displayGeneration=s?.DisplayGeneration ?? 0, leaseToken, task=TaskView(t), heartbeatTimeoutSeconds=(int)heartbeatTimeout.TotalSeconds,
            t.CheckpointRequestId,t.CheckpointRef,nativeLogin=s?.NativeLogin,startup=WakeView(t),
            availableActions=s != null && s.NativeLogin==null && live.TryGetValue(s.Id, out var b) ? b.Capabilities : [] });
    }
    public JsonElement Status(string id,string token) { lock (sync) return Detail(Auth(id,token)); }
    public JsonElement Snapshot(string owner)
    {
        lock (sync)
        {
            var seats = state.Seats.Values.Where(VisibleSeat).Select(s => {
                live.TryGetValue(s.Id,out var b);
                var t = s.TaskId == null ? null : TaskById(s.TaskId);
                bool setupOwner=s.OperatorSetup && DeskJson.Equal(s.SetupOwner,DeskJson.Hash(owner));
                if(setupOwner) setupOwnerSeen[s.Id]=clock.GetUtcNow();
                bool nativeLoginOwner=DeskJson.Equal(s.NativeLoginOwner,DeskJson.Hash(owner));
                if(nativeLoginOwner) nativeOwnerSeen[s.Id]=clock.GetUtcNow();
                bool wakeCancellationPending=WakeCancellationPending(s);
                var shutdownTarget=ShutdownTarget.From(s,b);
                string? shutdownUnavailableReason=ShutdownUnavailable(s,b,shutdownTarget);
                return new { s.Id,name=s.Id,online=b!=null,retiring=Retiring(s),eligibleForAssignment=Eligible(s),status=t?.Status ?? (s.NativeLogin!=null?"login":b==null?"offline":"idle"),
                    s.TaskId,s.ReservedTaskId,s.TaskWakeTaskId,s.TaskWakePhase,s.TaskWakeMessage,s.Width,s.Height,sessionId=b?.SessionId,capabilities=b?.Capabilities ?? [],
                    s.DisplayGeneration,s.LeaseGeneration,s.ShowCursor,s.ProtectedPreview,
                    s.InitialWidth,s.InitialHeight,s.EnableFrameBufferRedirection,canConfigureInitialResolution=CanConfigureInitialResolution(s,owner),
                    manualOwner=s.ManualOwner!=null && DeskJson.Equal(s.ManualOwner,DeskJson.Hash(owner)),
                    s.NativeLogin,s.NativeLoginMessage,nativeLoginOwner,nativeLoginReclaimable=NativeLoginReclaimable(s),canLogin=CanLogin(s,owner),
                    remediating=t?.Remediating==true,wakeCancellationPending,
                    canShutdown=shutdownUnavailableReason==null,shutdownUnavailableReason,shutdownTarget=shutdownUnavailableReason==null?shutdownTarget:null,
                    s.ShutdownStatus,s.ShutdownMessage,
                    transitionPending=transitions.ContainsKey(s.Id) || wakeCancellationPending,
                    canCleanupReport=CanCleanupReport(s,t),
                    canRemediate=!storageFault && !state.Settings.Panic && s.NativeLogin==null && !transitions.ContainsKey(s.Id) &&
                        t?.Status=="needs_attention" && b!=null && t.SeatIdentity==b.Identity &&
                        b.Capabilities.Contains("screenshot") && b.Capabilities.Any(manualActions.Contains),
                    inputReleasePending=t!=null && t.HasInput!=false && !t.InputReleaseConfirmed,
                    setupStatus=s.SetupStatus ?? (b==null && s.NativeLogin==null ? (s.LastIdentity!=null?"offline":"unprovisioned") : null),s.SetupMessage,
                    previouslyEnrolled=s.LastIdentity!=null,lastSessionId=s.LastSessionId>0?(int?)s.LastSessionId:null,
                    s.OperatorSetup,setupOwner,setupReclaimable=SetupReclaimable(s),
                    canStartLogin=CanStartLogin(s,owner),canContinueSetup=CanContinueSetup(s,DeskJson.Hash(owner)),
                    startupUnavailableReason=StartupReason(s,DeskJson.Hash(owner)),
                    error=t?.Error ?? errors.GetValueOrDefault(s.Id) };
            });
            var compatibility = hostCompatibility?.Invoke(state.Settings.MaxSeats);
            return compatibility == null
                ? DeskJson.Element(new { settings=new{state.Settings.MaxSeats,state.Settings.AllocationPaused,state.Settings.Panic,capacityLimit=CapacityLimit},seats,tasks=state.Tasks.Values.Select(TaskView),
                    queue=state.Queue,events=state.Events })
                : DeskJson.Element(new { settings=new{state.Settings.MaxSeats,state.Settings.AllocationPaused,state.Settings.Panic,capacityLimit=CapacityLimit},compatibility,seats,tasks=state.Tasks.Values.Select(TaskView),
                    queue=state.Queue,events=state.Events });
        }
    }
    public void Dispose() => instance.Dispose();
}
