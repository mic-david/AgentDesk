using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentDesk.Core;

namespace AgentDesk.Broker;

// Only the window source differs from the shipping HTTP service. There is no native adapter or
// controller connection in this test assembly. Launch using tests/broker_http.py in its temp pool.
internal sealed class ControllerBackend : ISeatBackend, ICleanupReportBackend, ISystemWindowClassifier
{
    [ModuleInitializer]
    internal static void RequirePrivateFixture()
    {
        var argv=Environment.GetCommandLineArgs();
        int pos=Array.IndexOf(argv,"--state");
        if (pos<0 || pos+1>=argv.Length || !argv.Contains("--no-provision") || !argv.Contains("--port") || !argv.Contains("--seats"))
            throw new InvalidOperationException("Run the isolated HTTP regression with broker_http.py.");
        var path=new DirectoryInfo(Path.GetFullPath(argv[pos+1]));
        var parent=path.Parent;
        if (path.Name is not ("state" or "other-state") || parent==null || !parent.Name.StartsWith("agentdesk-http-",StringComparison.Ordinal) ||
            !string.Equals(parent.Parent?.FullName,Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Expected a temporary HTTP fixture directory.");
    }

    public ControllerBackend(string receipts) { }
    private int pinned;
    private sealed class SyntheticEvidenceLease(ControllerBackend backend) : IDisposable
    {
        public void Dispose()=>Interlocked.Exchange(ref backend.pinned,0);
    }
    static readonly BackendInfo Peer=new("isolated-cleanup-incarnation",888888,800,600,["window_list"],
        ControllerPid:424240,AgentPid:424241,AgentStartUtcTicks:600000000000000000,ControllerInstance:"isolated-controller");
    public Task<BackendInfo> ProbeAsync(SeatConfig seat)=>seat.Id=="offline-2" ? Task.FromResult(Peer) : throw new IOException("Fixture offline.");
    static JsonElement Windows()=>DeskJson.Element(new object[]{
        new {processId=424242,hwnd=9090L,title="existing mock window"},
        new {processId=424243,hwnd=9100L,title="new synthetic document"},
        new {processId=424244,hwnd=9110L,title="synthetic input host",processName="TextInputHost",
            className="Windows.UI.Core.CoreWindow",isForeground=false}});
    public Task<CleanupWindowRead> ReadCleanupWindowsAsync(SeatConfig seat,string identity,BackendInfo expected)
    {
        if (seat.Id!="offline-2" || identity!=Peer.Identity || expected!=Peer)
            throw new InvalidOperationException("Unexpected controller in cleanup fixture.");
        return Task.FromResult(new CleanupWindowRead(Peer,Windows()));
    }
    public Task<SystemWindowCheck> CheckSystemWindowsAsync(SeatConfig seat,string identity,BackendInfo expected,
        IReadOnlyList<SystemWindowCandidate> candidates)
    {
        if(seat.Id!="offline-2" || identity!=Peer.Identity || expected!=Peer || !candidates.SequenceEqual([new SystemWindowCandidate(424244,9110)]))
            throw new InvalidOperationException("Unexpected window candidate in cleanup fixture.");
        string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"SystemApps",
            "MicrosoftWindows.Client.CBS_cw5n1h2txyewy","TextInputHost.exe");
        var evidence=new SystemWindowEvidence(424244,Peer.SessionId,9110L,600000000000001000,path,
            "Valid","Microsoft Windows","Windows.UI.Core.CoreWindow");
        if(Interlocked.Exchange(ref pinned,1)!=0) throw new InvalidOperationException("Previous synthetic check retained its evidence.");
        return Task.FromResult(new SystemWindowCheck(Peer,Windows(),[evidence],EvidenceLease:new SyntheticEvidenceLease(this)));
    }

    public Task<JsonElement> CallAsync(SeatConfig s,string identity,string action,JsonElement args)=>throw new InvalidOperationException("No input in this fixture.");
    public Task ReleaseAsync(SeatConfig s,string identity)=>throw new InvalidOperationException("No release is needed for a read-only report.");
    public Task CleanupAsync(SeatConfig s,string identity,string taskId,IReadOnlyList<OwnedApp> apps)=>throw new InvalidOperationException("No cleanup in this fixture.");
}
