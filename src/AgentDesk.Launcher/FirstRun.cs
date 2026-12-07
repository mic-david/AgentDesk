using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AgentDesk.Launcher;

internal static class FirstRun
{
    internal static bool IsReadyStatus(string? status) =>
        status is "legacyConfigured" or "nativeHostDetected" or "experimentalConfigured";

    internal static bool ShouldOpenBackendSetup(string? status, JsonElement? plan, bool show)
    {
        if (status == "restartPending")
            return show && plan.HasValue && TrueFlag(plan.Value, "canRestore");
        if (plan.HasValue && (
            TrueFlag(plan.Value, "canInstall") ||
            TrueFlag(plan.Value, "canExperimentalInstall") ||
            TrueFlag(plan.Value, "canRevalidateExperimental") ||
            TrueFlag(plan.Value, "canRestore")))
            return true;
        return status is "unverifiedBuild" or "recoveryReview" or "experimentalConfigured" or "unsupported" or "configurationRequired" || show;
    }

    private static bool TrueFlag(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.True;

    internal static async Task<int> CheckAsync(string root, bool show)
    {
        string setup = Path.Combine(root, "tools", "setup", "AgentDesk.Setup.exe");
        if (!File.Exists(setup))
        {
            if (Directory.Exists(Path.Combine(root, ".runtime")) || File.Exists(Path.Combine(root, "release-manifest.json")) ||
                Directory.Exists(Path.Combine(root, "backend", "release-v09")))
                throw new IOException("发行包缺少只读环境检查组件。请完整解压发行包后重新打开。");
            return 0; // Development broker fixtures can run without the portable setup components.
        }
        string backend = Path.Combine(root, "tools", "setup", "AgentDesk.BackendSetup.exe");
        using var report = await ReadAsync(setup, "--preflight", "--json");
        string? status = report.RootElement.GetProperty("status").GetString();
        bool ready = IsReadyStatus(status);
        if (ready && !show) return 0;

        bool offerBackend = false;
        // Restore and diagnostic export must remain reachable even if vendor/termwrap
        // payload files are missing or the build is unverified.
        if (File.Exists(backend))
        {
            JsonElement? planElement = null;
            using JsonDocument? plan = await TryReadAsync(backend, "--inspect");
            if (plan != null) planElement = plan.RootElement;
            offerBackend = ShouldOpenBackendSetup(status, planElement, show);
        }

        string program = offerBackend ? backend : setup;
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Normal };
        if (!offerBackend) start.ArgumentList.Add("--show-onboarding");
        int windowExit;
        using (var window = Process.Start(start) ?? throw new IOException("无法打开首次配置窗口。"))
        {
            await window.WaitForExitAsync();
            windowExit = window.ExitCode;
        }
        // Pending reboot can never be skipped.
        if (status == "restartPending" || windowExit == 4) return 4;

        using var after = await ReadAsync(setup, "--preflight", "--json");
        string? actual = after.RootElement.GetProperty("status").GetString();
        if (IsReadyStatus(actual)) return 0;
        Console.WriteLine(after.RootElement.GetProperty("title").GetString());
        Console.WriteLine(after.RootElement.GetProperty("nextStep").GetString());
        return actual == "restartPending" ? 4 : 5;
    }

    private static async Task<JsonDocument?> TryReadAsync(string executable, params string[] args)
    {
        try { return await ReadAsync(executable, args); }
        catch { return null; }
    }

    private static async Task<JsonDocument> ReadAsync(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var value in args) start.ArgumentList.Add(value);
        using var process = Process.Start(start) ?? throw new IOException("无法检查首次配置环境。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: false);
            throw new IOException("首次环境检查超时，未更改系统。");
        }
        string text = await stdout;
        string error = (await stderr).Trim();
        string component = Path.GetFileName(executable);
        if (process.ExitCode != 0)
            throw new IOException($"首次环境检查失败：{component}，退出代码 {process.ExitCode}。" +
                (error.Length > 0 ? " " + error[..Math.Min(error.Length, 1000)] : " 请保留完整发行目录。"));
        if (text.Length > 65536) throw new IOException($"环境检查返回内容过大：{component}。");
        try { return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 12 }); }
        catch (JsonException ex) { throw new IOException($"环境检查没有返回有效 JSON：{component}。", ex); }
    }
}
