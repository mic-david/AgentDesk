using System.Text.Json;

namespace AgentDesk.Core;

public sealed partial class Pool
{
    private void DropRequest(SeatRecord s,DeskTask outgoing)
    {
        if (outgoing.CheckpointRequestId==null) return;
        outgoing.CheckpointRequestId=null;
        outgoing.CheckpointDeadline=null;
        s.ReservedTaskId=null;
    }
    public void MoveQueue(string id,string command)
    {
        lock(sync)
        {
            Writable();
            var t=TaskById(id);
            var index=state.Queue.IndexOf(id);
            if (index<0 || t.Status!="queued") throw Conflict("任务已离开队列。");
            var reservation=state.Seats.Values.FirstOrDefault(s=>s.ReservedTaskId==id);
            if (reservation!=null && command!="cancel") throw Conflict("任务已经预留目标工位。");
            if (command=="cancel")
            {
                if (reservation!=null)
                {
                    if (reservation.TaskId!=null) DropRequest(reservation,TaskById(reservation.TaskId));
                    reservation.ReservedTaskId=null;
                }
                state.Queue.RemoveAt(index);
                t.Status="ended"; t.FinishedAt=DateTimeOffset.UtcNow; t.LeaseGeneration++;
                Event($"已取消排队 · {t.Title}");
            }
            else
            {
                int target=command switch { "up"=>Math.Max(0,index-1), "down"=>Math.Min(state.Queue.Count-1,index+1),
                    "promote"=>0, _=>throw Invalid("未知队列操作。") };
                state.Queue.RemoveAt(index); state.Queue.Insert(target,id);
            }
            Pump(); Save();
        }
    }
    public Task AgentFinishAsync(string id,string token,long gen,bool completed)
    {
        lock(sync)
        {
            var t=Auth(id,token);
            Generation(t,gen);
            if (!completed && t.Status=="queued") { MoveQueue(id,"cancel"); return Task.CompletedTask; }
            if (!completed && CancelOccupiedWake(t)) return Task.CompletedTask;
            if (t.Status is not ("running" or "waiting") || state.Settings.Panic || Expired(t))
                throw Conflict("任务当前不能提交结果。");
            return BeginClean(Seat(t.SeatId!),t,completed?"completed":"ended");
        }
    }
    public Task SetWaitingAsync(string id,string token,long gen,bool waiting)
    {
        lock(sync)
        {
            var t=Auth(id,token);
            Generation(t,gen);
            if (t.SeatId==null || state.Settings.Panic || Expired(t)) throw Conflict("任务无法切换等待状态。");
            var s=Seat(t.SeatId);
            Stable(s);
            if (t.Status is not ("running" or "waiting")) throw Conflict("任务无法切换等待状态。");
            if (!waiting) RequireAllocationPermission();
            var status=waiting?"waiting":"running";
            return t.Status!=status ? ChangeControl(s,t,status,null) : Task.CompletedTask;
        }
    }
    public Task ControlTaskAsync(string id,long gen,string command)
    {
        lock(sync)
        {
            var t=TaskById(id);
            Generation(t,gen);
            if(command=="end" && CancelOccupiedWake(t)) return Task.CompletedTask;
            if (t.SeatId==null) throw Conflict("任务没有占用工位。");
            var s=Seat(t.SeatId);
            Stable(s);
            if (t.Remediating) throw Conflict("请先结束本次人工清理。");
            if (command=="end")
            {
                var outcome=t.PendingOutcome ?? "ended";
                return BeginClean(s,t,outcome);
            }
            if (command=="pause" && t.Status is ("running" or "waiting"))
            {
                t.PriorStatus=t.Status;
                return ChangeControl(s,t,"paused",null);
            }
            if (command=="resume" && t.Status=="paused" && !state.Settings.Panic)
            {
                RequireAllocationPermission();
                if (Expired(t)) throw Conflict("请等待 Agent 重新连接后恢复任务。");
                t.Error=null;
                var next=t.PriorStatus=="waiting"?"waiting":"running";
                return ChangeControl(s,t,next,null);
            }
            throw Conflict("任务状态不允许该操作。");
        }
    }
    public Task TakeoverAsync(string id,string? expected,long gen,string owner,bool take)
    {
        lock(sync)
        {
            var s=Seat(id);
            Guard(s,expected,gen); Stable(s);
            if (s.TaskId==null || state.Settings.Panic) throw Conflict("当前无法切换输入权。");
            var t=TaskById(s.TaskId);
            if (take && t.Status is ("running" or "paused" or "waiting"))
            {
                RequireAllocationPermission();
                if (!Identity(s,t).Capabilities.Any(manualActions.Contains)) throw Conflict("当前控制器仅支持观察。");
                t.ManualPriorStatus=t.Status;
                return ChangeControl(s,t,"manual",DeskJson.Hash(owner));
            }
            if (!take && t.Status=="manual" && !t.Remediating && DeskJson.Equal(s.ManualOwner,DeskJson.Hash(owner)))
            {
                var next=Expired(t) || AllocationGateReason()!=null?"paused":t.ManualPriorStatus is "paused" or "waiting" ? t.ManualPriorStatus : "running";
                return ChangeControl(s,t,next,null);
            }
            throw Conflict("输入权不属于当前页面或任务状态已变化。");
        }
    }
    public Task RemediateAsync(string id,string? expected,long gen,string owner,bool begin)
    {
        lock(sync)
        {
            var s=Seat(id); Guard(s,expected,gen); Stable(s);
            if (s.TaskId==null || state.Settings.Panic) throw Conflict("当前无法处理该工位。");
            var t=TaskById(s.TaskId);
            if (begin && t.Status=="needs_attention" && Identity(s,t).Capabilities.Contains("screenshot") && Identity(s,t).Capabilities.Any(manualActions.Contains))
            {
                RequireAllocationPermission();
                t.Remediating=true;
                return ChangeControl(s,t,"manual",DeskJson.Hash(owner));
            }
            if (!begin && t.Remediating && t.Status=="manual" && DeskJson.Equal(s.ManualOwner,DeskJson.Hash(owner)))
            {
                t.Remediating=false;
                return ChangeControl(s,t,"needs_attention",null);
            }
            throw Conflict("该工位未进入当前页面的人工清理模式。");
        }
    }
    // The caller holds sync. Fence immediately, drain the seat lane, then release held input.
    private Task ChangeControl(SeatRecord s,DeskTask t,string next,string? owner)
    {
        Stable(s);
        DropRequest(s,t);
        StartTransition(s.Id);
        Bump(s,t);
        t.Status=next; s.ManualOwner=owner;
        Event($"{s.Id} · {t.Title} · {next}");
        Save();
        return BarrierAsync(s,t,async () => await ReleaseInputAsync(s,t));
    }
    private async Task ReleaseInputAsync(SeatRecord s,DeskTask t,Func<Task>? release=null)
    {
        if (t.HasInput==false || t.InputReleaseConfirmed) return;
        if(release!=null) await release();
        else await backend.ReleaseAsync(configs[s.Id],t.SeatIdentity!);
        lock(sync)
        {
            if (t.PendingAction?.StartsWith("keyboard_",StringComparison.Ordinal)==true &&
                !Identity(s,t).Capabilities.Contains("release_input"))
                throw new InvalidOperationException("上一次按键未得到确认，当前控制器无法核实全部按键已释放。");
            t.InputReleaseConfirmed=true; Save();
        }
    }
    private async Task BarrierAsync(SeatRecord s,DeskTask t,Func<Task> operation)
    {
        var lane=lanes.GetValueOrDefault(s.Id);
        if (lane!=null) await lane.WaitAsync();
        try
        {
            lock(sync) Identity(s,t);
            await operation();
        }
        catch(Exception ex)
        {
            lock(sync)
            {
                Attention(s,t,ex.Message);
                Save();
            }
            throw Unavailable(ex.Message);
        }
        finally
        {
            lock(sync)
            {
                EndTransition(s.Id);
                if (!storageFault && Pump()) Save();
            }
            lane?.Release();
        }
    }
    private Task BeginClean(SeatRecord s,DeskTask t,string outcome,bool keepReservation=false)
    {
        Stable(s);
        if (!keepReservation && t.CheckpointRequestId!=null) DropRequest(s,t);
        t.CheckpointRequestId=null; t.CheckpointDeadline=null;
        StartTransition(s.Id);
        s.ManualOwner=null;
        Bump(s,t);
        t.Status="cleaning"; t.PendingOutcome=outcome; t.Error=null;
        Event($"{s.Id} · 正在清理「{t.Title}」。");
        Save();
        return BarrierAsync(s,t,async () =>
        {
            await ReleaseInputAsync(s,t);
            BackendInfo info;
            lock(sync) info=Identity(s,t);
            if (t.LaunchUnconfirmed && !info.Capabilities.Contains("task_processes"))
                throw new InvalidOperationException("未核实上一次启动的进程归属，已保留工位。");
            await backend.CleanupAsync(configs[s.Id],t.SeatIdentity!,t.RunId ?? t.Id,t.Apps.ToArray());
            using var assessment=t.BaselineWindows==null?null:await AssessWindowsAsync(configs[s.Id],t,info,
                await backend.CallAsync(configs[s.Id],t.SeatIdentity!,"window_list",DeskJson.Element(new{})));
            if(assessment?.Changed==true) throw new InvalidOperationException("核验期间新增窗口发生变化，工位已保留。");
            if(assessment?.Reasons.FirstOrDefault() is {} unresolved)
                throw new InvalidOperationException($"桌面仍有归属未确认的新窗口（PID {unresolved.ProcessId}，HWND {unresolved.Hwnd}）。{unresolved.Reason}");
            lock(sync)
            {
                if(assessment?.Retained.Length>0 && ControllerStamp.From(Identity(s,t))!=ControllerStamp.From(info))
                    throw Conflict("提交清理结果前控制器已变化。");
                t.CleanupRetainedSystemWindows=assessment?.Retained ?? [];
                t.Apps.Clear(); t.PendingAction=null; t.LaunchUnconfirmed=false; t.SeatId=null; t.SeatIdentity=null;
                t.Status=outcome; t.PendingOutcome=null; t.Error=null; t.PanicPaused=false;
                t.PriorStatus=null; s.TaskId=null;
                Bump(s,t);
                if (outcome=="queued") state.Queue.Insert(0,t.Id);
                else t.FinishedAt=DateTimeOffset.UtcNow;
                Event($"{s.Id} · {t.Title} · {outcome}");
                Pump(); Save();
            }
        });
    }
    public Task RetryCleanAsync(string id,string? expected,long gen)
    {
        lock(sync)
        {
            var s=Seat(id);
            Guard(s,expected,gen);
            if (s.TaskId==null) throw Conflict("该工位无需清理。");
            var t=TaskById(s.TaskId);
            if (t.Status!="needs_attention" || t.PendingOutcome==null) throw Conflict("尚未选择任务的结束方式。");
            return BeginClean(s,t,t.PendingOutcome,true);
        }
    }
    public Task PreemptAsync(string incoming,string seatId,string? expected,long gen,string mode)
    {
        lock(sync)
        {
            var s=Seat(seatId);
            Guard(s,expected,gen); Stable(s);
            RequireAllocationPermission();
            if (state.Settings.Panic || state.Settings.AllocationPaused || !Eligible(s) ||
                s.ReservedTaskId!=null || state.Seats.Values.Any(x=>x.ReservedTaskId==incoming) ||
                !state.Queue.Contains(incoming) || Expired(TaskById(incoming))) throw Conflict("任务或目标工位已变化。");
            if (s.TaskId==null && mode=="assign")
            {
                if(WakeEnabled) { s.ReservedTaskId=incoming; Pump(); }
                else Assign(s,TaskById(incoming));
                Save();
                return Task.CompletedTask;
            }
            if (s.TaskId==null) throw Conflict("请确认分配到空闲工位。");
            var t=TaskById(s.TaskId);
            if (t.Status is not ("running" or "paused")) throw Conflict("该工位不可插队。");
            if (mode=="end")
            {
                s.ReservedTaskId=incoming;
                return BeginClean(s,t,"ended",true);
            }
            if (mode=="checkpoint" && t.Capabilities.Contains("checkpoint") && t.Status=="running")
            {
                s.ReservedTaskId=incoming;
                t.CheckpointRequestId=Guid.NewGuid().ToString("N");
                t.CheckpointDeadline=DateTimeOffset.UtcNow.AddMinutes(2);
                Event($"{s.Id} · 等待 {t.AgentName} 确认已保存进度。");
                Save(); return Task.CompletedTask;
            }
            throw Conflict("原任务未声明可保存进度，或状态不支持此操作。");
        }
    }
    public Task ConfirmCheckpointAsync(string id,string token,long gen,string request,string reference)
    {
        lock(sync)
        {
            var t=Auth(id,token);
            Generation(t,gen);
            if (t.Status!="running" || !DeskJson.Equal(t.CheckpointRequestId,request) ||
                t.CheckpointDeadline<=DateTimeOffset.UtcNow || t.SeatId==null || state.Settings.Panic)
                throw Conflict("保存请求已失效。");
            if (string.IsNullOrWhiteSpace(reference) || reference.Length>4096) throw Invalid("需提供已保存的进度引用。");
            var s=Seat(t.SeatId);
            if (s.ReservedTaskId==null) throw Conflict("插队预留已取消。");
            t.CheckpointRef=reference;
            return BeginClean(s,t,"queued",true);
        }
    }
    private readonly SemaphoreSlim settingsLane=new(1,1);
    public async Task SettingsAsync(int? max,bool? allocationPaused,bool? panic)
    {
        await settingsLane.WaitAsync();
        try { await ApplySettingsAsync(max,allocationPaused,panic); }
        finally { settingsLane.Release(); }
    }
    private async Task ApplySettingsAsync(int? max,bool? allocationPaused,bool? panic)
    {
        List<Task> barriers=[];
        lock(sync)
        {
            Writable();
            if (max.HasValue && (max.Value<1 || max.Value>CapacityLimit)) throw Invalid($"当前配置支持的工位上限为 {CapacityLimit}。");
            if (max.HasValue)
            {
                if(max.Value>state.Settings.MaxSeats)
                    Materialize(max.Value);
                var priorVisibility=state.Seats.Values.ToDictionary(s=>s.Id,VisibleSeat);
                state.Settings.MaxSeats=max.Value;
                foreach(var s in state.Seats.Values.Where(s=>Retiring(s) && s.OperatorSetup && s.SetupStatus=="requested"))
                {
                    s.LeaseGeneration++;
                    s.SetupOwner=null;
                    setupOwnerSeen.Remove(s.Id);
                    if(s.SetupAttempted)
                    {
                        s.SetupStatus="waiting_setup";
                        s.SetupMessage="保留原工位现场，恢复容量后可重试启动。";
                    }
                    else
                    {
                        s.OperatorSetup=false; s.SetupStatus=null; s.SetupMessage=null;
                        s.PreviousSetupSession=null; s.PreviousSetupIdentity=null;
                        Event($"{s.Id} · 因缩容取消了尚未发出的启动请求。");
                    }
                }
                foreach(var s in state.Seats.Values.Where(s=>Retiring(s) && s.ReservedTaskId!=null))
                {
                    if(s.TaskId!=null) DropRequest(s,TaskById(s.TaskId));
                    s.ReservedTaskId=null;
                    Event($"{s.Id} · 工位缩容，已取消该工位的插队预留。");
                }
                foreach(var s in state.Seats.Values.Where(s=>priorVisibility[s.Id]!=VisibleSeat(s)))
                {
                    // Discard pre-retirement observations and invalidate any probe still in flight.
                    s.LeaseGeneration++; s.DisplayGeneration++;
                    live.Remove(s.Id); errors.Remove(s.Id);
                }
            }
            if (allocationPaused.HasValue) state.Settings.AllocationPaused=allocationPaused.Value;
            if (panic.HasValue && panic.Value!=state.Settings.Panic)
            {
                state.Settings.Panic=panic.Value;
                foreach (var s in state.Seats.Values.Where(x=>x.TaskId!=null))
                {
                    var t=TaskById(s.TaskId!);
                    if (!panic.Value && s.NativeLogin==null && t.Status=="paused" && t.PanicPaused && !transitions.ContainsKey(s.Id))
                    {
                        t.PanicPaused=false;
                        if (AllocationGateReason()!=null) continue;
                        var next=t.PriorStatus is "waiting" or "paused" ? t.PriorStatus : "running";
                        barriers.Add(ChangeControl(s,t,next,null));
                    }
                }
            }
            Pump(); Save();
        }
        if (panic==true)
        {
            Exception? error=null;
            HashSet<string> checkedAttention=[];
            while (true)
            {
                lock(sync)
                {
                    barriers.Clear();
                    barriers.AddRange(transitions.Values.Select(v=>v.Task));
                    foreach (var s in state.Seats.Values.Where(s=>s.TaskId!=null && !transitions.ContainsKey(s.Id)))
                    {
                        var t=TaskById(s.TaskId!);
                        if (s.NativeLogin!=null)
                        {
                            if (t.HasInput!=false && !t.InputReleaseConfirmed) error=Unavailable("登录窗口正由用户控制，尚未确认历史输入释放。");
                            continue;
                        }
                        if (t.Remediating)
                        {
                            t.Remediating=false;
                            barriers.Add(ChangeControl(s,t,"needs_attention",null));
                            continue;
                        }
                        if(t.Status=="needs_attention" && t.HasInput!=false && !t.InputReleaseConfirmed && checkedAttention.Add(s.Id))
                        {
                            StartTransition(s.Id);
                            barriers.Add(BarrierAsync(s,t,()=>ReleaseInputAsync(s,t)));
                            continue;
                        }
                        if (t.Status is not ("running" or "manual" or "waiting")) continue;
                        if (t.Status!="manual") t.PriorStatus=t.Status;
                        t.PanicPaused=t.Status!="manual" || t.ManualPriorStatus!="paused";
                        if(t.Status=="manual" && t.PanicPaused) t.PriorStatus=t.ManualPriorStatus;
                        barriers.Add(ChangeControl(s,t,"paused",null));
                    }
                }
                if (barriers.Count==0) break;
                try { await Task.WhenAll(barriers); } catch (Exception ex) { error=ex; }
            }
            if (error!=null) throw Unavailable(error.Message);
        }
        await Task.WhenAll(barriers);
    }
    public void SeatSettings(string id,string? expected,long gen,bool? cursor,bool? protect,string owner="",int? initialWidth=null,int? initialHeight=null,bool? enableFrameBufferRedirection=null)
    {
        lock(sync)
        {
            var s=Seat(id);
            Guard(s,expected,gen); Writable();
            if(initialWidth.HasValue || initialHeight.HasValue || enableFrameBufferRedirection.HasValue)
            {
                if(initialWidth.HasValue!=initialHeight.HasValue || initialWidth is <800 or >3840 || initialHeight is <600 or >2160)
                    throw Invalid("请同时提供初始分辨率宽度（800–3840）和高度（600–2160）。");
                if(!CanConfigureInitialResolution(s,owner)) throw Conflict("只能修改可启动的空闲离线工位的初始分辨率。");
                if((initialWidth.HasValue && (s.InitialWidth!=initialWidth || s.InitialHeight!=initialHeight)) ||
                    (enableFrameBufferRedirection.HasValue && s.EnableFrameBufferRedirection!=enableFrameBufferRedirection))
                {
                    s.InitialWidth=initialWidth??s.InitialWidth; s.InitialHeight=initialHeight??s.InitialHeight;
                    s.EnableFrameBufferRedirection=enableFrameBufferRedirection??s.EnableFrameBufferRedirection; s.LeaseGeneration++;
                    if(s.OperatorSetup) {s.SetupOwner=DeskJson.Hash(owner);setupOwnerSeen[id]=clock.GetUtcNow();}
                }
            }
            else Stable(s);
            if (cursor.HasValue) s.ShowCursor=cursor.Value;
            if (protect.HasValue) s.ProtectedPreview=protect.Value;
            Save();
        }
    }
    public async Task ResizeAsync(string id,string? expected,long gen,int width,int height)
    {
        if (width is <800 or >3840 || height is <600 or >2160) throw Invalid("分辨率超出可调整范围。");
        SeatRecord s; string identity;
        lock(sync)
        {
            s=Seat(id); Guard(s,expected,gen); Stable(s);
            var t=s.TaskId==null?null:TaskById(s.TaskId);
            if (t?.Status is "cleaning" or "needs_attention" || t?.Remediating==true || state.Settings.Panic) throw Conflict("当前无法调整分辨率。");
            var info=Identity(s,t);
            RequireAction(info,"resize");
            identity=info.Identity;
            if(t!=null) Bump(s,t); else s.LeaseGeneration++;
            s.DisplayGeneration++; StartTransition(id); Save();
        }
        var lane=lanes[id];
        await lane.WaitAsync();
        try
        {
            await backend.ReleaseAsync(configs[id],identity);
            var result=await backend.CallAsync(configs[id],identity,"resize",DeskJson.Element(new{width,height}));
            if (result.GetProperty("width").GetInt32()!=width || result.GetProperty("height").GetInt32()!=height)
                throw new InvalidDataException("控制器未确认请求的画面尺寸。");
            lock(sync) UpdateDimensions(s,width,height);
        }
        catch(Exception ex)
        {
            lock(sync)
            {
                if (s.TaskId!=null) Attention(s,TaskById(s.TaskId),ex.Message);
                else { live.Remove(id); errors[id]=ex.Message; }
                Save();
            }
            throw Unavailable(ex.Message);
        }
        finally { lock(sync) { EndTransition(id); if(!storageFault && Pump()) Save(); } lane.Release(); }
    }
}
