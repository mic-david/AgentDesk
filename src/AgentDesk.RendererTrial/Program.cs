using System.Text.Json;
using AgentDesk.RendererTrial;

var command = args.Length == 1 ? args[0].ToLowerInvariant() : args.Length == 0 ? "preview" : "";
TrialResult result;
try
{
    var policy = new WindowsPolicy();
    result = command switch
    {
        "preview" => TrialEngine.Preview(policy),
        "apply" or "restore" => TrialEngine.Run(command, WindowsHost.IsElevated(), WindowsHost.MachineId,
            () => new WindowsTrialStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "AgentDeskRendererTrial")), policy),
        _ => new(2, "usage", "Commands: preview | apply | restore")
    };
}
catch (InvalidDataException error) { result = new(4, "invalid-state", error.Message); }
catch (PolicyConflictException error) { result = new(5, "external-change", error.Message); }
catch (Exception error) when (TrialEngine.Recoverable(error)) { result = new(6, "operation-incomplete", error.Message); }
Console.WriteLine(JsonSerializer.Serialize(new
{
    result.Status, result.ExitCode, key = @"HKLM64\" + WindowsPolicy.Subkey, valueName = WindowsPolicy.Name,
    trialTarget = PolicyValue.Software, result.Current, result.Detail
}, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
return result.ExitCode;
