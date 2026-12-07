namespace AgentDesk.Core;

public interface INativeOperatorBackend : INativeLoginBackend
{
    Task<ControllerStamp> IdentifyReservedOperatorAsync(SeatConfig seat, string identity);
    Task ReleaseOperatorInputAsync(SeatConfig seat, string identity, ControllerStamp controller);
    Task OpenOperatorAsync(SeatConfig seat, string identity, ControllerStamp controller);
    Task<bool> OperatorClosedAsync(SeatConfig seat, string identity, ControllerStamp controller);
    Task<BackendInfo> ReturnOperatorAsync(SeatConfig seat, string identity, ControllerStamp controller, bool onlyIfClosed);
}
