using System.Text.Json;

namespace AgentDesk.Core;

public record SystemWindowCandidate(int ProcessId,long Hwnd);
public record SystemWindowEvidence(int ProcessId,int SessionId,long Hwnd,long ProcessStartUtcTicks,string ImagePath,
    string SignatureStatus,string Signer,string WindowClass);
public record SystemWindowRejection(int ProcessId,long Hwnd,string Reason);
public sealed record SystemWindowCheck(BackendInfo Peer,JsonElement Windows,SystemWindowEvidence[] Verified,
    SystemWindowRejection[]? Rejected=null,IDisposable? EvidenceLease=null):IDisposable
{
    private IDisposable? lease=EvidenceLease;
    public void Dispose()=>Interlocked.Exchange(ref lease,null)?.Dispose();
}
public interface ISystemWindowClassifier
{
    Task<SystemWindowCheck> CheckSystemWindowsAsync(SeatConfig config,string expectedIdentity,BackendInfo expectedController,
        IReadOnlyList<SystemWindowCandidate> candidates);
}
