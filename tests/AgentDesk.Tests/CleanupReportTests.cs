using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDesk.Core;

static partial class Tests
{
    static JsonElement WindowSet(params (int Pid,int Hwnd,string Title)[] items)=>
        DeskJson.Element(items.Select(w=>new {processId=w.Pid,hwnd=w.Hwnd,title=w.Title,className="FixtureWindow",
            processName="Fixture",left=0,top=0,width=480,height=320,isForeground=false,isMinimized=true,extraNativeField=29}).ToArray());

    static async Task<(string Id,JsonElement Ticket)> PendingWindowCleanup(WFixture f)
    {
        var ticket=f.Acquire("cleanup-report-test");
        var w=f.Begin(); f.Online(w.Id);
        f.B.Live[w.Id]=f.B.Live[w.Id] with {ControllerInstance=Guid.NewGuid().ToString("N")};
        await f.Finish(w);
        var id=Str(ticket,"taskId"); var token=Str(ticket,"leaseToken"); var gen=Gen(f.Status(ticket));
        await Rejected(()=>f.P.CleanupReportAsync(w.Id,id,gen),409);
        f.B.Windows=WindowSet((23,2301,"retained window"),(24,2401,"removed window"));
        await f.P.AgentActionAsync(id,token,gen,"keyboard_type",DeskJson.Element(new{text="synthetic"}),null);
        f.B.Windows=WindowSet((23,2301,"retained window"),(31,3101,"unclassified <sample>"));
        await Rejected(()=>f.P.AgentFinishAsync(id,token,gen,false),503);
        return (id,ticket);
    }
    static async Task CleanupWindowReport()
    {
        using var f=new WFixture();
        var (id,ticket)=await PendingWindowCleanup(f);var gen=Gen(f.Status(ticket));
        var path=Path.Combine(f.Dir,"pool.json");var before=File.ReadAllBytes(path);
        var inputs=f.B.Inputs;
        await Rejected(()=>f.P.CleanupReportAsync("s1","other-task",gen),409);
        await Rejected(()=>f.P.CleanupReportAsync("s1",id,gen-1),409);
        Check(f.B.ReportReads==0,"Wrong task or generation reached the backend");
        var report=await f.P.CleanupReportAsync("s1",id,gen);
        Check(report.GetProperty("baselineCount").GetInt32()==2 && report.GetProperty("currentCount").GetInt32()==2 &&
            report.GetProperty("unchangedCount").GetInt32()==1 && !report.GetProperty("historicalControllerEvidenceUnavailable").GetBoolean(),"Incorrect cleanup report counts or provenance");
        var added=report.GetProperty("added").EnumerateArray().Single();
        var missing=report.GetProperty("missing").EnumerateArray().Single();
        Check(Str(added,"title")=="unclassified <sample>" && added.GetProperty("extraNativeField").GetInt32()==29 &&
            missing.GetProperty("processId").GetInt32()==24 && missing.GetProperty("hwnd").GetInt64()==2401 && !missing.TryGetProperty("title",out _),"Lost or invented diagnostic metadata");
        Check(before.SequenceEqual(File.ReadAllBytes(path)) && f.B.Inputs==inputs && Gen(f.Status(ticket))==gen &&
            Str(f.Status(ticket),"status")=="needs_attention","Read-only report changed occupancy, ownership or persistent state");
        f.B.ReportResult=b=>b with {ControllerInstance=Guid.NewGuid().ToString("N")};
        await Rejected(()=>f.P.CleanupReportAsync("s1",id,gen),409);
        f.B.ReportResult=null;
        var original=f.B.Live["s1"]; f.B.Live["s1"]=original with {ControllerPid=999};
        await Rejected(()=>f.P.CleanupReportAsync("s1",id,gen),409);
        f.B.Live["s1"]=original;
        f.B.ReportEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);f.B.ReportContinue=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingReport=f.P.CleanupReportAsync("s1",id,gen);await f.B.ReportEntered.Task;
        var retry=f.P.RetryCleanAsync("s1",id,gen);
        f.B.ReportContinue.SetResult();
        await Rejected(()=>pendingReport,409); await Rejected(()=>retry,503);
        Check(Str(f.Status(ticket),"status")=="needs_attention","A concurrent retry falsely released the workstation");
    }
    static async Task HistoricalCleanupWindowReport()
    {
        using var f=new WFixture();
        var (id,ticket)=await PendingWindowCleanup(f);
        f.P.Dispose();
        var path=Path.Combine(f.Dir,"pool.json");
        var saved=JsonNode.Parse(File.ReadAllBytes(path))!;
        var task=saved["tasks"]![id]!.AsObject();
        task.Remove("assignedController"); task["baselineWindows"]=null;
        File.WriteAllText(path,saved.ToJsonString());
        f.P=f.Load(); await f.P.RefreshAsync();
        var gen=Gen(f.Status(ticket));
        var report=await f.P.CleanupReportAsync("s1",id,gen);
        Check(report.GetProperty("historicalControllerEvidenceUnavailable").GetBoolean() &&
            !report.GetProperty("baselinePresent").GetBoolean() && report.GetProperty("currentCount").GetInt32()==2 &&
            report.GetProperty("baselineCount").ValueKind==JsonValueKind.Null && report.GetProperty("added").ValueKind==JsonValueKind.Null &&
            report.GetProperty("missing").ValueKind==JsonValueKind.Null,"Missing v6 evidence treated as an empty baseline or a historical controller stamp");
        f.B.Live["s1"]=f.B.Live["s1"] with {Identity="different-child",AgentStartUtcTicks=111};
        await Rejected(()=>f.P.CleanupReportAsync("s1",id,gen),409);
        Check(f.B.ReportReads==1,"Historical read queried a replacement child");
    }
}
