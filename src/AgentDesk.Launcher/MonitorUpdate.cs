using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDesk.Launcher;

// Only public monitoring-room files are refreshed. The running Broker, native
// controllers, pool ledger and credentials retain their original directory.
internal static class MonitorUpdate
{
    internal static readonly string[] Assets = ["index.html", "monitor.js", "monitor.css", "frames.js", "frames.css", "agentdesk-symbol.png", "favicon.ico"];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool Apply(string packageRoot, string existingRoot, string brokerImage, Func<bool> stillBound)
    {
        string manifest = Path.Combine(packageRoot, "release-manifest.json");
        if (!File.Exists(manifest)) return false; // Developer builds do not ship a portable manifest.
        Ordinary(manifest);
        if (new FileInfo(manifest).Length > 1024 * 1024) throw new IOException("Monitor package manifest is too large.");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest));
        string version = doc.RootElement.GetProperty("version").GetString() ?? "";
        var next = ParseVersion(version);
        string source = Path.Combine(packageRoot, "release", "broker-v09", "wwwroot");
        string target = Path.Combine(Path.GetDirectoryName(brokerImage)!, "wwwroot");
        Ordinary(source); Ordinary(target);
        string index = Path.Combine(target, "index.html");
        Ordinary(index);
        string runtime = Path.Combine(existingRoot, "runtime");
        Ordinary(runtime);
        string lockFile = Path.Combine(runtime, "monitor-update.lock");
        if (File.Exists(lockFile)) Ordinary(lockFile);
        using var gate = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!stillBound()) throw new IOException("The existing AgentDesk instance changed; its interface was preserved.");
        string before = ReadHtml(index);
        var active = Regex.Match(before, "<meta name=\"agentdesk-ui-release\" content=\"([^\"]+)\">", RegexOptions.CultureInvariant);
        string installedVersion = active.Success ? active.Groups[1].Value : "0.0.0";
        string installedFile = Path.Combine(existingRoot, "VERSION");
        if (!active.Success && File.Exists(installedFile))
        {
            Ordinary(installedFile);
            if (new FileInfo(installedFile).Length > 100) throw new IOException("Invalid installed version file.");
            installedVersion = File.ReadAllText(installedFile, Utf8).Trim();
        }
        if (next.CompareTo(ParseVersion(installedVersion)) <= 0) return false;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string name in Assets)
        {
            string relative = "release/broker-v09/wwwroot/" + name;
            var matches = doc.RootElement.GetProperty("files").EnumerateArray()
                .Where(x => x.GetProperty("path").GetString() == relative).ToArray();
            if (matches.Length != 1) throw new IOException("Missing or duplicate monitor asset: " + name);
            string file = Path.Combine(source, name);
            Ordinary(file);
            long size = new FileInfo(file).Length;
            if (size is <= 0 or > 2 * 1024 * 1024 || size != matches[0].GetProperty("size").GetInt64())
                throw new IOException("Monitor asset size mismatch: " + name);
            byte[] bytes = File.ReadAllBytes(file);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(matches[0].GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Monitor asset checksum mismatch: " + name);
            files.Add(name, bytes);
        }
        string html = Utf8.GetString(files["index.html"]);
        if (!html.Contains("</head>", StringComparison.Ordinal) || !html.Contains("/agentdesk-symbol.png", StringComparison.Ordinal))
            throw new IOException("The monitor entry page is incomplete.");
        string folder = "ui-" + Guid.NewGuid().ToString("N")[..12];
        string destination = Path.Combine(target, folder);
        string temporary = Path.Combine(target, ".monitor-" + Guid.NewGuid().ToString("N") + ".tmp");
        string backup = Path.Combine(runtime, "monitor-backup-" + Guid.NewGuid().ToString("N") + ".html");
        // All dependencies have unique URLs and are present before index.html is
        // atomically switched. An interrupted deployment leaves the old page valid.
        Directory.CreateDirectory(destination);
        foreach (var item in files)
        {
            if (item.Key == "index.html") continue;
            using var output = new FileStream(Path.Combine(destination, item.Key), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(item.Value);
        }
        foreach (string name in Assets.Where(x => x != "index.html"))
            html = html.Replace("\"/" + name + "\"", "\"/" + folder + "/" + name + "\"", StringComparison.Ordinal);
        html = html.Replace("</head>", "  <meta name=\"agentdesk-ui-release\" content=\"" + version + "\">\n</head>", StringComparison.Ordinal);
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            output.Write(Utf8.GetBytes(html));
        try
        {
            Ordinary(index);
            if (!stillBound() || ReadHtml(index) != before) throw new IOException("The existing monitor changed; no entry page was replaced.");
            File.Replace(temporary, index, backup);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return true;
    }

    private static string ReadHtml(string path)
    {
        if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new IOException("The existing monitor entry is too large.");
        return File.ReadAllText(path, Utf8);
    }

    private static (int Major, int Minor, int Patch, int Candidate) ParseVersion(string value)
    {
        var match = Regex.Match(value, @"\A(\d+)\.(\d+)\.(\d+)(?:-rc\.(\d+))?\z", RegexOptions.CultureInvariant);
        if (!match.Success) throw new IOException("Unrecognized monitor release version; no interface files were replaced.");
        try { return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value),
            match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : int.MaxValue); }
        catch (OverflowException) { throw new IOException("Invalid monitor release version."); }
    }

    private static void Ordinary(string path)
    {
        FileSystemInfo item = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!item.Exists) throw new IOException("Missing monitor update path.");
        for (FileSystemInfo? current = item; current != null; current = current is FileInfo f ? f.Directory : ((DirectoryInfo)current).Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked monitor update paths are not supported.");
    }
}
