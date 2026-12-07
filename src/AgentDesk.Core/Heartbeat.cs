namespace AgentDesk.Core;

public sealed partial class Pool
{
    private bool Expired(DeskTask t) => t.Disconnected || !t.LastSeenAt.HasValue ||
        clock.GetUtcNow()-t.LastSeenAt.Value>=heartbeatTimeout;
    private bool ParkExpiredQueue()
    {
        bool changed=false;
        foreach (var id in state.Queue)
        {
            var t=TaskById(id);
            if (t.Disconnected || !Expired(t)) continue;
            t.Disconnected=true;
            t.Error="等待 Agent 重新连接，已暂停分配。";
            foreach(var s in state.Seats.Values.Where(s=>s.ReservedTaskId==id))
            {
                if(s.TaskWakeTaskId==id) { RevokeWake(s,"The reserving agent heartbeat expired."); continue; }
                if(s.TaskId!=null) DropRequest(s,TaskById(s.TaskId));
                s.ReservedTaskId=null;
            }
            changed=true;
        }
        return changed;
    }
    public Task HeartbeatAsync(string id,string token,long gen)
    {
        lock(sync)
        {
            var t=Auth(id,token); Generation(t,gen);
            if (t.Status is "ended" or "completed") throw Conflict("任务已经结束。");
            Task fence=Task.CompletedTask;
            if (t.SeatId!=null && t.Status is ("running" or "waiting") && Expired(t) && !transitions.ContainsKey(t.SeatId))
                fence=DisconnectPause(Seat(t.SeatId),t);
            t.LastSeenAt=clock.GetUtcNow(); t.Disconnected=false;
            if(t.Status=="queued") t.Error=null;
            Pump(); Save(); return fence;
        }
    }
    public Task DisconnectAsync(string id,string token,long gen)
    {
        lock(sync)
        {
            var t=Auth(id,token); Generation(t,gen);
            if (t.Status is "ended" or "completed") return Task.CompletedTask;
            if (t.Status=="queued") { MoveQueue(id,"cancel"); return Task.CompletedTask; }
            t.Disconnected=true;
            if (t.Status is "running" or "waiting" && t.SeatId!=null && !transitions.ContainsKey(t.SeatId))
                return DisconnectPause(Seat(t.SeatId),t);
            Pump(); Save(); return Task.CompletedTask;
        }
    }
    private Task DisconnectPause(SeatRecord s,DeskTask t)
    {
        t.Disconnected=true; t.PriorStatus=t.Status;
        t.Error="Agent 连接已中断，工位与任务现场已保留。";
        return ChangeControl(s,t,"paused",null);
    }
    public async Task ExpireHeartbeatsAsync()
    {
        List<Task> paused=[];
        lock(sync)
        {
            if (Pump()) Save();
            foreach (var s in state.Seats.Values.Where(s=>s.TaskId!=null && !transitions.ContainsKey(s.Id)))
            {
                var t=TaskById(s.TaskId!);
                if (t.Status is "running" or "waiting" && Expired(t)) paused.Add(DisconnectPause(s,t));
            }
        }
        // Each failed release already quarantined its seat. Continue checking other seats.
        try { await Task.WhenAll(paused); } catch(DeskException ex) when (ex.Status==503) {}
    }
}
