using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiDesktopSeat.Core;
using Microsoft.Win32;

namespace AiDesktopSeat;

internal sealed record OperatorRecovery(int? Session, int? Pid, DateTimeOffset? Started)
{
    internal DateTimeOffset? ReconnectLogon { get; private set; }
    private DateTimeOffset? confirmedReplacement;
    internal bool ReconnectNeedsConfirmation { get; private set; }
    internal static OperatorRecovery? Parse(string[] args, int parent)
    {
        if (!args.Contains("--interactive-recovery", StringComparer.Ordinal)) return null;
        string? Value(string name)
        {
            int index = Array.IndexOf(args, name);
            if (index < 0) return null;
            if (index + 1 >= args.Length || args[index + 1].StartsWith("--") || Array.LastIndexOf(args, name) != index)
                throw new ArgumentException("seat_identity_mismatch: 工位登记参数不完整。");
            return args[index + 1];
        }
        string? s = Value("--previous-session"), p = Value("--previous-agent-pid"), t = Value("--previous-agent-started");
        if (s == null && p == null && t == null) return new(null, null, null);
        if (!int.TryParse(s, out int session) || session <= 0 || session == parent || !int.TryParse(p, out int pid) || pid <= 0 ||
            !DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started))
            throw new ArgumentException("seat_identity_mismatch: 原工位登记缺少有效的会话、进程或启动时间。");
        return new(session, pid, started);
    }

    internal bool CanReconnect(string id, int parent, string sid, HashSet<int> peers)
    {
        if (Session is not int target || Started is not { } started || target == parent || peers.Contains(target) ||
            NativeWts.WTSGetActiveConsoleSessionId() == (uint)target || !NativeWts.EnumerateSessionIds().Contains(target)) return false;
        OrphanRecovery.VerifyReconnectReservation(id, this, parent, sid);
        if (!NativeWts.IsDisconnected(target) || !NativeWts.IsCurrentAccountRdpSession(target)) return false;
        var logon = NativeWts.SessionLogonTime(target);
        if (logon <= DateTimeOffset.UnixEpoch || logon > DateTimeOffset.UtcNow) return false;
        ReconnectLogon = logon;
        ReconnectNeedsConfirmation = !ReconnectTimeMatches(logon, started, DateTimeOffset.UtcNow);
        return true;
    }

    internal void ConfirmReplacement(string id)
    {
        if (!ReconnectNeedsConfirmation) return;
        if (ReconnectLogon is not { } current || System.Windows.Forms.MessageBox.Show(
            $"工位 {id} 的旧 Windows 登录登记已失效。当前同账号的已断开会话 {Session} 是另一次登录。\n\n是否将这个现有子桌面重新连接到本工位？所有窗口和程序都会保留，不会注销任何会话。软件核实窗口与操作代理后才会允许 Agent 使用。",
            "AgentDesk · 恢复工位连接", System.Windows.Forms.MessageBoxButtons.YesNo,
            System.Windows.Forms.MessageBoxIcon.Question, System.Windows.Forms.MessageBoxDefaultButton.Button2) != System.Windows.Forms.DialogResult.Yes)
            throw new InvalidOperationException("existing_session_needs_reconnect: 已保留现有 Windows 会话，未重新登记。");
        confirmedReplacement = current;
    }

    internal static bool ReconnectTimeMatches(DateTimeOffset logon, DateTimeOffset registered, DateTimeOffset now) =>
        logon > DateTimeOffset.UnixEpoch && logon <= registered && registered <= now;

    internal async Task VerifyBeforeOpening(string id, int parent, string sid, HashSet<int> peers, bool reconnect = false)
    {
        SeatConstants.ConfigureSeat(id);
        if (reconnect)
        {
            if (!CanReconnect(id, parent, sid, peers))
                throw new InvalidOperationException("seat_identity_mismatch: 原工位的 Windows 登录实例或接管预约已变化，已保留会话。");
            if (ReconnectNeedsConfirmation && confirmedReplacement != ReconnectLogon)
                throw new InvalidOperationException("existing_session_needs_reconnect: Windows 登录实例已变化，需要本机确认后重接。");
            await VerifyDeployment(peers.Count, parent, sid);
            return;
        }
        if (Session.HasValue && peers.Contains(Session.Value))
            throw new InvalidOperationException("seat_identity_mismatch: 原工位的 Windows 会话现由其他控制器使用，请先核对。");
        AgentHelloInfo? hello = null;
        try
        {
            var client = new AgentClient();
            if (client.PipeExists())
            {
                var result = await client.CallAsync("hello", timeoutMs: 1500);
                hello = result.Deserialize<AgentHelloInfo>(SeatConstants.JsonOptions) ??
                    throw new IOException("Empty agent identity.");
            }
        }
        catch (Exception ex) { throw new IOException("seat_identity_mismatch: 无法核对原工位代理身份，请检查原控制器。", ex); }
        if (hello != null)
        {
            if (Session != hello.SessionId || Pid != hello.ProcessId || Started != hello.StartedAtUtc)
                throw new InvalidOperationException("seat_identity_mismatch: 同名工位代理仍在运行，其身份与登记不匹配。已保留现有会话。");
            throw new InvalidOperationException($"existing_session_needs_reconnect: 已核实原工位代理仍在 Windows 会话 {Session} 中，原控制器连接已丢失。请在 Windows 会话管理器中恢复该会话并保存工作，再重试。");
        }
        HashSet<int> others;
        try
        {
            others = NativeWts.OtherUserSessions(parent);
            if (Session is int previous && NativeWts.EnumerateSessionIds().Contains(previous)) others.Add(previous);
        }
        catch (Exception ex) { throw new IOException("deployment_not_ready: 无法读取 Windows 会话清单，请从同一账户的正常桌面打开 AgentDesk。", ex); }
        others.ExceptWith(peers);
        if (others.Count != 0)
            throw new InvalidOperationException($"existing_session_needs_reconnect: Windows 仍保留待核对的会话 {string.Join("、", others.Order())}。请先在 Windows 会话管理器中确认原工作，再重试。");
        await VerifyDeployment(peers.Count, parent, sid);
    }

    private static async Task VerifyDeployment(int verifiedPeers, int parent, string sid)
    {
        var packageRoot = PortablePackageRoot(AppContext.BaseDirectory);
        await VerifyDeploymentForNewLogin(verifiedPeers,parent,NativeWts.WTSGetActiveConsoleSessionId(),
            () => packageRoot != null ? Task.FromResult(false) : Task.Run(StandardDeployment).WaitAsync(TimeSpan.FromSeconds(6)),
            () => packageRoot != null
                ? VerifyPortableDeployment(packageRoot, RunSetupCheck, LegacyConnectionsReady)
                : Task.Run(() => VerifyExistingDeployment(parent,sid)).WaitAsync(TimeSpan.FromSeconds(8)));
    }

    internal static async Task VerifyDeploymentForNewLogin(int verifiedPeers,int parent,uint console,
        Func<Task<bool>> standardDeployment,Func<Task> existingDeployment)
    {
        if (parent<=0 || verifiedPeers == 0 && console!=parent)
            throw new InvalidOperationException("interactive_desktop_required: 首个工位需要从本机主控桌面的 AgentDesk 启动。");
        try
        {
            if (await standardDeployment()) return;
        }
        catch (Exception) { /* The earlier successful deployment can supply independent evidence. */ }
        try { await existingDeployment(); }
        catch (Exception ex)
        {
            throw new InvalidOperationException("deployment_not_ready: Windows 未确认当前主机的多会话能力。" + ex.GetBaseException().Message, ex);
        }
    }

    private static dynamic Wmi(string scope)
    {
        Type type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!;
        dynamic locator = Activator.CreateInstance(type)!;
        dynamic service = locator.ConnectServer(".", scope);
        service.Security_.AuthenticationLevel = 6; // Packet privacy for the TerminalServices provider.
        return service;
    }

    private static bool StandardDeployment()
    {
        dynamic service = Wmi(@"root\cimv2\TerminalServices");
        foreach (dynamic entry in service.ExecQuery("SELECT TerminalServerMode,SingleSession,AllowTSConnections FROM Win32_TerminalServiceSetting"))
            return (int)entry.TerminalServerMode == 1 && (int)entry.SingleSession == 0 && (int)entry.AllowTSConnections == 1;
        return false;
    }

    internal static string? PortablePackageRoot(string executableDirectory)
    {
        var release = new DirectoryInfo(executableDirectory);
        var backend = release.Parent;
        return release.Name.Equals("release-v09", StringComparison.OrdinalIgnoreCase) &&
            backend?.Name.Equals("backend", StringComparison.OrdinalIgnoreCase) == true ? backend.Parent?.FullName : null;
    }

    internal static string AcceptPortableReport(string reportJson)
    {
        if (reportJson.Length > 65536) throw new InvalidDataException("本机环境检查报告过大。");
        using var report = JsonDocument.Parse(reportJson, new JsonDocumentOptions { MaxDepth = 8 });
        var data = report.RootElement;
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("schemaVersion",out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1)
            throw new InvalidDataException("无法识别本机环境检查报告。");
        foreach (var field in new[] { "status", "title", "detail", "nextStep", "system", "runtime", "credentialHint" })
            if (!data.TryGetProperty(field, out var text) || text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString()))
                throw new InvalidDataException("本机环境检查报告缺少必要信息。");
        var status = data.GetProperty("status").GetString()!;
        if (status is not ("legacyConfigured" or "nativeHostDetected" or "experimentalConfigured"))
            throw new InvalidOperationException(data.GetProperty("title").GetString() + "。" + data.GetProperty("nextStep").GetString());
        return status;
    }

    internal static async Task VerifyPortableDeployment(string root, Func<string,string[],Task<string>> run, Func<bool> legacyConnections)
    {
        var setup = Path.Combine(root, "tools", "setup");
        var status = AcceptPortableReport(await run(Path.Combine(setup, "AgentDesk.Setup.exe"), ["--preflight", "--json"]));
        if (status == "nativeHostDetected") return;
        string plan = await run(Path.Combine(setup, "AgentDesk.BackendSetup.exe"), ["--inspect"]);
        if (plan.Length > 65536) throw new InvalidDataException("会话组件核验报告过大。");
        using var document = JsonDocument.Parse(plan, new JsonDocumentOptions { MaxDepth = 8 });
        var data = document.RootElement;
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("schemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1)
            throw new InvalidDataException("无法识别会话组件核验报告。");
        static bool IsTrue(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var flag) && flag.ValueKind == JsonValueKind.True;

        foreach (var key in new[] { "packageValid", "installed", "canRestore" })
            if (!IsTrue(data, key))
                throw new InvalidOperationException("会话组件、已登记状态或受保护的安装记录未通过核验。");

        if (status == "experimentalConfigured")
        {
            if (!IsTrue(data, "experimentalDeploymentAccepted") ||
                !IsTrue(data, "userOptedExperimental") ||
                !IsTrue(data, "currentTermsrvMatchesSnapshot") ||
                !IsTrue(data, "installedComponentsValid") ||
                !data.TryGetProperty("installMode", out var mode) || mode.ValueKind != JsonValueKind.String ||
                mode.GetString() != "experimental")
                throw new InvalidOperationException("实验性会话配置未通过本机一致性核验（缺少明确实验选择、组件校验或 termsrv.dll 指纹不一致）。");
        }
        else
        {
            if (!IsTrue(data, "supportedBuild") || !IsTrue(data, "verifiedDeploymentAccepted") ||
                !IsTrue(data, "currentTermsrvMatchesSnapshot") || !IsTrue(data, "installedComponentsValid"))
                throw new InvalidOperationException("会话组件、Windows 版本或受保护的安装记录未通过核验。");
        }
        if (!await Task.Run(legacyConnections).WaitAsync(TimeSpan.FromSeconds(4)))
            throw new InvalidOperationException("当前远程桌面服务、监听端口或会话策略无法接受新的本机工位。");
    }

    private static bool LegacyConnectionsReady()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        const string serverPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
        using var server = machine.OpenSubKey(serverPath);
        using var policy = machine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services");
        using var listener = machine.OpenSubKey(serverPath + @"\WinStations\RDP-Tcp");
        if (!Equals(server?.GetValue("fDenyTSConnections"), 0) || !Equals(server?.GetValue("fSingleSessionPerUser"), 0) ||
            !Equals(policy?.GetValue("fSingleSessionPerUser"), 0) || !Equals(listener?.GetValue("PortNumber"), 3389)) return false;
        var policyDeny = policy?.GetValue("fDenyTSConnections");
        if (policyDeny != null && !Equals(policyDeny, 0)) return false;
        dynamic manager = Wmi(@"root\cimv2");
        foreach (dynamic entry in manager.ExecQuery("SELECT State,ProcessId FROM Win32_Service WHERE Name='TermService'"))
            return (string)entry.State == "Running" && Convert.ToUInt32(entry.ProcessId, CultureInfo.InvariantCulture) > 0;
        return false;
    }

    private static async Task<string> RunSetupCheck(string executable, string[] arguments)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("发行包缺少只读环境检查组件，请重新解压完整发行包。", executable);
        var setup = new FileInfo(executable).Directory!;
        var root = setup.Parent!.Parent!.FullName;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        string runtime = Path.Combine(root, ".runtime");
        if (File.Exists(Path.Combine(runtime, "dotnet.exe")))
        {
            start.Environment["DOTNET_ROOT_X64"] = runtime;
            start.Environment["DOTNET_ROOT"] = runtime;
        }
        using var process = Process.Start(start) ?? throw new IOException("无法启动只读环境检查。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr);
            if (process.ExitCode != 0) throw new IOException("只读环境检查失败，请保留完整发行目录。");
            return await stdout;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: false);
            throw new TimeoutException("只读环境检查超时，请核对本机配置后重试。");
        }
    }

    private static string? FindReceiptDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("AGENTDESK_DEPLOYMENT_HOME");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(Path.GetFullPath(configured));
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                candidates.Add(Path.Combine(dir.FullName, "MultiSessionSeat"));
        return candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "backend-manifest.json")));
    }

    // Validate only the deployment already installed by the user. This path does
    // not install, replace, patch, restart, or change any Windows service/policy.
    private static void VerifyExistingDeployment(int parent, string sid)
    {
        string dir = FindReceiptDirectory() ?? throw new InvalidOperationException("Existing deployment manifest is missing; preserve the desktops and check the configured backend.");
        using var manifestDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "backend-manifest.json")));
        var manifest = manifestDoc.RootElement;
        if (!manifest.GetProperty("multiSessionAcceptanceVerified").GetBoolean() || manifest.GetProperty("verifiedAdditionalSessions").GetInt32() < 2)
            throw new InvalidOperationException("The recorded deployment has no verified two-desktop acceptance.");
        string statePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MultiSessionSeat", "state.json");
        using var stateDoc = JsonDocument.Parse(File.ReadAllBytes(statePath));
        var state = stateDoc.RootElement;
        if (state.GetProperty("status").GetString() != "InstalledPendingReboot")
            throw new InvalidOperationException("The existing backend is not in its recorded installed state.");
        string expectedSystemHash = manifest.GetProperty("termsrvHash").GetString()!;
        if (!string.Equals(state.GetProperty("termsrvHash").GetString(), expectedSystemHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The installed deployment and package refer to different Windows RDP builds.");
        static string Digest(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)); }
        if (!string.Equals(Digest(Path.Combine(Environment.SystemDirectory, "termsrv.dll")), expectedSystemHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Windows RDP changed since this deployment was validated; do not create desktops until revalidated.");
        string wrapper = Path.GetFullPath(state.GetProperty("wrapper").GetString()!);
        string expectedFolder = Path.GetFullPath(Path.GetDirectoryName(statePath)!);
        if (!string.Equals(Path.GetDirectoryName(wrapper), expectedFolder, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(wrapper), "TermWrap.dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The recorded backend location is unexpected.");
        using var parameters = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TermService\Parameters");
        string registered = Environment.ExpandEnvironmentVariables(parameters?.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "");
        if (string.IsNullOrWhiteSpace(registered) || !string.Equals(Path.GetFullPath(registered), wrapper, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Remote Desktop service registration differs from the existing deployment.");
        foreach (string name in new[] { "TermWrap.dll", "Zydis.dll" })
        {
            var receipt = manifest.GetProperty("files").EnumerateArray().Single(e =>
                e.GetProperty("path").GetString()!.Replace('\\', '/').Equals("compatibility/x64/" + name, StringComparison.OrdinalIgnoreCase));
            if (!string.Equals(Digest(Path.Combine(expectedFolder, name)), receipt.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The installed backend file does not match its recorded hash: " + name);
        }
        dynamic manager = Wmi(@"root\cimv2");
        DateTimeOffset? currentBoot = null;
        foreach (dynamic system in manager.ExecQuery("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
        {
            dynamic stamp = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemDateTime", true)!)!;
            stamp.Value = (string)system.LastBootUpTime;
            currentBoot = DateTimeOffset.FromFileTime(long.Parse((string)stamp.GetFileTime(false), CultureInfo.InvariantCulture));
            break;
        }
        // Use the same OS boot timestamp as the installer, not a wall-clock-minus-uptime estimate.
        RequireLaterBoot(currentBoot, state.GetProperty("boot").GetDateTimeOffset(), state.GetProperty("preparedAt").GetDateTimeOffset());
        bool running = false;
        foreach (dynamic entry in manager.ExecQuery("SELECT State,ProcessId FROM Win32_Service WHERE Name='TermService'"))
            running = (string)entry.State == "Running" && (int)entry.ProcessId > 0;
        if (!running) throw new InvalidOperationException("Remote Desktop Services is not running; no services were changed.");
    }

    internal static void RequireLaterBoot(DateTimeOffset? current, DateTimeOffset recorded, DateTimeOffset prepared)
    {
        if (current == null || current <= recorded || current <= prepared || current > DateTimeOffset.UtcNow)
            throw new InvalidOperationException("The recorded backend still needs a verified later Windows boot; no services were changed.");
    }
}
