namespace AgentDesk.Core;

public sealed partial class Pool
{
    private readonly Dictionary<string,DateTimeOffset> nativeOwnerSeen=[];
    private bool NativeLoginReclaimable(SeatRecord s)=>s.NativeLogin is ("active" or "needs_attention") &&
        (s.NativeLoginOwner==null || !nativeOwnerSeen.TryGetValue(s.Id,out var last) || clock.GetUtcNow()-last>=TimeSpan.FromMinutes(2));
    private bool CanLogin(SeatRecord s,string owner)=>CanLoginOwner(s,DeskJson.Hash(owner),false);
    private bool CanLoginOwner(SeatRecord s,string ownerHash,bool fromSetup)
    {
        if(s.TaskWakePhase!=null && (s.TaskWakePhase!="quarantined" || wakeWorkers.Count!=0)) return false;
        if (storageFault || s.ShutdownStatus!=null || backend is not INativeLoginBackend || !configs.ContainsKey(s.Id) || !VisibleSeat(s) ||
            transitions.ContainsKey(s.Id) || (s.OperatorSetup && !fromSetup)) return false;
        if (s.NativeLogin!=null)
            return s.NativeLogin is "active" or "needs_attention" &&
                (NativeLoginReclaimable(s) || DeskJson.Equal(s.NativeLoginOwner,ownerHash));
        if (!live.TryGetValue(s.Id,out var info) || !info.Capabilities.Contains("native_login")) return false;
        if (backend is INativeOperatorBackend && !info.Capabilities.Contains("native_operator")) return false;
        if (HeldByOtherSeat(s,info)) return false;
        if (s.TaskId==null) return true;
        var t=TaskById(s.TaskId);
        return t.SeatIdentity==info.Identity && t.Status is ("running" or "paused" or "waiting" or "manual" or "needs_attention") &&
            (s.ManualOwner==null || DeskJson.Equal(s.ManualOwner,ownerHash));
    }

    public Task NativeLoginAsync(string id,string? expected,long generation,string owner,bool open) =>
        NativeLoginOwnedAsync(id,expected,generation,DeskJson.Hash(owner),open,false);

    private async Task RefreshWorkstationAsync(SeatConfig config)
    {
        string? identity,owner,task;
        ControllerStamp? controller;
        long generation;
        bool reserved;
        lock(sync)
        {
            var s=Seat(config.Id);
            reserved=s.NativeLogin!=null;
            if(reserved && (s.NativeLogin!="active" || transitions.ContainsKey(s.Id))) return;
            identity=s.NativeLoginIdentity; owner=s.NativeLoginOwner; controller=s.NativeOperatorController;
            task=s.TaskId; generation=s.LeaseGeneration;
        }
        if(!reserved) { await RefreshSeatAsync(config,false); return; }
        if(backend is not INativeOperatorBackend native || controller==null || owner==null || identity==null) return;
        var lane=lanes[config.Id];
        if(!await lane.WaitAsync(0)) return;
        bool closed;
        try { closed=await native.OperatorClosedAsync(config,identity,controller); }
        catch(Exception ex)
        {
            lock(sync)
            {
                var s=Seat(config.Id);
                if(s.LeaseGeneration==generation && s.NativeLogin=="active")
                {
                    s.NativeLogin="needs_attention";
                    s.NativeLoginMessage=$"无法核对原生窗口，工位仍由操作员保留。{ex.Message}";
                    Save();
                }
            }
            return;
        }
        finally { lane.Release(); }
        if(!closed) return;
        // The guarded return rechecks this generation and the controller's closed state.
        // Closing or losing the browser alone cannot trigger a return.
        try { await NativeLoginOwnedAsync(config.Id,task,generation,owner,false,false,true); }
        catch(DeskException) { /* A concurrent UI operation won, or the reservation now carries its error. */ }
    }

    private async Task NativeLoginOwnedAsync(string id,string? expected,long generation,string ownerHash,bool open,bool fromSetup,bool onlyIfClosed=false)
    {
        SeatRecord s;
        DeskTask? t;
        string identity;
        INativeLoginBackend native;
        bool firstOpen;
        ControllerStamp? controller;
        lock(sync)
        {
            Writable();
            s=Seat(id);
            Guard(s,expected,generation);
            if (backend is not INativeLoginBackend supported) throw Conflict("当前控制器不支持打开已有的 Windows 登录窗口。");
            native=supported;
            if (transitions.ContainsKey(id)) throw Conflict("工位正在切换状态。");
            firstOpen=s.NativeLogin==null;
            if (fromSetup && (!s.OperatorSetup || !DeskJson.Equal(s.SetupOwner,ownerHash) || s.SetupStatus!="starting"))
                throw Conflict("启动请求已失效。");
            if (open && !CanLoginOwner(s,ownerHash,fromSetup)) throw Conflict("未能取得此工位登录窗口的控制权。");
            if (!open && (firstOpen || !DeskJson.Equal(s.NativeLoginOwner,ownerHash)))
                throw Conflict("请在打开登录窗口的监控台页面完成验证。");
            t=s.TaskId==null?null:TaskById(s.TaskId);
            identity=firstOpen?Identity(s,t).Identity:s.NativeLoginIdentity ?? throw Conflict("缺少原工位的身份记录。");
            controller=firstOpen?ControllerStamp.From(Identity(s,t)):s.NativeOperatorController;
            if(firstOpen && backend is INativeOperatorBackend && (controller==null ||
               t?.AssignedController is { } assigned && (assigned.Pid!=controller.Pid ||
               assigned.Instance!=null && assigned.Instance!=controller.Instance || assigned.WakeAttemptId!=controller.WakeAttemptId)))
                throw Conflict("任务登记的原生控制器已变化，工位仍然保留。");
            s.NativeOperatorController=controller;
            s.NativeLoginIdentity=identity;
            nativeOwnerSeen[id]=clock.GetUtcNow();
            if (fromSetup)
            {
                s.OperatorSetup=false; s.SetupAttempted=false; s.SetupOwner=null; s.SetupStatus=null; s.SetupMessage=null;
                setupOwnerSeen.Remove(id);
                s.PreviousSetupIdentity=null; s.PreviousSetupSession=null;
                s.InterruptedSetupIdentity=null; s.InterruptedSetupSession=null;
            }
            s.NativeLoginOwner=ownerHash;
            s.NativeLogin=open?"opening":"checking";
            s.NativeLoginMessage=open?"正在打开可操作的独立桌面。":"正在恢复只读监控并核验工位。";
            if (t!=null)
            {
                if (firstOpen)
                {
                    DropRequest(s,t);
                    t.PanicPaused=false;
                    if (t.Status is "running" or "waiting") t.PriorStatus=t.Status;
                    if (t.Status=="manual" && t.ManualPriorStatus is "running" or "waiting") t.PriorStatus=t.ManualPriorStatus;
                    t.Status=t.Status=="needs_attention" || t.Remediating ? "needs_attention":"paused";
                    t.Remediating=false;
                    s.ManualOwner=null;
                }
                Bump(s,t);
            }
            else s.LeaseGeneration++;
            s.DisplayGeneration++;
            StartTransition(id);
            Event($"{id} · {s.NativeLoginMessage}");
            Save();
        }

        var lane=lanes[id];
        await lane.WaitAsync();
        Task ReleaseTaskInput(DeskTask task) => ReleaseInputAsync(s,task,native is INativeOperatorBackend fenced
            ?()=>fenced.ReleaseOperatorInputAsync(configs[id],identity,controller ?? throw Conflict("缺少原生控制器身份。")):null);
        try
        {
            if (open)
            {
                // In-flight operations ran before this exclusive lane was granted. An agent
                // cannot enter a new operation after the persisted login reservation above.
                if (t!=null)
                {
                    try { await ReleaseTaskInput(t); }
                    catch(Exception ex)
                    {
                        lock(sync)
                        {
                            Writable();
                            Attention(s,t,$"接管前未能确认键鼠已释放。{ex.Message}");
                            Save();
                        }
                        throw;
                    }
                }
                if(native is INativeOperatorBackend interactive)
                {
                    if(controller==null)
                    {
                        controller=await interactive.IdentifyReservedOperatorAsync(configs[id],identity);
                        lock(sync) { s.NativeOperatorController=controller; Save(); }
                    }
                    await interactive.OpenOperatorAsync(configs[id],identity,controller);
                }
                else await native.OpenLoginAsync(configs[id],identity);
                lock(sync)
                {
                    s.NativeLogin="active";
                    s.NativeLoginMessage="可在独立桌面使用键盘和鼠标。如果 Windows 提示登录，请在该窗口输入凭据。关闭窗口即可返回监控。";
                    Save();
                }
                return;
            }

            var verified=native is INativeOperatorBackend guarded
                ?await guarded.ReturnOperatorAsync(configs[id],identity,controller ?? throw Conflict("请先重新接管此工位以核对原生控制器。"),onlyIfClosed)
                :await native.ReturnLoginAsync(configs[id],identity);
            lock(sync)
            {
                if(verified.Identity!=identity || verified.SessionId!=s.LastSessionId ||
                    verified.Width<=0 || verified.Height<=0) throw Conflict("返回的桌面与登录前的工位身份或尺寸不符。");
                live[id]=verified;
                errors.Remove(id);
                s.Width=verified.Width; s.Height=verified.Height;
            }
            if (t!=null) await ReleaseTaskInput(t);
            lock(sync)
            {
                s.NativeLogin=null; s.NativeLoginOwner=null; s.NativeLoginIdentity=null; s.NativeLoginMessage=null;
                s.NativeOperatorController=null;
                if(s.TaskWakePhase=="quarantined") ClearWake(s);
                nativeOwnerSeen.Remove(id);
                Event($"{id} · 已验证 Windows 桌面并恢复只读模式。");
                Save();
            }
        }
        catch(Exception ex)
        {
            lock(sync)
            {
                s.NativeLogin="needs_attention";
                s.NativeLoginMessage=ex.Message;
                if (t!=null && t.HasInput!=false && !t.InputReleaseConfirmed && t.Status!="needs_attention")
                    Attention(s,t,"工位输入释放尚未确认，正在等待操作员核对。");
                Event($"{id} · 工位仍由操作员保留。{ex.Message}");
                Save();
            }
            throw Unavailable(ex.Message);
        }
        finally
        {
            lock(sync)
            {
                EndTransition(id);
                if (!storageFault && Pump()) Save();
            }
            lane.Release();
        }
    }
}
