using System.Globalization;

namespace AgentDesk.Core;

public interface ISeatShutdownBackend
{
    // Return only after a verified receipt for this exact child and controller.
    Task ShutdownAsync(SeatConfig config,BackendInfo expected);
}

public sealed record ShutdownTarget(string IdentityTag,string ControllerInstance,int ControllerPid,int SessionId,int AgentPid,string AgentStartUtcTicks)
{
    internal bool Valid() => IdentityTag is {Length:64} && IdentityTag.All(Uri.IsHexDigit) &&
        Guid.TryParseExact(ControllerInstance,"N",out _) && ControllerPid>0 && SessionId>0 && AgentPid>0 && ControllerPid!=AgentPid &&
        long.TryParse(AgentStartUtcTicks,NumberStyles.None,CultureInfo.InvariantCulture,out var ticks) &&
        ticks>0 && ticks<=DateTime.MaxValue.Ticks && ticks.ToString(CultureInfo.InvariantCulture)==AgentStartUtcTicks;

    internal static ShutdownTarget? From(SeatRecord s,BackendInfo? b)
    {
        if(b?.ControllerInstance==null || b.ControllerPid is not >0 || b.AgentPid is not >0 || b.AgentStartUtcTicks is not >0 ||
            b.Identity!=s.LastIdentity || b.SessionId!=s.LastSessionId || !b.Capabilities.Contains("seat_shutdown")) return null;
        var parts=b.Identity.Split('/');
        if(parts.Length!=6 || parts[0]!=s.Id || !parts[1].StartsWith("S-1-",StringComparison.Ordinal) ||
            !int.TryParse(parts[2],NumberStyles.None,CultureInfo.InvariantCulture,out int parent) ||
            parent<=0 || parent==b.SessionId || parts[3]!=b.SessionId.ToString(CultureInfo.InvariantCulture) ||
            parts[4]!=b.AgentPid.Value.ToString(CultureInfo.InvariantCulture) || parts[5]!=b.AgentStartUtcTicks.Value.ToString(CultureInfo.InvariantCulture)) return null;
        var target=new ShutdownTarget(DeskJson.Hash(b.Identity),b.ControllerInstance,b.ControllerPid.Value,b.SessionId,b.AgentPid.Value,parts[5]);
        return target.Valid()?target:null;
    }
}

public sealed partial class Pool
{
    private bool ExclusiveShutdownTarget(SeatRecord s,BackendInfo observed) => UniquePeer(s,observed) &&
        !state.Seats.Values.Any(other=>other.Id!=s.Id && other.LastIdentity!=null && other.LastSessionId==observed.SessionId);

    private string? ShutdownUnavailable(SeatRecord s,BackendInfo? observed,ShutdownTarget? target)
    {
        if(s.ShutdownStatus=="closing") return "正在关闭此工位，请等待 Windows 确认注销。";
        if(storageFault || state.Settings.Panic) return "工位池已暂停操作。";
        if(s.TaskId!=null || s.ReservedTaskId!=null || s.TaskWakePhase!=null || s.ManualOwner!=null)
            return "请先结束工位上的任务并完成输入释放与清理。";
        if(s.NativeLogin!=null || s.OperatorSetup || s.SetupStatus!=null || transitions.ContainsKey(s.Id))
            return "请先归还原生窗口并等待工位操作完成。";
        if(observed==null) return s.ShutdownStatus=="needs_attention"?"上次注销尚未核实，等待原工位重新报告身份。":"工位尚未连接。";
        if(backend is not ISeatShutdownBackend || target==null) return "当前控制器未提供已核验的安全关闭能力。";
        if(s.PendingShutdownTarget!=null && s.PendingShutdownTarget!=target) return "当前会话与上次关闭操作的原工位不符。";
        if(!ExclusiveShutdownTarget(s,observed)) return "其他工位也登记了此 Windows 会话，请先核对。";
        return null;
    }

    public async Task ShutdownAsync(string id,string? expectedTaskId,long generation,ShutdownTarget target)
    {
        if(!target.Valid()) throw Invalid("关闭工位的身份字段不完整。");
        SeatRecord s;
        SeatConfig config;
        ISeatShutdownBackend closer;
        bool previousUnconfirmed;
        lock(sync)
        {
            Writable();
            s=Seat(id); Guard(s,expectedTaskId,generation);
            var observed=live.GetValueOrDefault(id);
            var current=ShutdownTarget.From(s,observed);
            if(ShutdownUnavailable(s,observed,current) is {} reason) throw Conflict(reason);
            if(current!=target) throw Conflict("确认时的工位身份已变化，请重新查看。");
            config=configs[id]; closer=(ISeatShutdownBackend)backend;
            previousUnconfirmed=s.PendingShutdownTarget!=null;
            s.PendingShutdownTarget=target; s.ShutdownStatus="closing"; s.ShutdownMessage=null;
            s.LeaseGeneration++; s.DisplayGeneration++;
            StartTransition(id); Save();
        }
        var lane=lanes[id];
        await lane.WaitAsync();
        bool submitted=false;
        try
        {
            var fresh=await backend.ProbeAsync(config);
            lock(sync)
            {
                if(state.Settings.Panic || ShutdownTarget.From(s,fresh)!=target || !ExclusiveShutdownTarget(s,fresh))
                    throw Conflict("工位身份或状态已变化，未下发注销请求。");
                submitted=true;
            }
            await closer.ShutdownAsync(config,fresh);
            lock(sync)
            {
                s.LastClosedIdentityTag=target.IdentityTag;
                s.PendingShutdownTarget=null; s.ShutdownStatus=null; s.ShutdownMessage=null;
                s.LastSessionId=0; s.LastIdentity=null; s.Width=0; s.Height=0;
                s.PreviousSetupIdentity=null; s.PreviousSetupSession=null;
                s.InterruptedSetupIdentity=null; s.InterruptedSetupSession=null;
                live.Remove(id); errors.Remove(id);
                Event($"{id} · Windows 已确认注销子会话 {target.SessionId}。");
            }
        }
        catch(Exception ex)
        {
            lock(sync)
            {
                live.Remove(id);
                if(submitted || previousUnconfirmed)
                {
                    s.ShutdownStatus="needs_attention";
                    s.ShutdownMessage="未收到原工位的注销确认。"+ex.Message;
                    Event($"{id} · {s.ShutdownMessage}");
                }
                else { s.PendingShutdownTarget=null; s.ShutdownStatus=null; s.ShutdownMessage=null; }
            }
            if(ex is DeskException) throw;
            throw Unavailable(ex.Message);
        }
        finally
        {
            try
            {
                lock(sync)
                {
                    s.LeaseGeneration++; s.DisplayGeneration++;
                    EndTransition(id); Pump(); Save();
                }
            }
            finally { lane.Release(); }
        }
    }
}
