using System.Text.Json;

namespace AgentDesk.Core;

public record CleanupWindowRead(BackendInfo Peer, JsonElement Windows);

public interface ICleanupReportBackend
{
    Task<CleanupWindowRead> ReadCleanupWindowsAsync(SeatConfig config, string expectedIdentity, BackendInfo expectedController);
}
