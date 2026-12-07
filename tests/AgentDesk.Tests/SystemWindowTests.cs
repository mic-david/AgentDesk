using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDesk.Core;

static partial class Tests
{
    sealed class EvidenceLease(Action release):IDisposable { public void Dispose()=>release(); }
    static object InputWindow(int pid=31,int hwnd=3101,string name="TextInputHost",string cls="Windows.UI.Core.CoreWindow",bool foreground=false)=>
        new {processId=pid,hwnd,title="Arbitrary window title",processName=name,className=cls,isForeground=foreground};
    static JsonElement WindowsWith(params object[] extra)=>
        DeskJson.Element(new object[]{new {processId=23,hwnd=2301,title="retained window"}}.Concat(extra).ToArray());
    static SystemWindowEvidence Genuine(BackendInfo peer,SystemWindowCandidate window)=>new(window.ProcessId,peer.SessionId,window.Hwnd,
        DateTimeOffset.UtcNow.AddHours(-1).UtcTicks,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SystemApps","MicrosoftWindows.Client.CBS_cw5n1h2txyewy","TextInputHost.exe"),"Valid","Microsoft Windows","Windows.UI.Core.CoreWindow");

    static async Task SystemWindowAssessment()
    {
        using var f=new WFixture(); var (id,t)=await PendingWindowCleanup(f);
        long gen()=>Gen(f.Status(t));
        Task<JsonElement> Report()=>f.P.CleanupReportAsync("s1",id,gen());
        Task Retry()=>f.P.RetryCleanAsync("s1",id,gen());
        string path=Path.Combine(f.Dir,"pool.json");
        var baseline=JsonNode.Parse(File.ReadAllBytes(path))!["tasks"]![id]!["baselineWindows"]!.ToJsonString();
        f.B.Windows=WindowsWith(InputWindow());
        f.B.Classification=(p,c)=>new(p,f.B.Windows,[],[new(c.Single().ProcessId,c.Single().Hwnd,"Synthetic identity unavailable")]);
        var failed=await Report();
        Check(failed.GetProperty("added").GetArrayLength()==1 && failed.GetProperty("unresolvedAdded").GetArrayLength()==1 &&
            failed.GetProperty("retainedSystemWindows").GetArrayLength()==0 && Str(failed.GetProperty("unresolvedReasons")[0],"reason")=="Synthetic identity unavailable",
            "Missing verification lost the original new window or reason");
        await Rejected(Retry,503);
        foreach(var invalid in new Func<SystemWindowEvidence,SystemWindowEvidence>[]{
            e=>e with {SessionId=e.SessionId+1},e=>e with {Hwnd=e.Hwnd+1},e=>e with {ProcessId=e.ProcessId+1},
            e=>e with {ProcessStartUtcTicks=0},e=>e with {ImagePath=Path.Combine(f.Dir,"TextInputHost.exe")},
            e=>e with {Signer="Other publisher"},e=>e with {SignatureStatus="Unknown"},e=>e with {WindowClass="OtherClass"}})
        {
            f.B.Classification=(p,c)=>new(p,f.B.Windows,[invalid(Genuine(p,c.Single()))],EvidenceLease:new EvidenceLease(()=>{}));
            await Rejected(Retry,503);
        }
        var invoked=f.B.Classifications;
        foreach(var rejected in new[]{InputWindow(foreground:true),InputWindow(name:"Renamed"),InputWindow(cls:"OtherWindow")})
        {
            f.B.Windows=WindowsWith(rejected); await Rejected(Retry,503);
        }
        Check(f.B.Classifications==invoked,"Foreground or title-only match entered privileged classification");
        f.B.Windows=WindowsWith(InputWindow(),InputWindow(pid:79,hwnd:79,name:"UserApplication"));
        f.B.Classification=(p,c)=>new(p,f.B.Windows,[Genuine(p,c.Single())],EvidenceLease:new EvidenceLease(()=>{}));
        var mixed=await Report();
        Check(mixed.GetProperty("added").GetArrayLength()==2 && mixed.GetProperty("unresolvedAdded").GetArrayLength()==1 &&
            mixed.GetProperty("retainedSystemWindows").GetArrayLength()==1,"Mixed raw and unresolved lists not preserved");
        await Rejected(Retry,503);
        f.B.Windows=WindowsWith(InputWindow());
        f.B.Classification=(p,c)=>new(p,WindowsWith(InputWindow(foreground:true)),[Genuine(p,c.Single())],EvidenceLease:new EvidenceLease(()=>{}));
        await Rejected(Retry,503);
        f.B.Classification=(p,c)=>new(p,WindowsWith(),[],EvidenceLease:new EvidenceLease(()=>{}));
        await Rejected(Retry,503);
        f.B.Classification=(p,c)=>new(p,f.B.Windows,[Genuine(p,c.Single())]);
        await Rejected(Retry,503);
        int released=0;bool committedAtRelease=false;
        f.B.Classification=(p,c)=>new(p,f.B.Windows,[Genuine(p,c.Single())],EvidenceLease:new EvidenceLease(()=>{
            released++;committedAtRelease=JsonNode.Parse(File.ReadAllBytes(path))!["tasks"]![id]!["status"]!.GetValue<string>()=="ended";}));
        var original=File.ReadAllBytes(path);var good=await Report();
        Check(good.GetProperty("retainedSystemWindows").GetArrayLength()==1 && good.GetProperty("added").GetArrayLength()==1 &&
            good.GetProperty("unresolvedAdded").GetArrayLength()==0 && released==1 && !committedAtRelease && original.SequenceEqual(File.ReadAllBytes(path)),
            "Read-only evidence changed state or raw added list");
        int inputs=f.B.Inputs;
        await Retry();
        var stored=JsonNode.Parse(File.ReadAllBytes(path))!["tasks"]![id]!;
        Check(Str(f.Status(t),"status")=="ended" && released==2 && committedAtRelease && f.B.Inputs==inputs &&
            stored["cleanupRetainedSystemWindows"]!.AsArray().Count==1 && stored["baselineWindows"]!.ToJsonString()==baseline,
            "Proof was released before durable commit, baseline changed, or input was sent");
    }
    static async Task SystemWindowOwnedApplication()
    {
        using var f=new WFixture();var (id,t)=await PendingWindowCleanup(f);
        f.P.Dispose();string path=Path.Combine(f.Dir,"pool.json");
        var node=JsonNode.Parse(File.ReadAllBytes(path))!;var task=node["tasks"]![id]!;
        task["apps"]=JsonSerializer.SerializeToNode(new[]{new OwnedApp(31,DateTime.UtcNow.Ticks,2)},DeskJson.Options);
        // Reproduce a legacy v6 task in a private fixture. A registered PID always stays protected.
        task.AsObject().Remove("assignedController");
        File.WriteAllText(path,node.ToJsonString());f.P=f.Load();await f.P.RefreshAsync();
        f.B.Windows=WindowsWith(InputWindow());
        f.B.Classification=(_,_)=>throw new Exception("Task-owned application was sent for exclusion");
        var gen=Gen(f.Status(t));var report=await f.P.CleanupReportAsync("s1",id,gen);
        Check(report.GetProperty("historicalControllerEvidenceUnavailable").GetBoolean() && report.GetProperty("unresolvedAdded").GetArrayLength()==1 &&
            report.GetProperty("retainedSystemWindows").GetArrayLength()==0 && f.B.Classifications==0,"Task-owned PID was exempted");
        await Rejected(()=>f.P.RetryCleanAsync("s1",id,gen),503);
    }
}
