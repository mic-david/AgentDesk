using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentDesk.Core;
using AgentDesk.Compatibility;
using Microsoft.Win32;

namespace AgentDesk.Broker;

internal sealed class ExperimentalGate
{
    internal const string TermWrapHash = "0D213D44A0FE0E6D174D81D7D986C29D306466F460E429B1B946D994F562A2D4";
    internal const string ZydisHash = "AFBDBAF38B8F2789731AB83700B1F4F0095056C3F073288CFE773A103DDBDF81";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private readonly object sync = new();
    private readonly bool enabled;
    private readonly string backendDir;
    private readonly string systemTermsrvPath;
    private readonly string receiptPath;
    private readonly string? setupExecutable;
    private readonly Func<string?> readServiceDll;
    private readonly Func<string, string?> readFileHash;
    private readonly Func<string, string?> readFileVersion;
    private readonly string promptTemplate;
    private readonly Func<string, string, Task<bool>> inspectDeployment;
    private readonly Func<bool> liveSettingsMatch;
    private readonly SemaphoreSlim selfTest = new(1, 1);
    private string? acceptedDeployment;
    private bool observedWrapper;
    private Task<bool>? inspection;
    private string? inspectingKey;
    private string? declinedDeployment;
    private long lastDecline;

    private long lastProbe;
    private GateState cached = GateState.Standard();

    internal ExperimentalGate(string? packageRoot = null)
        : this(
            OperatingSystem.IsWindows(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MultiSessionSeat"),
            Path.Combine(Environment.SystemDirectory, "termsrv.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "experimental-verification.json"),
            FindBackendSetup(packageRoot),
            ReadServiceDllFromRegistry,
            ComputeSha256,
            ReadDllFileVersion,
            (mode, hash) => Task.Run(() => InspectDeployment(FindBackendSetup(packageRoot), mode, hash)),
            InstalledSettingsMatch)
    { }

    internal ExperimentalGate(
        bool enabled,
        string backendDir,
        string systemTermsrvPath,
        string receiptPath,
        string? setupExecutable,
        Func<string?> readServiceDll,
        Func<string, string?> readFileHash,
        Func<string, string?> readFileVersion,
        Func<string, string, Task<bool>> inspectDeployment,
        Func<bool> liveSettingsMatch)
    {
        this.enabled = enabled;
        this.inspectDeployment = inspectDeployment;
        this.liveSettingsMatch = liveSettingsMatch;
        this.backendDir = backendDir;
        this.systemTermsrvPath = systemTermsrvPath;
        this.receiptPath = receiptPath;
        this.setupExecutable = setupExecutable;
        this.readServiceDll = readServiceDll;
        this.readFileHash = readFileHash;
        this.readFileVersion = readFileVersion;
        this.promptTemplate = LoadPromptTemplate();
        Refresh(force: true);
    }

    internal string? AllocationGateReason(int maxSeats) => Reason(Refresh(force: false), maxSeats);

    private static string? Reason(GateState state, int maxSeats)
    {
        if (state.Mode == "standard") return null;
        if (state.SelfTestStatus == "configuration_blocked")
            return state.FailureReason ?? "无法核实当前会话配置，请检查安装记录。";
        if (state.DriftDetected)
            return "Windows 会话文件已变化，原本机验证已失效。请打开环境设置重新登记或恢复原始配置。";
        if (state.SelfTestStatus == "failed")
            return "实验模式本机自测失败，已暂停任务分配。" + state.FailureReason;
        if (state.SelfTestStatus == "passed" && state.VerifiedSeatCount >= maxSeats) return null;
        if (state.VerifiedSeatCount > 0)
            return $"已同时核验 {state.VerifiedSeatCount} 个工位，当前容量为 {maxSeats}。请登录所需工位后重新运行本机自测。";
        return "当前运行在实验模式。请登录工位，在监控室完成本机自测后分配任务。";
    }

    internal object? Snapshot(int maxSeats)
    {
        var s = Refresh(force: false);
        if (s.Mode == "standard") return null;
        string? reason = Reason(s, maxSeats);
        return new
        {
            mode = s.Mode,
            experimental = s.Mode == "experimental",
            selfTestStatus = DisplayStatus(s, maxSeats),
            allocationGated = reason != null,
            gateReason = reason,
            requiredSeatCount = maxSeats,
            driftDetected = s.DriftDetected,
            osBuild = s.OsBuild,
            termsrvFileVersion = s.TermsrvFileVersion,
            actualTermsrvHash = s.ActualTermsrvHash,
            recordedTermsrvHash = s.RecordedTermsrvHash,
            componentVersion = s.ComponentVersion,
            singleSeatVerified = s.SingleSeatVerified,
            twoSeatVerified = s.TwoSeatVerified,
            verifiedSeatCount = s.VerifiedSeatCount,
            verifiedSessions = s.VerifiedSessions,
            verifiedAtUtc = s.VerifiedAtUtc,
            failureReason = s.FailureReason,
            canOpenSetup = !string.IsNullOrWhiteSpace(setupExecutable) && File.Exists(setupExecutable)
        };
    }

    internal object ExportDetails(int maxSeats)
    {
        var s = Refresh(force: true);
        var sanitizedReport = BuildSanitizedReport(s, maxSeats);
        string reportJson = JsonSerializer.Serialize(sanitizedReport, JsonOptions) + "\n";
        string prompt = BuildAdaptationPrompt(s, maxSeats);
        return new
        {
            snapshot = Snapshot(maxSeats),
            report = new { filename = "AgentDesk-Compatibility-Report.json", text = reportJson },
            prompt = new { filename = "agentdesk-local-adaptation-prompt.zh-CN.txt", text = prompt }
        };
    }

    internal void RecordStartupFailure(string seatId, string reason)
    {
        if (!enabled || string.IsNullOrWhiteSpace(reason)) return;
        lock (sync)
        {
            var s = RefreshLocked(force: true);
            if (s.Mode != "experimental" || s.SelfTestStatus is "passed" or "configuration_blocked" || s.DriftDetected) return;
            string safe = "工位启动或身份核验失败。请查看监控室中的本机启动报告。";
            SaveReceiptLocked(s, "failed", false, false, [], safe);
            RefreshLocked(force: true);
        }
    }

    internal void OpenSetupWindow()
    {
        if (string.IsNullOrWhiteSpace(setupExecutable) || !File.Exists(setupExecutable))
            throw new DeskException(404, "setup_missing", "未找到首次配置与恢复工具（tools\\setup\\AgentDesk.BackendSetup.exe）。");
        Process.Start(new ProcessStartInfo(setupExecutable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(setupExecutable)!
        });
    }

    internal async Task<object> RunSelfTestAsync(
        Pool pool,
        Func<SeatConfig, string, Task<BackendInfo>> verifyReady,
        int parentSessionId,
        string currentUserSid,
        string? scope = null)
    {
        if (scope != null && scope is not ("single" or "all"))
            throw new DeskException(400, "invalid_scope", "自测范围无法识别。");
        if (!await selfTest.WaitAsync(0))
            throw new DeskException(409, "selftest_busy", "本机自测正在运行。");
        try
        {
            var initial = Refresh(force: true);
            if (initial.Mode != "experimental" || initial.SelfTestStatus == "configuration_blocked" || initial.DriftDetected)
                throw new DeskException(409, "selftest_unavailable", Reason(initial, pool.CurrentMaxSeats()) ?? "当前主机无需实验自测。");

            var sessions = new List<int>();
            var pids = new HashSet<int>();
            bool started = false, passed = false;
            string nextStatus = "pending";
            try
            {
                await pool.WithSelfTestSeatsAsync(scope == "single" ? 1 : SeatAddress.MaxSeats, async seats =>
                {
                    lock (sync)
                    {
                        var fresh = RequireSameDeployment(initial);
                        SaveReceiptLocked(fresh, "pending", false, false, [], null);
                        started = true;
                        RefreshLocked(force: true);
                    }
                    foreach (var (config, expected) in seats)
                    {
                        // VerifyReady proves the child desktop and controller input fence and
                        // decodes a fresh native frame. It sends no keyboard or mouse events.
                        var info = await verifyReady(config, expected.Identity);
                        if (info.Identity != expected.Identity || info.SessionId != expected.SessionId ||
                            ControllerStamp.From(expected) is not { } controller || controller != ControllerStamp.From(info) ||
                            !VerifySeatIdentity(config.Id, info, parentSessionId, currentUserSid))
                            throw new InvalidOperationException("工位身份或控制器实例未通过核验。");
                        if (sessions.Contains(info.SessionId) || !pids.Add(info.AgentPid!.Value))
                            throw new InvalidOperationException("多个工位共享 Windows 会话或代理进程。");
                        if (info.Width <= 0 || info.Height <= 0 || !info.Capabilities.Contains("screenshot") ||
                            !info.Capabilities.Contains("keyboard_type") || !info.Capabilities.Contains("mouse_click"))
                            throw new InvalidOperationException("工位画面或键鼠能力未通过核验。");
                        sessions.Add(info.SessionId);
                    }
                }, maxSeats =>
                {
                    lock (sync)
                    {
                        var fresh = RequireSameDeployment(initial);
                        passed = sessions.Count > 0 && sessions.Count >= maxSeats;
                        nextStatus = passed ? "passed" : "single_seat_verified";
                        SaveReceiptLocked(fresh, nextStatus, true, sessions.Count >= 2, sessions.ToArray(), null);
                        var saved = RefreshLocked(force: true);
                        if (saved.SelfTestStatus != nextStatus || !saved.VerifiedSessions.SequenceEqual(sessions))
                            throw new IOException("自测记录未能持久保存或安装状态已变化。");
                    }
                });
            }
            catch (Exception error) when (started)
            {
                // Native errors can include process paths or account information. Only
                // fixed local diagnostics are exported through the compatibility report.
                string reason = ExperimentalReceipt.FixedFailureReason(error.Message);
                lock (sync)
                {
                    var fresh = RefreshLocked(force: true);
                    if (SameDeployment(initial, fresh))
                    {
                        SaveReceiptLocked(fresh, "failed", false, false, [], reason);
                        RefreshLocked(force: true);
                    }
                }
                throw new DeskException(409, "selftest_failed", reason);
            }
            string message = $"已同时核验 {sessions.Count} 个独立子会话的身份、桌面、实时画面与键鼠能力。" +
                (passed ? "任务分配已开放。" : "请登录其余工位并重新运行自测。");
            return new { ok = true, passed, status = nextStatus, message, verifiedSessions = sessions,
                compatibility = Snapshot(pool.CurrentMaxSeats()) };
        }
        finally { selfTest.Release(); }
    }

    private GateState RequireSameDeployment(GateState initial)
    {
        var state = RefreshLocked(force: true);
        if (!SameDeployment(initial, state)) throw new InvalidOperationException("自测期间安装状态发生变化，请重新检查。");
        return state;
    }

    private static bool SameDeployment(GateState a, GateState b) =>
        b.Mode == "experimental" && !b.DriftDetected && b.SelfTestStatus != "configuration_blocked" &&
        a.DeploymentKey == b.DeploymentKey;

    internal static bool VerifySeatIdentity(string seatId, BackendInfo info, int parentSessionId, string currentUserSid)
    {
        if (parentSessionId <= 0 || string.IsNullOrWhiteSpace(currentUserSid) || info.SessionId <= 0 || info.SessionId == parentSessionId || string.IsNullOrWhiteSpace(info.Identity))
            return false;
        var parts = info.Identity.Split('/');
        if (parts.Length != 6 || parts[0] != seatId) return false;
        if (!string.Equals(parts[1], currentUserSid, StringComparison.OrdinalIgnoreCase)) return false;
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int parent) || parent != parentSessionId) return false;
        if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int child) || child != info.SessionId || child == parent) return false;
        if (!int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 || info.AgentPid != pid) return false;
        return long.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) && ticks > 0 && info.AgentStartUtcTicks == ticks;
    }

    private GateState Refresh(bool force)
    {
        lock (sync) return RefreshLocked(force);
    }

    private GateState RefreshLocked(bool force)
    {
        if (!enabled) return GateState.Standard();
        if (!force && lastProbe != 0 && Stopwatch.GetElapsedTime(lastProbe) < TimeSpan.FromSeconds(2)) return cached;
        lastProbe = Stopwatch.GetTimestamp();

        try { cached = InspectHost(); }
        catch { cached = GateState.Blocked("无法读取或核实会话配置，任务分配已暂停。请打开环境设置。"); }
        if (cached.SelfTestStatus == "configuration_blocked" || cached.DriftDetected) acceptedDeployment = null;
        return cached;
    }

    private GateState InspectHost()
    {
        string wrapper = Path.Combine(backendDir, "TermWrap.dll");
        string? serviceDll = readServiceDll();
        bool native = string.Equals(serviceDll, systemTermsrvPath, StringComparison.OrdinalIgnoreCase);
        bool wrapped = string.Equals(serviceDll, wrapper, StringComparison.OrdinalIgnoreCase);
        if (!native && !wrapped) return GateState.Blocked("远程桌面服务提供程序未知或已更改，请核对环境设置。");
        if (wrapped) observedWrapper = true;

        string statePath = Path.Combine(backendDir, "state.json");
        byte[] data;
        try
        {
            if ((File.GetAttributes(backendDir) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(statePath) & FileAttributes.ReparsePoint) != 0)
                return GateState.Blocked("安装记录路径无法核实。");
            using var stream = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 32768) return GateState.Blocked("安装记录不完整。");
            data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return native && !observedWrapper ? GateState.Standard() : GateState.Blocked("已有会话配置缺少安装记录。");
        }
        using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12 });
        var root = doc.RootElement;
        string? Str(string name) => root.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var v) ||
            v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int version) || version != 1)
            return GateState.Blocked("无法识别已有安装记录。");

        string? status = Str("status");
        string? mode = Str("installMode");
        bool experimental = mode == "experimental";
        string? recorded = Str("termsrvHash");
        string? actual = readFileHash(systemTermsrvPath);
        string key = Convert.ToHexString(SHA256.HashData(data)) + "/" + actual + "/" + serviceDll;
        if (native)
        {
            if (status != "RestoredPendingReboot") return GateState.Blocked("Windows 服务注册与安装记录不一致。");
            var restored = AcceptInstallation(key, "restored", actual);
            if (restored != true) return GateState.Blocked(restored == null
                ? "正在核实恢复记录与 Windows 启动时间。" : "无法确认恢复后的 Windows 重启，请打开环境设置。");
            observedWrapper = false;
            return GateState.Standard();
        }
        if (status != "InstalledPendingReboot" || !string.Equals(Str("wrapper"), wrapper, StringComparison.OrdinalIgnoreCase) ||
            recorded?.Length != 64 || !recorded.All(Uri.IsHexDigit) ||
            (root.TryGetProperty("actualTermsrvHash", out _) && !string.Equals(Str("actualTermsrvHash"), recorded, StringComparison.OrdinalIgnoreCase)))
            return GateState.Blocked("安装状态或系统文件记录不完整，请打开环境设置。", experimental);
        bool hasOpt = root.TryGetProperty("userOptedExperimental", out var opt);
        if ((experimental && (!hasOpt || opt.ValueKind != JsonValueKind.True)) ||
            (!experimental && (mode is not (null or "verified") || (hasOpt && opt.ValueKind != JsonValueKind.False))))
            return GateState.Blocked("无法核实安装模式或用户的实验选择。", experimental);
        var prepared = Date(Str("preparedAt"));
        var boot = Date(Str("boot"));
        var revalidated = Date(Str("revalidatedAt"));
        if (prepared == null || boot == null || boot > prepared || prepared > DateTimeOffset.UtcNow ||
            root.TryGetProperty("revalidatedAt", out _) && (revalidated == null || revalidated < prepared || revalidated > DateTimeOffset.UtcNow))
            return GateState.Blocked("无法核实已有安装的时间记录。", experimental);
        if (!string.Equals(readFileHash(Path.Combine(backendDir, "TermWrap.dll")), TermWrapHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(readFileHash(Path.Combine(backendDir, "Zydis.dll")), ZydisHash, StringComparison.OrdinalIgnoreCase) ||
            !liveSettingsMatch())
            return GateState.Blocked("已安装的会话组件或服务策略与记录不符，请打开环境设置。", experimental);
        if (string.IsNullOrWhiteSpace(actual) || !recorded.Equals(actual, StringComparison.OrdinalIgnoreCase))
            return GateState.Blocked("系统 termsrv.dll 已变化或无法读取。", experimental) with
                { DriftDetected = true, SelfTestStatus = "drift_detected", ActualTermsrvHash = actual ?? "", RecordedTermsrvHash = recorded };
        var accepted = AcceptInstallation(key, experimental ? "experimental" : "verified", actual);
        if (accepted != true)
            return GateState.Blocked(accepted == null ? "正在核实安装记录、Windows 重启和系统文件。"
                : "安装、重启或系统文件真实性核验未通过，请打开环境设置。", experimental);
        if (!experimental) return GateState.Standard();

        var receipt = ExperimentalReceipt.Read(receiptPath, actual, TermWrapHash, ZydisHash, prepared, boot, DateTimeOffset.UtcNow, revalidated);
        // Only the numerical version tuple and the identifier of the two pinned DLLs
        // enter the monitor, local receipt, exported diagnostic report or adaptation prompt.
        return new GateState("experimental", receipt?.Status ?? "pending", false, NumericVersion(Str("osBuild")),
            NumericVersion(readFileVersion(systemTermsrvPath)), actual, recorded, "TermWrap v0.7",
            Str("preparedAt")!, Str("boot")!, receipt?.SingleSeatVerified == true, receipt?.TwoSeatVerified == true,
            receipt?.VerifiedSessions.Length ?? 0, receipt?.VerifiedSessions ?? [], receipt?.VerifiedAt.ToString("O"),
            receipt?.FailureReason, key, Str("revalidatedAt"));
    }

    private static DateTimeOffset? Date(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind, out var timestamp) ? timestamp : null;

    private static string NumericVersion(string? value)
    {
        if (value == null || value.Length > 256) return "";
        string token = value.Split(' ', 2)[0];
        return Version.TryParse(token, out var version) ? version.ToString() : "";
    }

    private async Task<bool> InspectSafelyAsync(string mode, string hash)
    {
        try { return await inspectDeployment(mode, hash).ConfigureAwait(false); }
        catch { return false; }
    }

    private bool? AcceptInstallation(string key, string mode, string? hash)
    {
        if (key == acceptedDeployment) return true;
        if (hash == null || (key == declinedDeployment && Stopwatch.GetElapsedTime(lastDecline) < TimeSpan.FromSeconds(20)))
            return false;

        // The full helper can take seconds. Keep HTTP/UI available while the pool
        // stays closed. Consume a verdict only for the exact snapshot that started it.
        if (inspection is { IsCompleted: false }) return null;
        if (inspection == null || inspectingKey != key)
        {
            inspectingKey = key;
            inspection = InspectSafelyAsync(mode, hash);
            if (!inspection.IsCompleted) return null;
        }
        bool accepted = inspection.GetAwaiter().GetResult();
        inspection = null;
        inspectingKey = null;
        if (!accepted)
        {
            declinedDeployment = key;
            lastDecline = Stopwatch.GetTimestamp();
            return false;
        }
        declinedDeployment = null;
        acceptedDeployment = key;
        return true;
    }

    private void SaveReceiptLocked(GateState state, string status, bool singleSeatVerified, bool twoSeatVerified, int[] verifiedSessions, string? failureReason)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(receiptPath)!);
        var payload = new
        {
            schemaVersion = ExperimentalReceipt.SchemaVersion,
            installMode = "experimental",
            status,
            termsrvHash = state.ActualTermsrvHash,
            termsrvFileVersion = state.TermsrvFileVersion,
            osBuild = state.OsBuild,
            termWrapHash = TermWrapHash,
            zydisHash = ZydisHash,
            installPreparedAt = state.InstallPreparedAt,
            installBoot = state.InstallBoot,
            installRevalidatedAt = state.RevalidatedAt,
            verifiedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            singleSeatVerified,
            twoSeatVerified,
            verifiedSeatCount = verifiedSessions.Length,
            verifiedSessions,
            failureReason
        };
        string temp = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = PrivateFiles.CreateNew(temp))
            {
                JsonSerializer.Serialize(stream, payload, JsonOptions);
                stream.Flush(true);
            }
            File.Move(temp, receiptPath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string DisplayStatus(GateState state, int maxSeats) =>
        state.SelfTestStatus == "passed" && state.VerifiedSeatCount < maxSeats ? "capacity_pending" : state.SelfTestStatus;

    private object BuildSanitizedReport(GateState state, int maxSeats) => new
    {
        schemaVersion = 2,
        collectedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        readOnly = true,
        sanitized = true,
        excludes = new[] { "passwords", "mcpTokens", "leaseTokens", "uiTokens", "runtimePool", "userSid", "username", "screenshots" },
        compatibilityMode = state.Mode,
        selfTestStatus = DisplayStatus(state, maxSeats),
        requiredSeatCount = maxSeats,
        allocationGated = Reason(state, maxSeats) != null,
        driftDetected = state.DriftDetected,
        osBuild = state.OsBuild,
        termsrvFileVersion = state.TermsrvFileVersion,
        actualTermsrvHash = state.ActualTermsrvHash,
        recordedTermsrvHash = state.RecordedTermsrvHash,
        componentVersion = state.ComponentVersion,
        singleSeatVerified = state.SingleSeatVerified,
        twoSeatVerified = state.TwoSeatVerified,
        verifiedSeatCount = state.VerifiedSeatCount,
        verifiedAtUtc = state.VerifiedAtUtc,
        failureReason = state.FailureReason
    };

    private string BuildAdaptationPrompt(GateState state, int maxSeats)
    {
        var sb = new StringBuilder();
        sb.AppendLine(promptTemplate.Trim());
        sb.AppendLine();
        sb.AppendLine("--- 当前机器脱敏摘要（不含密码、令牌、SID 与用户名）---");
        sb.AppendLine("运行模式：" + state.Mode);
        sb.AppendLine("自测状态：" + DisplayStatus(state, maxSeats));
        sb.AppendLine($"已同时核验 {state.VerifiedSeatCount} 席，当前容量 {maxSeats} 席。");
        sb.AppendLine("系统版本：" + state.OsBuild);
        sb.AppendLine("termsrv.dll 版本：" + state.TermsrvFileVersion);
        sb.AppendLine("termsrv.dll SHA-256：" + state.ActualTermsrvHash);
        if (state.DriftDetected) sb.AppendLine("检测到 Windows 更新漂移：recordedTermsrvHash=" + state.RecordedTermsrvHash);
        if (!string.IsNullOrWhiteSpace(state.FailureReason)) sb.AppendLine("最近错误：" + state.FailureReason);
        return sb.ToString();
    }

    private static string LoadPromptTemplate()
    {
        using var stream = typeof(ExperimentalGate).Assembly.GetManifestResourceStream("AgentDesk.LocalAdaptationPrompt.zh-CN.txt");
        if (stream != null)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        return "请在我的本机 Windows 上协助排查或适配 AgentDesk 的多会话工位环境。";
    }

    private static string? FindBackendSetup(string? packageRoot)
    {
        var release = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        string? root = packageRoot ?? (release?.Name.Equals("release", StringComparison.OrdinalIgnoreCase) == true ? release.Parent?.FullName : null);
        if (root == null) return null;
        string setup = Path.Combine(root, "tools", "setup", "AgentDesk.BackendSetup.exe");
        return File.Exists(setup) ? setup : null;
    }

    private static bool InspectDeployment(string? executable, string mode, string hash)
    {
        if (executable == null) return false;
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        start.ArgumentList.Add("--inspect");
        using var process = Process.Start(start) ?? throw new IOException("无法核实安装。");
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(12000))
        {
            process.Kill(entireProcessTree: true);
            return false;
        }
        string json = output.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || json.Length > 65536) return false;
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12 });
        var plan = doc.RootElement;
        if (plan.GetProperty("schemaVersion").GetInt32() != 1 ||
            !string.Equals(plan.GetProperty("actualTermsrvHash").GetString(), hash, StringComparison.OrdinalIgnoreCase)) return false;
        if (mode == "restored") return plan.GetProperty("restoredAfterReboot").ValueKind == JsonValueKind.True;
        string flag = mode == "experimental" ? "experimentalDeploymentAccepted" : "verifiedDeploymentAccepted";
        return plan.GetProperty(flag).ValueKind == JsonValueKind.True;
    }

    private static bool InstalledSettingsMatch()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var server = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server");
        using var policy = machine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services");
        return Equals(server?.GetValue("fDenyTSConnections"), 0) && Equals(server?.GetValue("fSingleSessionPerUser"), 0) &&
            Equals(policy?.GetValue("fSingleSessionPerUser"), 0) && (policy?.GetValue("fDenyTSConnections") is null or 0);
    }

    private static string? ComputeSha256(string path)
    {
        try
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch { return null; }
    }

    private static string? ReadDllFileVersion(string path)
    {
        try { return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null; }
        catch { return null; }
    }

    private static string? ReadServiceDllFromRegistry()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TermService\Parameters");
        return key?.GetValue("ServiceDll") as string;
    }

    private sealed record GateState(
        string Mode,
        string SelfTestStatus,
        bool DriftDetected,
        string OsBuild,
        string TermsrvFileVersion,
        string ActualTermsrvHash,
        string RecordedTermsrvHash,
        string ComponentVersion,
        string InstallPreparedAt,
        string InstallBoot,
        bool SingleSeatVerified,
        bool TwoSeatVerified,
        int VerifiedSeatCount,
        int[] VerifiedSessions,
        string? VerifiedAtUtc,
        string? FailureReason,
        string? DeploymentKey = null,
        string? RevalidatedAt = null)
    {
        internal static GateState Blocked(string reason, bool experimental = false) => Standard() with
            { Mode = experimental ? "experimental" : "review", SelfTestStatus = "configuration_blocked", FailureReason = reason };
        internal static GateState Standard() => new("standard", "not_required", false, "", "", "", "", "", "", "", false, false, 0, [], null, null);
    }
}
