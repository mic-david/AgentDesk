namespace AgentDesk.Setup;

internal enum Provider { Windows, Legacy, Other, Unknown }

internal sealed record LegacyState(
    string Status,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? Boot,
    DateTimeOffset LastWrite,
    bool FingerprintMatches,
    bool ComponentsMatch = false,
    string? InstallMode = null,
    bool UserOptedExperimental = false,
    string? RecordedTermsrvHash = null,
    bool ExperimentalSelfTestPassed = false,
    string? ExperimentalSelfTestFailure = null);

internal sealed record HostFacts(
    string System,
    string Architecture,
    string InstallationType,
    string Edition,
    int Build,
    Provider Provider,
    LegacyState? Legacy,
    DateTimeOffset? CurrentBoot,
    DateTimeOffset ObservedAt,
    int? TerminalServerMode,
    int? AllowsConnections,
    int? SingleSession,
    int? DrainMode,
    int? ListenerPort,
    bool? ServiceRunning,
    string Runtime,
    int? NativeBuild = null,
    int? RegistryBuild = null,
    string? TermsrvFileVersion = null,
    string? TermsrvHash = null,
    bool TermsrvExists = false,
    bool TermsrvAuthentic = false,
    bool PolicyDeniesRdp = false);

internal sealed record Report(
    int SchemaVersion,
    string Status,
    string Title,
    string Detail,
    string NextStep,
    string System,
    string Runtime,
    string CredentialHint,
    string CompatibilityMode = "unknown",
    bool Experimental = false,
    bool SelfTestVerified = false,
    string? TermsrvFileVersion = null,
    string? TermsrvHash = null,
    int? NativeBuild = null,
    int? RegistryBuild = null,
    bool UpdateDrift = false);

internal static class Assessment
{
    internal static Report Evaluate(HostFacts facts)
    {
        Report Result(string status, string title, string detail, string nextStep,
            string mode = "unknown", bool experimental = false, bool selfTestVerified = false, bool updateDrift = false) =>
            new(1, status, title, detail, nextStep, facts.System + " · " + facts.Architecture, facts.Runtime,
                "进入新工位时，请在 Windows 凭据窗口输入当前账号的登录密码。Windows Hello PIN 不能代替该密码。环境检查不读取密码。",
                mode, experimental, selfTestVerified, facts.TermsrvFileVersion, facts.TermsrvHash,
                facts.NativeBuild, facts.RegistryBuild, updateDrift);

        Report Review(string detail, bool experimental = false, bool updateDrift = false, string? nextStep = null) =>
            Result("recoveryReview",
                updateDrift ? "Windows 更新导致会话文件变化，需要重新验证或恢复" : "需要核对已有远程桌面配置",
                detail,
                nextStep ?? "请打开首次配置窗口核对记录、导出诊断报告，或选择“恢复原始配置”。请保留现有工位和原始安装快照。",
                updateDrift ? "updateDrift" : "recoveryReview",
                experimental: experimental,
                updateDrift: updateDrift);

        if (facts.Provider == Provider.Unknown)
            return Result("unknown", "未能读取远程桌面服务配置", "当前进程未能确认 Windows 远程桌面服务提供程序。",
                "请管理员核对远程桌面服务的注册和读取权限。", "unknown");
        if (facts.Provider == Provider.Other)
            return Review("本机远程桌面服务使用第三方自定义提供程序，AgentDesk 无法确认它的来源或状态，不会覆盖该配置。");

        if (facts.Provider == Provider.Legacy)
        {
            var state = facts.Legacy;
            if (state is not { Status: "InstalledPendingReboot", PreparedAt: not null, Boot: not null })
                return Review("本机保留兼容后端配置，但安装记录缺失、未完成或与当前服务配置不一致。");

            bool isExperimental = state.InstallMode == "experimental" && state.UserOptedExperimental;
            bool isVerified = (state.InstallMode is null or "verified") && !state.UserOptedExperimental &&
                string.Equals(state.RecordedTermsrvHash, LocalChecks.HistoricalVerifiedHash, StringComparison.OrdinalIgnoreCase);
            if (!isExperimental && !isVerified)
                return Review("已有安装记录的 Windows 指纹不在已验证清单中，且未记录明确的实验性用户选择，已暂停使用并保留原快照。");

            if (facts.PolicyDeniesRdp)
                return Review("当前远程桌面策略不允许工位连接，请核对管理员策略。", experimental: isExperimental);
            if (facts.Architecture != "X64" || !facts.TermsrvExists || !facts.TermsrvAuthentic)
                return Review("当前系统架构或 Windows 会话文件未通过 x64 系统文件核验。", experimental: isExperimental);

            if (state.Boot.Value > state.PreparedAt.Value || state.PreparedAt.Value > facts.ObservedAt)
                return Review("安装记录的启动时间、登记时间与当前时钟的先后顺序不一致。", experimental: isExperimental);
            if (!state.FingerprintMatches)
            {
                if (state.ComponentsMatch)
                    return Review("Windows 更新改变了系统 termsrv.dll，原验证或实验记录已失效。原始配置快照已保留，未修改第三方或系统后续变更。",
                        experimental: isExperimental, updateDrift: true,
                        nextStep: "请打开 AgentDesk 首次配置窗口，选择“重新实验性登记”后重新自测，或选择“恢复原始配置”。");
                return Review("本机的后端组件或 Windows 远程桌面文件缺失、与安装记录不一致，或无法读取。", experimental: isExperimental);
            }
            if (facts.CurrentBoot is not { } current || current > facts.ObservedAt)
                return Review("未能核实本次 Windows 启动时间。请管理员检查本机 WMI 的读取权限与系统时钟。", experimental: isExperimental);
            // Both times come from Win32_OperatingSystem.LastBootUpTime. CIM clients
            // may represent the last fractional millisecond at different precision.
            if (current.ToUnixTimeMilliseconds() == state.Boot.Value.ToUnixTimeMilliseconds())
                return Result("restartPending",
                    isExperimental ? "实验性后端已登记，等待 Windows 重启" : "后端已登记，等待 Windows 重启",
                    "安装记录和当前 Windows 启动时间表明，配置登记后仍在同一次启动中。",
                    isExperimental
                        ? "请先保存所有桌面上的工作，再通过 Windows 手动重启。重新登录后打开 AgentDesk 完成本机自测。"
                        : "请先保存所有桌面上的工作，再通过 Windows 手动重启。重新登录后打开 AgentDesk。",
                    "restartPending", experimental: isExperimental);
            if (current > state.PreparedAt.Value)
            {
                if (isExperimental)
                {
                    if (state.ExperimentalSelfTestPassed)
                        return Result("experimentalConfigured",
                            "已启用实验性多会话环境（本机已自测）",
                            "本机运行经用户明确选择的实验性会话后端，当前 termsrv.dll 与安装记录一致且已通过本机自测。此标识保持为实验模式。",
                            "打开监控室即可使用工位池；如后续 Windows 更新导致失效，可重新验证或恢复原始配置。",
                            "experimentalVerified", experimental: true, selfTestVerified: true);

                    string failureDetail = string.IsNullOrWhiteSpace(state.ExperimentalSelfTestFailure)
                        ? "本机运行经用户明确选择的实验性会话后端，Windows 已在登记后重启。打开监控室可查看当前容量和对应的会话与画面验证状态。"
                        : "本机实验模式最近一次自测未通过。请在监控室查看具体失败原因。";
                    return Result("experimentalConfigured",
                        "已启用实验性多会话环境（待本机自测）",
                        failureDetail,
                        "请打开监控室先登录并运行本机自测；若失败可导出脱敏报告、复制适配提示词或恢复原始配置。",
                        "experimentalPendingSelfTest", experimental: true, selfTestVerified: false);
                }
                return Result("legacyConfigured", "已识别已验证的工位环境",
                    "本机保留已验证后端配置，Windows 已在安装登记后启动。该检查未连接工位。",
                    "打开监控室查看现有工位的实际连接状态。",
                    "verifiedConfigured");
            }
            return Review("本次 Windows 启动时间与安装记录的先后顺序不一致，请核对系统时钟和安装记录。", experimental: isExperimental);
        }

        if (facts.Legacy is { } previous)
        {
            if (previous.Status != "RestoredPendingReboot")
                return Review("已有安装记录与当前 Windows 原生服务配置不一致。");
            // Older snapshots retain the install boot time; the state file write
            // records completion of the restore on both old and new installations.
            if (facts.CurrentBoot is not { } boot || boot > facts.ObservedAt)
                return Review("已找到恢复记录，但未能核实本次 Windows 启动时间。请管理员核对本机 WMI 和系统时钟。");
            if (previous.Boot is not { } installedBoot || previous.PreparedAt is not { } prepared ||
                installedBoot > prepared || prepared > previous.LastWrite || previous.LastWrite > facts.ObservedAt ||
                boot.ToUnixTimeMilliseconds() < installedBoot.ToUnixTimeMilliseconds() || boot == previous.LastWrite)
                return Review("Windows 启动时间与恢复记录的先后顺序不一致，请核对系统时钟和安装记录。");
            if (boot < previous.LastWrite)
                return Result("restartPending", "原配置已还原，等待重启",
                    "远程桌面服务已登记为 Windows 原生提供程序，恢复记录晚于本次系统启动。",
                    "请保存工作并手动重启 Windows，再打开 AgentDesk。",
                    "restartPending");
        }

        if (facts.Architecture != "X64")
            return Result("unsupported", "此发行包需要 x64 Windows", "本机架构与工位组件不匹配。",
                "请在 x64 Windows 设备上打开此发行包。", "blocked");
        if (facts.PolicyDeniesRdp)
            return Result("unsupported", "组策略禁止远程桌面连接",
                "fDenyTSConnections 策略禁止远程桌面，或其值无法核实。",
                "请管理员核对组策略；可导出诊断报告或复制本地适配提示词。", "blocked");
        if (!facts.TermsrvExists || !facts.TermsrvAuthentic)
            return Result("unsupported", "无法核实 Windows 会话文件",
                "System32\\termsrv.dll 缺失，或未通过 Windows 系统文件签名与 x64 PE 核验。",
                "请先通过系统文件检查核实原版 Windows 文件，再重试。", "blocked");
        if (facts.TermsrvHash is not { Length: 64 } || !facts.TermsrvHash.All(Uri.IsHexDigit))
            return Result("unknown", "无法核实 Windows 会话文件指纹", "当前未取得有效的 termsrv.dll SHA-256。",
                "请在首次配置窗口查看只读检查结果。", "unknown");

        if (facts.TerminalServerMode == 1 && facts.ServiceRunning == true && facts.AllowsConnections == 1 &&
            facts.SingleSession == 0 && facts.DrainMode == 0 && facts.ListenerPort == 3389)
            return Result("nativeHostDetected", "已检测到 Windows 多会话主机",
                "会话主机允许远程连接与同账号多会话，并使用工位程序所需的监听端口。",
                "请管理员确认远程桌面授权和此账号的登录权，再在监控室创建工位。工位数量和可用性以实际登录结果为准。", "native");

        if (facts.InstallationType.Equals("Client", StringComparison.OrdinalIgnoreCase))
        {
            if (facts.TermsrvHash.Equals(LocalChecks.HistoricalVerifiedHash, StringComparison.OrdinalIgnoreCase))
                return Result("configurationRequired", "本机匹配已验证的独立工位配置",
                    "检测到与随包历史已验证配置完全匹配的 x64 Windows 客户端，尚未完成首次配置。",
                    "请在首次配置窗口确认并批准本机 UAC，完成后保存工作并手动重启 Windows。", "verifiedInstallable");
            return Result("unverifiedBuild", "当前 Windows 构建尚未验证（可实验性尝试）",
                "本机为 x64 Windows 客户端，已核实原版 termsrv.dll、服务提供程序与远程桌面策略。当前系统文件指纹尚无历史验证记录。",
                "可在首次配置窗口明确选择“实验性尝试”，或导出脱敏诊断报告并复制本地编程 Agent 适配提示词。未经确认不会修改系统配置。",
                "unverified");
        }

        if (facts.TerminalServerMode == 0 && facts.InstallationType.StartsWith("Server", StringComparison.OrdinalIgnoreCase))
            return Result("configurationRequired", "请先配置远程桌面会话主机", "Windows Server 当前使用远程管理模式。",
                "请服务器管理员部署远程桌面会话主机角色，配置适用的授权和可登录账号，再次打开 AgentDesk。", "configurationRequired");
        if (facts.TerminalServerMode != 1)
            return Result("unknown", "未能核实远程桌面会话主机角色", "Windows 未返回可核实的会话主机工作模式。",
                "请管理员在服务器管理器中检查远程桌面服务部署，并核对此账号的查询权限。", "unknown");
        if (facts.ServiceRunning == false || facts.AllowsConnections == 0 || facts.SingleSession == 1 || facts.DrainMode is 1 or 2 ||
            facts.ListenerPort is not null and not 3389)
            return Result("configurationRequired", "会话主机尚未满足工位登录条件",
                facts.ServiceRunning == false ? "Windows 远程桌面服务当前未运行。" :
                facts.AllowsConnections == 0 ? "当前主机不接受远程桌面连接。" :
                facts.SingleSession == 1 ? "当前会话策略限制每个账号只能使用一个会话。" :
                facts.DrainMode is 1 or 2 ? "主机正在等待已有会话退出，暂不接受新登录。" :
                    "当前监听端口与工位程序使用的本机 RDP 端口不匹配。",
                "请管理员核对主机策略与部署配置，再打开 AgentDesk 重新检查。", "configurationRequired");
        return Result("unknown", "未能完整读取会话主机配置", "运行状态、连接、账号会话策略、登录模式或监听端口仍有未确认的值。",
            "请管理员检查远程桌面主机策略和监听器，并核对此账号的读取权限。可导出报告并复制本地适配提示词。", "unknown");
    }
}
