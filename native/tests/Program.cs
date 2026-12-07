using AiDesktopSeat.Core;
using AiDesktopSeat;
using System.Diagnostics;
using System.Text.Json;
if (args.SequenceEqual(new[] { "--offline-rdp-profile-check" }))
{
    OfflineRdpProfileCheck.Run();
    return;
}
if (args.Length==3 && args[0]=="--pipe-probe")
{
    DetachedLaunchChecks.Spawn(args[1],args[2]);
    return;
}
if (args.Length == 2 && args[0] == "--test-sleeper")
{
    using var stop = EventWaitHandle.OpenExisting(args[1]);
    stop.WaitOne(15000);
    return;
}
int count=0;
void Check(bool ok,string name){if(!ok)throw new Exception(name);count++;Console.WriteLine("PASS "+name);}
OperatorAttemptChecks.Run(Check);
SeatLaunchChecks.Run(Check);
await SeatShutdownChecks.Run(Check);
TaskWakeChecks.Run(Check);
DesktopReadinessChecks.Run(Check);
await OrphanRecoveryChecks.Run(Check);
await PortableRecoveryChecks.Run(Check);
InteractiveAgentStartChecks.Run(Check);
await DetachedLaunchChecks.Run(Check);
var old=new HashSet<int>{0,1,2};
Check(!NativeWts.IsNewIndependentSession(1,1,old),"parent desktop rejected");
Check(!NativeWts.IsNewIndependentSession(2,1,old),"pre-existing child cannot become a new ordinary seat");
Check(!NativeWts.IsNewIndependentSession(0,1,old),"service session rejected");
Check(NativeWts.IsNewIndependentSession(3,1,old),"new independent session accepted");
Check(NativeWts.IsOnlyNewIndependentSession(3,1,old,new HashSet<int>{0,1,2,3}),"fresh session proof accepts exactly one new session");
Check(!NativeWts.IsOnlyNewIndependentSession(3,1,old,new HashSet<int>{0,1,2,3,4}),"ambiguous concurrent sign-ins are fenced");
Check(!NativeWts.IsOnlyNewIndependentSession(3,1,old,old),"disappeared candidate is fenced");
Check(AgentStartup.InspectNewSession(1,[],_=>true)==("existing-session",null),"a reconnected prior desktop never becomes a new worker");
Check(AgentStartup.InspectNewSession(1,[1],_=>true).Candidate==null &&
    AgentStartup.InspectNewSession(1,[2,3],_=>true).Candidate==null,"parent and ambiguous sessions cannot obtain human controls");
Check(AgentStartup.InspectNewSession(1,[5],_=>false).Candidate==null &&
    AgentStartup.InspectNewSession(1,[5],n=>n==5).Candidate==5,"new-session evidence requires a same-account RDP lookup");
const string nonce="0123456789ABCDEF0123456789ABCDEF";
Check(RdpSessionProof.Matches("A123456",nonce,"A123456",nonce) &&
    RdpSessionProof.Matches("A123456",nonce,"A123456",System.Text.Encoding.Unicode.GetString(System.Text.Encoding.ASCII.GetBytes(nonce))) &&
    !RdpSessionProof.Matches("A123456",nonce,"A123457",nonce) && !RdpSessionProof.Matches("A123456",nonce,"A123456","stale"),
    "only this ActiveX channel and the exact current challenge can enable human controls");
var firstProof=new RdpSessionProof();
string? firstResponse=null;
await firstProof.VerifyAsync(5,(session,channel,bytes,reply)=>{
    firstResponse=System.Text.Encoding.ASCII.GetString(bytes);
    firstProof.Receive(channel,firstResponse);
    Check(session==5 && reply.IsCompletedSuccessfully,"the exact channel round trip verifies its original generation");
});
bool proofRepeated=false;
try { await firstProof.VerifyAsync(6,(_,_,_,_)=>throw new Exception("second proof sent")); }
catch(InvalidOperationException) { proofRepeated=true; }
Check(proofRepeated,"an acknowledged challenge cannot be reused for another session");
var nextProof=new RdpSessionProof();
bool lateProofRejected=false;
try
{
    await nextProof.VerifyAsync(6,(_,channel,_,reply)=>{
        nextProof.Receive(channel,firstResponse!);
        firstProof.Receive(channel,firstResponse!);
        Check(!reply.IsCompleted,"an earlier OCX response cannot verify a replacement connection");
        nextProof.Invalidate();
        Check(reply.IsCanceled,"disconnect invalidates an in-flight challenge");
    });
}
catch(IOException) { lateProofRejected=true; }
Check(lateProofRejected,"disconnected RDP proof stays rejected after its worker returns");
var earlierBoot = DateTimeOffset.UtcNow.AddDays(-3);
var prepared = earlierBoot.AddHours(1);
foreach (DateTimeOffset? failed in new DateTimeOffset?[] { null, earlierBoot, prepared, DateTimeOffset.UtcNow.AddDays(1) })
{
    bool rejected = false;
    try { OperatorRecovery.RequireLaterBoot(failed, earlierBoot, prepared); } catch (InvalidOperationException) { rejected = true; }
    Check(rejected, "unverified boot chronology rejected");
}
OperatorRecovery.RequireLaterBoot(prepared.AddHours(1), earlierBoot, prepared);
Check(true, "subsequent verified boot accepted");
Check(OperatorRecovery.Parse(["--ensure-seat","1"],1) == null, "automatic provisioning cannot request operator recovery");
var recovery = OperatorRecovery.Parse(["--interactive-recovery","--previous-session","2","--previous-agent-pid","9","--previous-agent-started","2026-01-02T00:00:00Z"],1);
Check(recovery?.Session == 2 && recovery.Pid == 9, "explicit recovery preserves previous session and process claim");
bool invalidRecovery = false;
try { OperatorRecovery.Parse(["--interactive-recovery","--previous-session","1","--previous-agent-pid","9","--previous-agent-started","2026-01-02T00:00:00Z"],1); }
catch (ArgumentException) { invalidRecovery = true; }
Check(invalidRecovery, "parent desktop rejected in recovery claim");
Check(!NativeWts.CanStartAgent(3,3,true),"agent refused in main RDP session");
Check(!NativeWts.CanStartAgent(0,1,true),"agent refused in service session");
Check(!NativeWts.CanStartAgent(2,0,true),"missing parent refused");
Check(!NativeWts.CanStartAgent(2,1,false),"ordinary non-remote desktop refused");
Check(NativeWts.CanStartAgent(2,1,true),"remote child agent permitted");
SeatConstants.ConfigureSeat("seat-01");string p1=SeatConstants.GetPipeName(),b1=SeatConstants.BootstrapRunValueName;
SeatConstants.ConfigureSeat("seat-02");Check(p1!=SeatConstants.GetPipeName(),"same-account pipe names isolated per seat");Check(b1!=SeatConstants.BootstrapRunValueName,"bootstrap values isolated per seat");
foreach(string bad in new[]{"..\\other","",new string('x',33)}){bool denied=false;try{SeatConstants.ConfigureSeat(bad);}catch(ArgumentException){denied=true;}Check(denied,"unsafe seat name refused");}
int parent=Process.GetCurrentProcess().SessionId;var client=new AgentClient();
AgentHelloInfo Identity(int session) => new() { SessionId = session, StartedAtUtc = DateTimeOffset.UnixEpoch, ProcessId = 1 };
bool parentDenied=false;try{client.PinSession(Identity(parent));}catch(InvalidOperationException){parentDenied=true;}Check(parentDenied,"client cannot pin parent session");
client.PinSession(Identity(parent+1));bool rebindDenied=false;try{client.PinSession(Identity(parent+2));}catch(InvalidOperationException){rebindDenied=true;}Check(rebindDenied,"client cannot rebind a pinned seat");
var replacement = Identity(parent+1);
replacement.StartedAtUtc = DateTimeOffset.UtcNow;
bool restartDenied = false;
try { client.PinSession(replacement); } catch (InvalidOperationException) { restartDenied = true; }
Check(restartDenied,"client cannot silently replace an agent in the same session");
Console.WriteLine($"{count} routing and bootstrap checks passed.");
var options=new ConnectionOptions();options.Validate(0,2);Check(true,"interactive loopback login permitted with required TLS");
foreach(var bad in new[]{new ConnectionOptions{Server="192.0.2.1"},new ConnectionOptions{Port=0}}){bool rejected=false;try{bad.Validate(0,2);}catch(InvalidOperationException){rejected=true;}Check(rejected,"unsafe connection setting refused");}
foreach(var auth in new[]{(nla:1,layer:2),(nla:0,layer:0)}){bool rejected=false;try{options.Validate(auth.nla,auth.layer);}catch(InvalidOperationException){rejected=true;}Check(rejected,"server authentication/security requirements preserved");}
new RdpComHelper().ValidateCredentialContract();Check(true,"installed mstscax credential property vtable contract verified");
new RdpComHelper().ValidateDisplayContract();Check(true,"installed mstscax dynamic-resolution method contract verified");
Check(new[] {"/status","/seat/login","/seat/viewonly","/seat/hide"}.All(SeatConstants.IsLoginManagementPath),
    "reserved native sign-in permits only management operations needed to return");
Check(new[]{"/seat/operator","/seat/operator-hide","/seat/readiness"}.All(SeatConstants.IsLoginManagementPath),
    "the pinned operator window permits reactivation, readiness verification and explicit return");
Check(new[] {"/screenshot","/windows","/keyboard/type","/mouse/move","/app/launch","/seat/connect","/seat/logoff"}
    .All(path => !SeatConstants.IsLoginManagementPath(path)), "native sign-in excludes capture, automation and lifecycle changes");
if (args.SequenceEqual(new[] { "--launch-checks-only" }))
{
    Console.WriteLine($"Total {count} launch, isolation and bootstrap checks passed.");
    return;
}
var registry = new TaskProcesses();
string executable = Environment.ProcessPath!;
string sleeper = string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)
    ? $"\"{System.Reflection.Assembly.GetExecutingAssembly().Location}\" --test-sleeper"
    : "--test-sleeper";
string prefix = @"Local\AgentDesk_Tests_" + Guid.NewGuid().ToString("N");
using var finishFirst = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "_1");
using var finishSecond = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "_2");
int Launch(string owner, string signal) => JsonSerializer.SerializeToElement(registry.Launch(owner, executable, sleeper + " " + signal, null)).GetProperty("pid").GetInt32();
int first = Launch("task-a.run-1", prefix + "_1");
using var firstHandle = Process.GetProcessById(first);
try
{
    int second = Launch("task-b.run-1", prefix + "_2");
    using var secondHandle = Process.GetProcessById(second);
    try
    {
        bool attention = false;
        try { registry.Cleanup("task-a.run-1"); } catch (InvalidOperationException) { attention = true; }
        Check(attention && !firstHandle.HasExited, "headless process is preserved when graceful close is unavailable");
        Check(!secondHandle.HasExited, "unrelated task process survives cleanup");
        finishFirst.Set();
        Check(firstHandle.WaitForExit(3000), "task app exits on its own completion signal");
        var result = JsonSerializer.SerializeToElement(registry.Cleanup("task-a.run-1"), SeatConstants.JsonOptions);
        Check(result.GetProperty("alreadyExited")[0].GetInt32() == first, "cleanup verifies process exit and reports owned PID");
        var repeated = JsonSerializer.SerializeToElement(registry.Cleanup("task-a.run-1"), SeatConstants.JsonOptions);
        Check(repeated.GetRawText() == result.GetRawText(), "cleanup retry returns its prior receipt");
        bool lateLaunchDenied = false;
        try { Launch("task-a.run-1",prefix + "_1"); } catch (InvalidOperationException) { lateLaunchDenied = true; }
        Check(lateLaunchDenied, "delayed launch after cleanup rejected");
        int resumed = Launch("task-a.run-2", prefix + "_1");
        using var resumedHandle = Process.GetProcessById(resumed);
        Check(resumedHandle.WaitForExit(3000), "checkpointed logical task can launch under a new assignment");
        registry.Cleanup("task-a.run-2");
    }
    finally { finishSecond.Set(); secondHandle.WaitForExit(3000); registry.Cleanup("task-b.run-1"); }
}
finally { finishFirst.Set(); firstHandle.WaitForExit(3000); registry.Cleanup("task-a.run-1"); }
Console.WriteLine($"Total {count} checks passed.");
