using System.Text.Json;
using AgentDesk.Broker;
using AgentDesk.Core;

internal static class SystemWindowTests
{
    internal static async Task Run(SeatConfig seat,TestController model,string receipts,string tokens)
    {
        const int p=401;
        const long h=702;
        var candidate=new SystemWindowCandidate(p,h);
        model.ControllerPid=800;
        model.ControllerInstance=Guid.NewGuid().ToString("N");
        model.TaskWakeAttemptId=Guid.NewGuid().ToString("N");
        const string wc=ControllerBackend.TextInputWindowClass;
        var proof=new SystemWindowEvidence(p,model.ChildSession,h,123456789L,@"C:\fixture\TextInputHost.exe","Valid","Microsoft Windows",wc);
        Func<int,SystemWindowEvidence?> verify=_=>proof;
        StubVerifier? last=null;
        List<(int Pid,int Session,long Hwnd)> calls=[];
        var backend=new ControllerBackend(receipts,tokens,()=>last=new StubVerifier((pid,session,hwnd,count)=>{
            calls.Add((pid,session,hwnd)); return verify(count);
        }));
        var stamp=await backend.ProbeAsync(seat);
        object Window(long hwnd=h,int pid=p,string cls=wc,string process="TextInputHost",object? foreground=null) =>
            new {hwnd,processId=pid,className=cls,processName=process,isForeground=foreground ?? false,title="synthetic"};
        JsonElement Rows(params object[] windows)=>DeskJson.Element(windows);
        void Samples(JsonElement first,JsonElement second)
        {
            model.WindowSamples.Clear(); model.ReportRequests.Clear(); calls.Clear();
            model.WindowSamples.Enqueue(first); model.WindowSamples.Enqueue(second);
        }
        Task<SystemWindowCheck> Read(BackendInfo? expected=null)=>backend.CheckSystemWindowsAsync(seat,stamp.Identity,expected??stamp,[candidate]);
        void Check(bool condition,string message) { if(!condition) throw new Exception(message); }
        var good=Rows(Window(process:"tExTiNpUtHoSt"));
        var unknown=Window(hwnd:901,pid:450,cls:"#32770",process:"Editor",foreground:true);
        var untouched=Window(hwnd:902,pid:451);
        Samples(Rows(Window(),untouched),Rows(Window(),untouched,unknown));
        using(var check=await Read())
        {
            Check(check.Verified.SequenceEqual([proof]) && check.Windows.GetArrayLength()==3,"Validated proof or new/unrequested windows were lost.");
            Check(check.Windows[2].GetProperty("processName").GetString()=="Editor","A newly appearing unknown was filtered out.");
            Check(last!=null && !last.Disposed && calls.SequenceEqual([(p,model.ChildSession,h),(p,model.ChildSession,h)]),
                "Verifier did not pin both reads of the requested PID, session and HWND.");
            Check(model.ReportRequests.SequenceEqual(["status","windows","windows","status"]),"Incorrect guarded status/window sequence.");
        }
        Check(last!.Disposed,"Evidence remained pinned after consumption.");

        async Task Rejected(JsonElement first,JsonElement second,int verifies)
        {
            Samples(first,second);
            using var check=await Read();
            Check(check.Verified.Length==0 && check.Rejected is {Length:1} && !string.IsNullOrWhiteSpace(check.Rejected[0].Reason) &&
                calls.Count==verifies && last!.Disposed && check.Windows.GetArrayLength()==second.GetArrayLength(),
                "Unverified system window was accepted, hidden, or pinned.");
        }
        await Rejected(good,Rows(Window(foreground:true)),1);
        await Rejected(Rows(Window(foreground:"false")),good,0);
        await Rejected(Rows(new{processId=p,hwnd=h,className=wc,processName="TextInputHost"}),good,0);
        await Rejected(good,Rows(Window(cls:"Windows.UI.Core.CoreWindow.extra")),1);
        await Rejected(good,Rows(Window(process:"TextInputHost.exe")),1);
        await Rejected(Rows(unknown),good,0);
        foreach(var invalid in new[]{proof with {SessionId=stamp.SessionId+1},proof with {ProcessId=p+1},
            proof with {Hwnd=h+1},proof with {SignatureStatus="Unknown"},proof with {Signer="Other Publisher"}})
        {
            verify=_=>invalid; await Rejected(good,good,1);
        }
        verify=_=>null; await Rejected(good,good,1);
        verify=n=>n==1?proof:proof with {ProcessStartUtcTicks=proof.ProcessStartUtcTicks+1};
        await Rejected(good,good,2);
        verify=_=>proof;

        foreach(var stale in new[]{stamp with {SessionId=stamp.SessionId+1},stamp with {AgentStartUtcTicks=1},
            stamp with {TaskWakeAttemptId=Guid.NewGuid().ToString("N")}})
        {
            Samples(good,good);
            try { using var unexpected=await Read(stale); throw new Exception("Stale controller accepted."); }
            catch(DeskException e) when(e.Code=="backend_identity") { }
            Check(calls.Count==0 && !model.ReportRequests.Contains("windows"),"Stale controller reached classification.");
        }
        Samples(good,good);
        model.AfterReportWindows=()=>model.ControllerInstance=Guid.NewGuid().ToString("N");
        try { using var unexpected=await Read(); throw new Exception("Replaced controller accepted."); }
        catch(DeskException e) when(e.Code=="backend_identity") { }
        Check(last!.Disposed,"Guard failure leaked process pins.");
        model.ControllerPid=null; model.ControllerInstance=null; model.TaskWakeAttemptId=null;
        model.WindowSamples.Clear(); model.ReportRequests.Clear();
        Console.WriteLine("PASS guarded system windows: session, incarnation, PID birth, foreground, signer and candidates; new windows preserved, pins released");
    }

    sealed class StubVerifier(Func<int,int,long,int,SystemWindowEvidence?> verify) : ISystemWindowVerifier
    {
        private int count;
        internal bool Disposed { get; private set; }
        public SystemWindowEvidence? Verify(int pid,int expectedSessionId,long hwnd)
        {
            ObjectDisposedException.ThrowIf(Disposed,this);
            return verify(pid,expectedSessionId,hwnd,++count);
        }
        public string? FailureReason=>"Synthetic process evidence was unavailable.";
        public void Dispose()=>Disposed=true;
    }
}
