using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AiDesktopSeat;

internal sealed record OperatorAttemptClaim(string Seat, string Owner, long Generation, string PreviousIdentity)
{
    internal static OperatorAttemptClaim Parse(string seat,string[] args)
    {
        string? owner=SeatLaunchOptions.Option(args,"--operator-owner-hash");
        string? generation=SeatLaunchOptions.Option(args,"--operator-generation");
        string? previous=SeatLaunchOptions.Option(args,"--operator-previous-identity");
        if(owner is not {Length:64} || !owner.All(Uri.IsHexDigit) ||
            !long.TryParse(generation,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out long value) || value<=0 || previous==null)
            throw new ArgumentException("operator_attempt_expired: 缺少本次接管预约，已保留现有桌面。");
        return new(seat,owner,value,previous);
    }
    internal void AddArguments(ProcessStartInfo start)
    {
        foreach(var value in new[]{"--operator-owner-hash",Owner,"--operator-generation",Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--operator-previous-identity",PreviousIdentity}) start.ArgumentList.Add(value);
    }
    internal static bool TargetUnclaimed(JsonElement state, string seat, int session)
    {
        foreach (var entry in state.GetProperty("seats").EnumerateObject())
        {
            if (entry.Name == seat) continue;
            var row=entry.Value;
            if (!row.TryGetProperty("lastSessionId",out var id) || id.ValueKind!=JsonValueKind.Number || !id.TryGetInt32(out int target) || target!=session) continue;
            foreach (var key in new[] { "taskId", "reservedTaskId", "nativeLogin", "manualOwner", "taskWakeTaskId", "shutdownStatus" })
                if(row.TryGetProperty(key,out var value) && value.ValueKind!=JsonValueKind.Null) return false;
            foreach(var key in new[] { "operatorSetup", "inputReleasePending", "wakeCancellationPending", "remediating" })
                if(row.TryGetProperty(key,out var active) && active.ValueKind==JsonValueKind.True) return false;
        }
        return true;
    }
    internal static OperatorAttemptClaim Read(JsonElement state, string seat)
    {
        static bool Empty(JsonElement row, string key) => !row.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null;
        var row = state.GetProperty("seats").GetProperty(seat);
        string? status = row.GetProperty("setupStatus").GetString();
        string? owner = row.GetProperty("setupOwner").GetString();
        if (!row.GetProperty("operatorSetup").GetBoolean() || status is not ("starting" or "waiting_setup") ||
            string.IsNullOrWhiteSpace(owner) || !Empty(row, "taskId") || !Empty(row, "reservedTaskId") ||
            !Empty(row, "manualOwner") || !Empty(row, "nativeLogin") || !Empty(row, "nativeLoginOwner") ||
            !Empty(row, "taskWakeTaskId") || row.GetProperty("leaseGeneration").GetInt64() <= 0)
            throw new InvalidOperationException("operator_attempt_expired: 工位接管预约已变化。");
        string previous = row.TryGetProperty("previousSetupIdentity", out var identity) && identity.ValueKind == JsonValueKind.String ? identity.GetString()! : "";
        string current = row.TryGetProperty("lastIdentity", out identity) && identity.ValueKind == JsonValueKind.String ? identity.GetString()! : "";
        if (previous != current || state.GetProperty("tasks").EnumerateObject().Any(item =>
            item.Value.TryGetProperty("seatId", out var assigned) && assigned.ValueKind == JsonValueKind.String && assigned.GetString() == seat &&
            item.Value.GetProperty("status").GetString() is not ("completed" or "ended")))
            throw new InvalidOperationException("operator_attempt_expired: 该工位已有其他操作。");
        return new(seat, owner!, row.GetProperty("leaseGeneration").GetInt64(), previous);
    }
}

internal sealed class OperatorAttemptLease : IDisposable
{
    private readonly SafeProcessHandle broker;
    private readonly OperatorAttemptClaim claim;
    private OperatorAttemptLease(SafeProcessHandle broker, OperatorAttemptClaim claim) { this.broker = broker; this.claim = claim; }
    private static OperatorAttemptClaim Read(string seat)
    {
        using var input = new FileStream(OrphanRecovery.PoolPath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = JsonDocument.Parse(input);
        return OperatorAttemptClaim.Read(document.RootElement, seat);
    }
    internal static OperatorAttemptLease Open(string seat,OperatorAttemptClaim expected,bool viaHelper=true)
    {
        using var account = WindowsIdentity.GetCurrent();
        var broker = OrphanRecovery.PinBroker(Process.GetCurrentProcess().SessionId, account.User?.Value ?? "", viaHelper);
        try
        {
            OrphanRecovery.CheckBrokerRegistration(broker);
            if(Read(seat)!=expected) throw new InvalidOperationException("operator_attempt_expired: 本次接管预约已被替换。");
            return new(broker, expected);
        }
        catch { broker.Dispose(); throw; }
    }
    internal void Verify()
    {
        OrphanRecovery.CheckBrokerRegistration(broker);
        if (Read(claim.Seat) != claim) throw new InvalidOperationException("operator_attempt_expired: 工位接管预约已撤回或换人。");
    }
    internal void VerifyTarget(int session)
    {
        Verify();
        using var input = new FileStream(OrphanRecovery.PoolPath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = JsonDocument.Parse(input);
        if (OperatorAttemptClaim.Read(document.RootElement,claim.Seat)!=claim ||
            !OperatorAttemptClaim.TargetUnclaimed(document.RootElement,claim.Seat,session))
            throw new InvalidOperationException("operator_attempt_expired: 该 Windows 会话已有其他工位操作。");
    }
    public void Dispose() => broker.Dispose();
}
