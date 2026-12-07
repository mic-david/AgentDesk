using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using AgentDesk.Core;
using AiDesktopSeat.Core;
using Microsoft.Win32.SafeHandles;

namespace AiDesktopSeat;

internal sealed record TaskWake(string Seat, string TaskId, string AttemptId)
{
    internal HashSet<int> VerifiedPeerSessions { get; private init; }=[];
    private const string HelperMode = "--task-wake";
    private const string ControllerMode = "--task-login";
    private static bool IsId(string? value) => Guid.TryParseExact(value,"N",out var guid) && guid.ToString("N")==value;

    internal static TaskWake? Parse(string seat, string[] args, bool controller = false)
    {
        bool Has(string flag) => args.Contains(flag,StringComparer.OrdinalIgnoreCase);
        string mode = controller ? ControllerMode : HelperMode;
        if (!Has(mode))
        {
            if (Has(HelperMode) || Has(ControllerMode) || Has("--wake-task-id") || Has("--wake-attempt-id") || Has("--wake-state-dir"))
                throw new ArgumentException("Invalid task wake command.");
            return null;
        }
        // Positive allowlist. Unlike operator recovery, task wake can only use the packaged canonical pool.
        string[] flags = controller
            ? [ControllerMode,"--pool","--autoconnect","--enable-frame-buffer-redirection"]
            : [HelperMode,"--enable-frame-buffer-redirection"];
        string[] valued = controller
            ? ["--seat","--controller-port","--initial-width","--initial-height","--wake-task-id","--wake-attempt-id","--wake-peer-wts"]
            : ["--ensure-seat","--controller-port","--peer-seats","--initial-width","--initial-height","--wake-task-id","--wake-attempt-id"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i=0;i<args.Length;i++)
        {
            string arg=args[i];
            if (!seen.Add(arg)) throw new ArgumentException("Duplicate task wake option.");
            if (flags.Contains(arg)) continue;
            if (!valued.Contains(arg) || i+1>=args.Length || args[++i].StartsWith("--",StringComparison.Ordinal))
                throw new ArgumentException("Invalid task wake option.");
        }
        string? task=SeatLaunchOptions.Option(args,"--wake-task-id"), attempt=SeatLaunchOptions.Option(args,"--wake-attempt-id");
        if (!SeatAddress.TryNumber(seat,out int number) || !IsId(task) || !IsId(attempt) || !Has("--controller-port") ||
            (controller ? !Has("--pool") || !Has("--autoconnect") || SeatLaunchOptions.Option(args,"--seat")!=seat :
                !Has("--peer-seats") || !SeatLaunchOptions.TryInteger(SeatLaunchOptions.Option(args,"--ensure-seat"),out int requested) || requested!=number))
            throw new ArgumentException("Incomplete task wake reservation.");
        var peers=new HashSet<int>();
        if (controller)
        {
            string peerText=SeatLaunchOptions.Option(args,"--wake-peer-wts") ?? throw new ArgumentException("Missing verified WTS inventory.");
            if (peerText!="none")
                foreach (var part in peerText.Split(','))
                    if (!SeatLaunchOptions.TryInteger(part,out int peer) || peer<=0 || !peers.Add(peer) || peers.Count>=SeatAddress.MaxSeats)
                        throw new ArgumentException("Invalid verified WTS inventory.");
        }
        return new(seat,task!,attempt!){VerifiedPeerSessions=peers};
    }

    internal void AddControllerArguments(ProcessStartInfo info,IReadOnlySet<int> peers)
    {
        foreach (var item in new[] {ControllerMode,"--wake-task-id",TaskId,"--wake-attempt-id",AttemptId,
            "--wake-peer-wts",peers.Count==0?"none":string.Join(",",peers.Order())}) info.ArgumentList.Add(item);
    }

    internal static void RequireKnownSessions(IReadOnlySet<int> observed,IReadOnlySet<int> verified)
    {
        if (!observed.IsSubsetOf(verified))
            throw new InvalidOperationException("existing_session_needs_reconnect: 发现尚未核实的 Windows 会话，任务启动已停止。");
    }

    internal object Receipt(JsonElement first,JsonElement final,int controllerPid,int session)
    {
        var agent=final.GetProperty("agent");
        int pid=agent.GetProperty("processId").GetInt32();
        var started=agent.GetProperty("startedAtUtc").GetDateTimeOffset().ToUniversalTime();
        var firstAgent=first.GetProperty("agent");
        string? instance=final.GetProperty("controllerInstance").GetString();
        if (pid<=0 || session<=0 || controllerPid<=0 || started<=DateTimeOffset.UnixEpoch || started>DateTimeOffset.UtcNow ||
            !Guid.TryParseExact(instance,"N",out _) || first.GetProperty("controllerInstance").GetString()!=instance ||
            first.GetProperty("controllerPid").GetInt32()!=controllerPid || first.GetProperty("taskWakeAttemptId").GetString()!=AttemptId ||
            final.GetProperty("controllerPid").GetInt32()!=controllerPid || final.GetProperty("taskWakeAttemptId").GetString()!=AttemptId ||
            final.GetProperty("seatId").GetString()!=Seat || final.GetProperty("childSessionId").GetInt32()!=session ||
            agent.GetProperty("sessionId").GetInt32()!=session || firstAgent.GetProperty("processId").GetInt32()!=pid ||
            firstAgent.GetProperty("startedAtUtc").GetDateTimeOffset()!=started || final.GetProperty("nativeLoginReserved").GetBoolean() ||
            final.GetProperty("windowVisibleOnScreen").GetBoolean() || !final.GetProperty("viewOnly").GetBoolean())
            throw new InvalidOperationException("seat_identity_mismatch: 任务启动回执无法核实同一控制器、代理和桌面状态。");
        return new { ready=true,reused=false,seatId=final.GetProperty("seatId").GetString(),sessionId=agent.GetProperty("sessionId").GetInt32(),
            taskWakeAttemptId=final.GetProperty("taskWakeAttemptId").GetString(),controllerPid=final.GetProperty("controllerPid").GetInt32(),
            agentPid=pid,agentStartedAtUtc=started,build=final.GetProperty("build").GetString() };
    }

    private static bool Is(JsonElement obj,string key,string? value) =>
        obj.TryGetProperty(key,out var prop) && (value==null ? prop.ValueKind==JsonValueKind.Null : prop.ValueKind==JsonValueKind.String && prop.GetString()==value);
    private static bool IsFalse(JsonElement obj,string key) =>
        obj.TryGetProperty(key,out var prop) && prop.ValueKind==JsonValueKind.False;

    internal bool Matches(JsonElement state)
    {
        var settings=state.GetProperty("settings");
        var seats=state.GetProperty("seats");
        if (!seats.TryGetProperty(Seat,out var row) || !state.GetProperty("tasks").TryGetProperty(TaskId,out var task)) return false;
        return IsFalse(settings,"allocationPaused") && IsFalse(settings,"panic") &&
            Is(row,"id",Seat) && Is(row,"taskId",null) && Is(row,"reservedTaskId",TaskId) &&
            Is(row,"taskWakeTaskId",TaskId) && Is(row,"taskWakeAttemptId",AttemptId) &&
            Is(row,"taskWakePhase","starting") && Is(row,"setupStatus","starting") && IsFalse(row,"operatorSetup") &&
            Is(row,"manualOwner",null) && Is(row,"nativeLogin",null) && Is(row,"nativeLoginOwner",null) &&
            Is(task,"id",TaskId) && Is(task,"status","queued") && IsFalse(task,"disconnected") &&
            state.GetProperty("queue").EnumerateArray().Any(item=>item.GetString()==TaskId);
    }
}

internal sealed class TaskWakeLease : IDisposable
{
    internal TaskWake Claim { get; }
    internal uint BrokerPid { get; }
    private readonly SafeProcessHandle _broker;
    private TaskWakeLease(TaskWake claim,SafeProcessHandle broker) { Claim=claim; _broker=broker; BrokerPid=OrphanRecovery.GetProcessId(broker); }

    internal static TaskWakeLease? Open(TaskWake? claim,bool viaHelper=false)
    {
        if (claim==null) return null;
        int parent=Process.GetCurrentProcess().SessionId;
        using var identity=WindowsIdentity.GetCurrent();
        if (parent<=0 || !Environment.UserInteractive || NativeWts.IsAppContainer() || identity.User?.Value is not string sid)
            throw new InvalidOperationException("interactive_desktop_required: 请从本机主控桌面运行 AgentDesk。");
        var lease=new TaskWakeLease(claim,OrphanRecovery.PinBroker(parent,sid,viaHelper));
        try { lease.Verify(); return lease; }
        catch { lease.Dispose(); throw; }
    }

    internal void Verify()
    {
        OrphanRecovery.CheckBrokerRegistration(_broker);
        using var file=new FileStream(OrphanRecovery.PoolPath(),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var doc=JsonDocument.Parse(file);
        if (!Claim.Matches(doc.RootElement))
            throw new InvalidOperationException("task_wake_expired: 当前任务已取消、暂停或工位预留已变更。");
    }
    public void Dispose() => _broker.Dispose();
}
