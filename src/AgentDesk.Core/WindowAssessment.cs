using System.Globalization;
using System.Text.Json;

namespace AgentDesk.Core;

public sealed partial class Pool
{
    private sealed record WindowDiff(JsonElement[] Current,int? BaselineCount,JsonElement[]? Added,SystemWindowCandidate[]? Missing);
    private sealed record WindowAssessment(WindowDiff Diff,SystemWindowEvidence[] Retained,JsonElement[]? Unresolved,
        SystemWindowRejection[] Reasons,bool Changed,SystemWindowCheck? Check):IDisposable
    {
        public void Dispose()=>Check?.Dispose();
    }
    private static SystemWindowCandidate WindowKey(JsonElement w)
    {
        if(w.ValueKind!=JsonValueKind.Object || !w.TryGetProperty("processId",out var pid) || pid.ValueKind!=JsonValueKind.Number ||
            !pid.TryGetInt32(out var p) || p<=0 || !w.TryGetProperty("hwnd",out var hwnd) || hwnd.ValueKind!=JsonValueKind.Number ||
            !hwnd.TryGetInt64(out var h) || h==0) throw Unavailable("窗口缺少有效的 PID 或 HWND。");
        return new(p,h);
    }
    private static WindowDiff WindowDifference(DeskTask task,JsonElement windows)
    {
        if(windows.ValueKind!=JsonValueKind.Array) throw Unavailable("控制器返回的窗口列表无效。");
        var current=windows.EnumerateArray().ToArray();
        var keys=current.Select(WindowKey).ToHashSet();
        if(keys.Count!=current.Length) throw Unavailable("窗口列表含有重复身份。");
        if(task.BaselineWindows==null) return new(current,null,null,null);
        HashSet<SystemWindowCandidate> baseline=[];
        foreach(var raw in task.BaselineWindows)
        {
            var parts=raw.Split('/');
            if(parts.Length!=2 || !int.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var pid) || pid<=0 ||
                !long.TryParse(parts[1],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var hwnd) || hwnd==0 ||
                !baseline.Add(new(pid,hwnd))) throw Unavailable("原始窗口基线无法核实。");
        }
        return new(current,baseline.Count,current.Where(w=>!baseline.Contains(WindowKey(w))).ToArray(),baseline.Except(keys).ToArray());
    }
    private static string? Exclusion(DeskTask task,JsonElement window,SystemWindowCandidate key)
    {
        if(task.Apps.Any(app=>app.Pid==key.ProcessId)) return "该 PID 属于本任务登记的应用。";
        static string? Text(JsonElement w,string name)=>w.TryGetProperty(name,out var v) && v.ValueKind==JsonValueKind.String?v.GetString():null;
        if(!string.Equals(Text(window,"processName"),"TextInputHost",StringComparison.OrdinalIgnoreCase) ||
            Text(window,"className")!="Windows.UI.Core.CoreWindow") return "窗口的进程名或窗口类不符合 Windows 输入组件。";
        if(!window.TryGetProperty("isForeground",out var front) || front.ValueKind!=JsonValueKind.False)
            return "窗口在前台或无法确认其前台状态。";
        return null;
    }
    private static bool FitsEvidence(SystemWindowEvidence evidence,BackendInfo peer)
    {
        var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if(string.IsNullOrEmpty(windows)) return false;
        var image=Path.Combine(windows,"SystemApps","MicrosoftWindows.Client.CBS_cw5n1h2txyewy","TextInputHost.exe");
        return evidence.SessionId==peer.SessionId && evidence.ProcessStartUtcTicks>0 && evidence.ProcessStartUtcTicks<=DateTimeOffset.MaxValue.Ticks &&
            evidence.WindowClass=="Windows.UI.Core.CoreWindow" && evidence.SignatureStatus=="Valid" && evidence.Signer=="Microsoft Windows" &&
            string.Equals(evidence.ImagePath,image,StringComparison.OrdinalIgnoreCase);
    }
    private async Task<WindowAssessment> AssessWindowsAsync(SeatConfig config,DeskTask task,BackendInfo peer,JsonElement initial)
    {
        var diff=WindowDifference(task,initial);
        if(diff.Added is not {Length:>0} initialAdded) return new(diff,[],diff.Added,[],false,null);
        var candidates=initialAdded.Where(w=>Exclusion(task,w,WindowKey(w))==null).Select(WindowKey).ToHashSet();
        var stamp=ControllerStamp.From(peer);
        var unavailable="未能核实原控制器身份或系统输入组件的进程和签名。";
        SystemWindowCheck? check=null;
        try
        {
            bool changed=false;
            if(candidates.Count>0 && backend is ISystemWindowClassifier classifier && stamp!=null && peer.Identity==task.SeatIdentity &&
                (task.AssignedController==null || task.AssignedController==stamp))
            {
                check=await classifier.CheckSystemWindowsAsync(config,task.SeatIdentity!,peer,candidates.ToArray());
                if(check.Peer.Identity!=peer.Identity || check.Peer.SessionId!=peer.SessionId || check.Peer.AgentPid!=peer.AgentPid ||
                    check.Peer.AgentStartUtcTicks!=peer.AgentStartUtcTicks || ControllerStamp.From(check.Peer)!=stamp)
                    throw Conflict("核实系统窗口时控制器或子会话发生变化。");
                diff=WindowDifference(task,check.Windows);
                changed=!initialAdded.Select(WindowKey).ToHashSet().SetEquals(diff.Added!.Select(WindowKey));
            }
            var verified=check?.Verified.ToDictionary(e=>new SystemWindowCandidate(e.ProcessId,e.Hwnd)) ?? [];
            var rejections=check?.Rejected?.ToDictionary(e=>new SystemWindowCandidate(e.ProcessId,e.Hwnd)) ?? [];
            List<SystemWindowEvidence> retained=[]; List<JsonElement> unresolved=[]; List<SystemWindowRejection> reasons=[];
            foreach(var w in diff.Added!)
            {
                var key=WindowKey(w);
                var reason=Exclusion(task,w,key);
                if(reason==null && candidates.Contains(key) && check?.EvidenceLease!=null &&
                    verified.TryGetValue(key,out var evidence) && FitsEvidence(evidence,peer))
                { retained.Add(evidence); continue; }
                unresolved.Add(w);
                reason??=rejections.GetValueOrDefault(key)?.Reason ?? unavailable;
                reasons.Add(new(key.ProcessId,key.Hwnd,reason));
            }
            return new(diff,retained.ToArray(),unresolved.ToArray(),reasons.ToArray(),changed,check);
        }
        catch { check?.Dispose(); throw; }
    }
}
