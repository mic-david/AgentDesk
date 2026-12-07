using System.Text.Json;

namespace AgentDesk.Launcher;

internal sealed record RunningInstance(string Root, string Launcher, string PrivateRuntime);

internal static class RunningInstanceDiscovery
{
    internal static RunningInstance Resolve(string image, int pid, DateTimeOffset startedUtc, string origin)
    {
        var exe = new FileInfo(Path.GetFullPath(image));
        var release = exe.Directory?.Parent;
        string[] known = ["broker-v09-r2", "broker-v09", "broker-v08", "broker-v07", "broker-v06", "broker-v05", "broker-v04", "broker-v03", "broker-v02", "broker"];
        if (!exe.Name.Equals("AgentDesk.Broker.exe", StringComparison.OrdinalIgnoreCase) ||
            exe.Directory == null || !known.Contains(exe.Directory.Name, StringComparer.OrdinalIgnoreCase) ||
            release?.Name.Equals("release", StringComparison.OrdinalIgnoreCase) != true || release.Parent == null)
            throw new IOException("端口由另一程序或无法核实的 AgentDesk 启动路径占用，已保留原进程。");
        string root = release.Parent.FullName;
        string record = Path.Combine(root, "runtime", "launcher.json");
        string launcher = Path.Combine(root, "release", "launcher", "AgentDesk.Launcher.exe");
        string key = Path.Combine(root, "runtime", "pool", "bootstrap.token");
        foreach (string path in new[] { image, record, launcher,
            Path.ChangeExtension(launcher, ".dll"), Path.Combine(root, "release", "launcher", "AgentDesk.Launcher.runtimeconfig.json"), key })
            RequireOrdinaryPath(path);
        using var input = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 16384) throw new IOException("已有实例的启动记录大小无效。");
        using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 6 });
        var data = document.RootElement;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("pid", out var processId) || processId.ValueKind != JsonValueKind.Number || !processId.TryGetInt32(out int recordedPid) || recordedPid != pid ||
            !data.TryGetProperty("startedUtc", out var birth) || birth.ValueKind != JsonValueKind.String || !birth.TryGetDateTimeOffset(out var recordedBirth) || recordedBirth != startedUtc ||
            !data.TryGetProperty("executable", out var binary) || binary.ValueKind != JsonValueKind.String ||
            !string.Equals(Path.GetFullPath(binary.GetString()!), exe.FullName, StringComparison.OrdinalIgnoreCase) ||
            !data.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String || url.GetString() != origin)
            throw new IOException("已有实例的进程、启动时间、端口与原目录记录不一致，已保留原进程。");
        // The old launcher reads its own credentials. The new directory never imports
        // a key, changes the old ledger or restarts its Broker/controllers.
        var keyInfo = new FileInfo(key);
        if (keyInfo.Length is < 64 or > 256) throw new IOException("已有实例的本机授权文件无法核实。");
        return new(root, launcher, Path.Combine(root, ".runtime"));
    }

    private static void RequireOrdinaryPath(string path)
    {
        var item = new FileInfo(path);
        if (!item.Exists) throw new IOException("已有 AgentDesk 正在运行，但原目录的启动文件或登记不完整，请从原目录恢复打开。");
        for (FileSystemInfo? current = item; current != null; current = current is FileInfo f ? f.Directory : ((DirectoryInfo)current).Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("已有实例路径包含无法核实的链接，请使用原启动入口。");
    }
}