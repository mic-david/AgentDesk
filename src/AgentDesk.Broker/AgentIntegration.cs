using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentDesk.Broker;

internal sealed class AgentIntegration
{
    private const string ServerName = "agentdesk";
    private const string StdioArgument = "--stdio";
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private readonly string executable;
    private readonly PromptFile prompt;
    private readonly ConfigFile[] configurations;

    internal AgentIntegration(string executable, string bootstrapFile, int port)
    {
        this.executable = Path.GetFullPath(executable);
        var env = new Dictionary<string, string>
        {
            ["AGENTDESK_BROKER_URL"] = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture),
            ["AGENTDESK_BOOTSTRAP_FILE"] = bootstrapFile
        };
        string runtime = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".runtime"));
        if (File.Exists(Path.Combine(runtime, "dotnet.exe")) &&
            Directory.Exists(Path.Combine(runtime, "host", "fxr")) &&
            Directory.Exists(Path.Combine(runtime, "shared", "Microsoft.NETCore.App")))
        {
            env["DOTNET_ROOT_X64"] = runtime;
            env["DOTNET_ROOT"] = runtime;
        }
        var stdio = new { command = this.executable, args = new[] { StdioArgument }, env };
        var vscode = new { type = "stdio", stdio.command, stdio.args, stdio.env };
        configurations =
        [
            new("claude", "Claude Desktop", "claude_desktop_config.json", "JSON",
                SerializeJson(new { mcpServers = new Dictionary<string, object> { [ServerName] = stdio } })),
            new("codex", "Codex", "config.toml", "TOML", SerializeToml(this.executable, env)),
            new("vscode", "VS Code", "mcp.json", "JSON",
                SerializeJson(new { servers = new Dictionary<string, object> { [ServerName] = vscode } })),
            new("stdio", "通用 stdio", "agentdesk-stdio.json", "JSON", SerializeJson(stdio))
        ];

        using var source = typeof(AgentIntegration).Assembly.GetManifestResourceStream("AgentDesk.AgentPrompt.zh-CN.txt")
            ?? throw new InvalidOperationException("The AgentDesk agent prompt resource is missing.");
        using var reader = new StreamReader(source, Encoding.UTF8);
        prompt = new("agentdesk-agent-prompt.zh-CN.txt", reader.ReadToEnd());
    }

    internal object Export() => new { mcpAvailable = File.Exists(executable), prompt, configurations };

    private static string SerializeJson(object value) => JsonSerializer.Serialize(value, ConfigJson) + "\n";

    private static string SerializeToml(string executable, Dictionary<string, string> env)
    {
        var config = new StringBuilder()
            .Append("[mcp_servers.").Append(ServerName).Append("]\n")
            .Append("command = ").Append(TomlString(executable)).Append('\n')
            .Append("args = [").Append(TomlString(StdioArgument)).Append("]\n\n")
            .Append("[mcp_servers.").Append(ServerName).Append(".env]\n");
        foreach (var (name, value) in env)
            config.Append(name).Append(" = ").Append(TomlString(value)).Append('\n');
        return config.ToString();
    }

    private static string TomlString(string value)
    {
        var result = new StringBuilder().Append('"');
        foreach (char c in value)
        {
            if (c is '\\' or '"') result.Append('\\').Append(c);
            else if (char.IsControl(c)) result.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else result.Append(c);
        }
        return result.Append('"').ToString();
    }

    private sealed record PromptFile(string Filename, string Text);
    private sealed record ConfigFile(string Id, string Label, string Filename, string Format, string Text);
}
