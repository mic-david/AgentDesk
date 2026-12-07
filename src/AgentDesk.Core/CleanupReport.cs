using System.Text.Json;

namespace AgentDesk.Core;

public sealed partial class Pool
{
    private bool CanCleanupReport(SeatRecord s,DeskTask? t)
    {
        if (storageFault || backend is not ICleanupReportBackend || t==null || t.Status!="needs_attention" ||
            t.PendingOutcome is not ("ended" or "completed" or "queued") || t.SeatId!=s.Id || s.TaskId!=t.Id ||
            t.Remediating || s.ManualOwner!=null || s.NativeLogin!=null || s.OperatorSetup ||
            s.TaskWakePhase!=null || transitions.ContainsKey(s.Id) || !configs.ContainsKey(s.Id)) return false;
        return live.TryGetValue(s.Id,out var peer) && peer.Identity==t.SeatIdentity && peer.SessionId==s.LastSessionId &&
            peer.Capabilities.Contains("window_list") && ControllerStamp.From(peer) is {} stamp &&
            (t.AssignedController==null || t.AssignedController==stamp);
    }

    public async Task<JsonElement> CleanupReportAsync(string id,string expectedTaskId,long generation)
    {
        DeskTask GuardReport()
        {
            var s=Seat(id); Guard(s,expectedTaskId,generation);
            if(string.IsNullOrEmpty(expectedTaskId) || s.TaskId==null || !state.Tasks.TryGetValue(s.TaskId,out var task) ||
                task.LeaseGeneration!=generation || !CanCleanupReport(s,task))
                throw Conflict("清理报告需要同一工位、原任务和等待清理的稳定状态。");
            return task;
        }
        string identity;
        SeatConfig cfg;
        SemaphoreSlim lane;
        ControllerStamp startStamp;
        lock(sync)
        {
            var task=GuardReport();
            identity=task.SeatIdentity!; cfg=configs[id]; lane=lanes[id];
            startStamp=ControllerStamp.From(live[id])!;
        }
        await lane.WaitAsync();
        try
        {
            DeskTask task;
            lock(sync) task=GuardReport();
            var peer=await backend.ProbeAsync(cfg);
            if(peer.Identity!=identity || ControllerStamp.From(peer)!=startStamp)
                throw Conflict("读取前控制器或原桌面身份已变化。");
            lock(sync) GuardReport();
            var read=await ((ICleanupReportBackend)backend).ReadCleanupWindowsAsync(cfg,identity,peer);
            if(read.Peer.Identity!=identity || read.Peer.SessionId!=peer.SessionId || read.Peer.AgentPid!=peer.AgentPid ||
                read.Peer.AgentStartUtcTicks!=peer.AgentStartUtcTicks || ControllerStamp.From(read.Peer)!=startStamp)
                throw Conflict("读取过程中控制器或子进程身份已变化。");
            using var assessment=await AssessWindowsAsync(cfg,task,peer,read.Windows);
            lock(sync)
            {
                GuardReport();
                if(ControllerStamp.From(live[id])!=startStamp) throw Conflict("工位控制器已变化。");
                var diff=assessment.Diff;
                return DeskJson.Element(new {seatId=id,taskId=task.Id,leaseGeneration=generation,observedAt=DateTimeOffset.UtcNow,sessionId=peer.SessionId,
                    historicalControllerEvidenceUnavailable=task.AssignedController==null,controllerWitness=startStamp,
                    baselinePresent=diff.BaselineCount.HasValue,baselineCount=diff.BaselineCount,currentCount=diff.Current.Length,
                    unchangedCount=diff.Added==null?(int?)null:diff.Current.Length-diff.Added.Length,
                    added=diff.Added,missing=diff.Missing,current=diff.Current,
                    retainedSystemWindows=assessment.Retained,unresolvedAdded=assessment.Unresolved,
                    unresolvedReasons=assessment.Reasons,windowSetChangedDuringVerification=assessment.Changed});
            }
        }
        finally { lane.Release(); }
    }

}
