using System.Text.Json;
using AgentDesk.PagefileTrial;

var command = args.Length == 1 ? args[0].ToLowerInvariant() : args.Length == 0 ? "preview" : "";
TrialResult result;
try
{
    var policy = new WindowsPolicy();
    result = command switch
    {
        "preview" => TrialEngine.Preview(policy, WindowsMetrics.Read),
        "apply" or "restore" => TrialEngine.Run(command, WindowsHost.IsElevated(), WindowsHost.MachineId,
            () => new WindowsTrialStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "AgentDeskPagefileTrial")), policy, WindowsMetrics.Read),
        _ => new(2, "usage", "Commands: preview | apply | restore")
    };
}
catch (InvalidDataException error) { result = new(4, "invalid-state", error.Message); }
catch (ConflictException error) { result = new(5, "external-change", error.Message); }
catch (Exception error) when (TrialEngine.Recoverable(error)) { result = new(6, "operation-incomplete", error.Message); }
static decimal? Gibibytes(ulong? bytes) => bytes.HasValue ? Math.Round((decimal)bytes.Value / PagefilePlans.GiB, 2) : null;
var measured = result.Observed;
var projected = result.Projection;
Console.WriteLine(JsonSerializer.Serialize(new
{
    result.Status, result.ExitCode, key = @"HKLM64\" + WindowsPolicy.Subkey, valueName = WindowsPolicy.ValueName,
    trialTarget = PagefilePlans.Target, result.Current,
    summaryGiB = measured == null ? null : new {
        measuredCommit = Gibibytes(measured.CommitBytes), measuredCommitLimit = Gibibytes(measured.CommitLimitBytes),
        measuredDiskFree = Gibibytes(measured.DiskFreeBytes),
        projectedDiskFreeAtInitial = Gibibytes(projected?.AtInitialSize?.RemainingDiskBytes),
        projectedDiskFreeAtMaximum = Gibibytes(projected?.AtMaximumSize?.RemainingDiskBytes),
        projectedCommitLimitAtInitial = Gibibytes(projected?.AtInitialSize?.PredictedCommitLimitBytes),
        projectedCommitLimitAtMaximum = Gibibytes(projected?.AtMaximumSize?.PredictedCommitLimitBytes)
    }, result.Observed, result.Projection, result.Detail
}, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
return result.ExitCode;
