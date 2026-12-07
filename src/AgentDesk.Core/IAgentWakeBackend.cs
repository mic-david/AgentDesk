namespace AgentDesk.Core;

public interface IAgentWakeBackend
{
    Task<BackendInfo> VerifyReadyAsync(SeatConfig seat,string expectedIdentity);
    Task<BackendInfo> AwaitUnlockAsync(SeatConfig seat,string expectedIdentity,CancellationToken stop);
}
