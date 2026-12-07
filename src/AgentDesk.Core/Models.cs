using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentDesk.Core;

public record SeatConfig(string Id, string Url);
public record BackendInfo(string Identity, int SessionId, int Width, int Height, string[] Capabilities,
    string? TaskWakeAttemptId=null,int? ControllerPid=null,int? AgentPid=null,long? AgentStartUtcTicks=null,string? ControllerInstance=null);
public record ControllerStamp(int Pid,string? Instance,string? WakeAttemptId)
{
    public static ControllerStamp? From(BackendInfo? b) =>
        b?.ControllerPid is >0 && (b.ControllerInstance!=null || b.TaskWakeAttemptId!=null)
            ?new(b.ControllerPid.Value,b.ControllerInstance,b.TaskWakeAttemptId):null;
}
public record WakeReceipt(string SeatId,string AttemptId,int SessionId,int ControllerPid,int AgentPid,long AgentStartUtcTicks)
{
    internal bool Valid(string seat)=>SeatId==seat && Guid.TryParseExact(AttemptId,"N",out var id) && id.ToString("N")==AttemptId &&
        SessionId>0 && ControllerPid>0 && AgentPid>0 && AgentPid!=ControllerPid && AgentStartUtcTicks>0 && AgentStartUtcTicks<=DateTimeOffset.MaxValue.Ticks;
    internal bool Matches(BackendInfo peer)=>peer.TaskWakeAttemptId==AttemptId && peer.SessionId==SessionId &&
        peer.ControllerPid==ControllerPid && peer.AgentPid==AgentPid && peer.AgentStartUtcTicks==AgentStartUtcTicks;
}
public record OwnedApp(int Pid, long StartUtcTicks, int SessionId);

public interface INativeLoginBackend
{
    Task OpenLoginAsync(SeatConfig seat,string expectedIdentity);
    Task<BackendInfo> ReturnLoginAsync(SeatConfig seat,string expectedIdentity);
}

public interface ISeatBackend
{
    Task<BackendInfo> ProbeAsync(SeatConfig seat);
    Task<JsonElement> CallAsync(SeatConfig seat, string expectedIdentity, string action, JsonElement args);
    Task ReleaseAsync(SeatConfig seat, string expectedIdentity);
    Task CleanupAsync(SeatConfig seat, string expectedIdentity, string taskId, IReadOnlyList<OwnedApp> apps);
}

public class DeskException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public record AcquireRequest(string ClientId, string AgentName, string Title, string[]? Capabilities = null, string? RequestId = null);
public record DeskEvent(DateTimeOffset At,string Message);
public class PoolSettings
{
    public const int DefaultMaxSeats = 2;
    public int MaxSeats { get; set; } = DefaultMaxSeats;
    public bool AllocationPaused { get; set; }
    public bool Panic { get; set; }
}

public class DeskTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ClientId { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string Title { get; set; } = "";
    public string[] Capabilities { get; set; } = [];
    public string TokenHash { get; set; } = "";
    public string? RequestHash { get; set; }
    public string Status { get; set; } = "queued";
    public string? SeatId { get; set; }
    public string? LastSeatId { get; set; }
    public string? SeatIdentity { get; set; }
    public ControllerStamp? AssignedController { get; set; }
    public string? RunId { get; set; }
    public string? ManualPriorStatus { get; set; }
    public long LeaseGeneration { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public bool Disconnected { get; set; }
    public bool Remediating { get; set; }
    public string? Error { get; set; }
    public string? PriorStatus { get; set; }
    public bool PanicPaused { get; set; }
    public string? PendingOutcome { get; set; }
    public string? CheckpointRequestId { get; set; }
    public DateTimeOffset? CheckpointDeadline { get; set; }
    public string? CheckpointRef { get; set; }
    public List<OwnedApp> Apps { get; set; } = [];
    public bool LaunchUnconfirmed { get; set; }
    public string? PendingAction { get; set; }
    // Null is an older state file without proof that this lease never sent input.
    public bool? HasInput { get; set; }
    public bool InputReleaseConfirmed { get; set; }
    public List<string>? BaselineWindows { get; set; }
    public SystemWindowEvidence[]? CleanupRetainedSystemWindows { get; set; }
}

public class SeatRecord
{
    public string Id { get; set; } = "";
    public string? TaskId { get; set; }
    public string? ReservedTaskId { get; set; }
    public string? TaskWakeTaskId { get; set; }
    public string? TaskWakeAttemptId { get; set; }
    public bool TaskWakeAttempted { get; set; }
    public string? TaskWakePhase { get; set; }
    public string? TaskWakeMessage { get; set; }
    public string? TaskWakeIdentity { get; set; }
    public WakeReceipt? TaskWakeReceipt { get; set; }
    public bool TaskWakeCanUnlock { get; set; }
    public bool TaskWakeUnlockRequested { get; set; }
    public bool TaskWakeColdOnly { get; set; }
    public long LeaseGeneration { get; set; }
    public long DisplayGeneration { get; set; }
    public bool ShowCursor { get; set; } = true;
    public bool ProtectedPreview { get; set; } = true;
    public int InitialWidth { get; set; }=1280;
    public int InitialHeight { get; set; }=800;
    public bool EnableFrameBufferRedirection { get; set; }
    public string? ManualOwner { get; set; }
    public string? NativeLogin { get; set; }
    public string? NativeLoginOwner { get; set; }
    public string? NativeLoginIdentity { get; set; }
    public ControllerStamp? NativeOperatorController { get; set; }
    public string? NativeLoginMessage { get; set; }
    public string? LastIdentity { get; set; }
    public string? ShutdownStatus { get; set; }
    public string? ShutdownMessage { get; set; }
    public ShutdownTarget? PendingShutdownTarget { get; set; }
    public string? LastClosedIdentityTag { get; set; }
    public int LastSessionId { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? SetupStatus { get; set; }
    public string? SetupMessage { get; set; }
    public bool OperatorSetup { get; set; }
    public bool SetupAttempted { get; set; }
    public string? SetupOwner { get; set; }
    public string? PreviousSetupIdentity { get; set; }
    public string? InterruptedSetupIdentity { get; set; }
    public int? InterruptedSetupSession { get; set; }
    public int? PreviousSetupSession { get; set; }
}

public class PoolState
{
    public int Version { get; set; } = 1;
    public string Secret { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public PoolSettings Settings { get; set; } = new();
    public Dictionary<string, DeskTask> Tasks { get; set; } = [];
    public Dictionary<string, SeatRecord> Seats { get; set; } = [];
    public List<string> Queue { get; set; } = [];
    public List<DeskEvent> Events { get; set; } = [];
}

public static class DeskJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static JsonElement Element(object obj) => JsonSerializer.SerializeToElement(obj, Options);
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static bool Equal(string? a, string? b) => a != null && b != null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
