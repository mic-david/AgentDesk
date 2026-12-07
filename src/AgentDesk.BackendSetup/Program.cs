using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// Compiled with the Windows .NET Framework compiler. No downloaded runtime is
// required to explain first-run prerequisites, run read-only inspection, export
// sanitized diagnostics, request Windows elevation, or restore original settings.
internal static class Program
{
    internal const string TargetHash = "78A3819896BD4A43D696E41A7E7610213E2B4E686D27D5B092869DBCB36910C7";
    internal const string ScriptHash = "200360E874DDCAF59E10360E800934BD0F594527D718A40A3BE052CF6D0F46A2";
    internal const string ManifestHash = "0A7D1CFFFF333A3FCF90C914B38D5B98A08873928393D83221E7A2C296D1FC23";
    internal const string TermWrapHash = "0D213D44A0FE0E6D174D81D7D986C29D306466F460E429B1B946D994F562A2D4";
    internal const string ZydisHash = "AFBDBAF38B8F2789731AB83700B1F4F0095056C3F073288CFE773A103DDBDF81";

    internal static readonly string[] Names = { "Backend.ps1", "backend-manifest.json", @"x64\TermWrap.dll", @"x64\Zydis.dll" };
    internal static readonly string[] Hashes = { ScriptHash, ManifestHash, TermWrapHash, ZydisHash };

    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
    private const string ServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string ListenerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
    private const string WindowsVersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    internal static string Root;
    internal static string Vendor { get { return String.IsNullOrEmpty(Root) ? null : Path.Combine(Root, "vendor", "termwrap"); } }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Root = FindRoot();
            if (args.SequenceEqual(new[] { "--inspect" }))
            {
                using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
                    output.WriteLine(new JavaScriptSerializer().Serialize(Inspect()));
                return 0;
            }
            if (args.Length == 2 && args[0] == "--export-report")
            {
                var report = BuildSanitizedReport(Inspect());
                string outPath = Path.GetFullPath(args[1]);
                File.WriteAllText(outPath, FormatJson(report), new UTF8Encoding(false));
                return 0;
            }
            if (args.Length == 2 && args[0] == "--stage-install")
                return Stage("Install", args[1]);
            if (args.Length == 2 && args[0] == "--stage-install-experimental")
                return Stage("InstallExperimental", args[1]);
            if (args.Length == 2 && args[0] == "--stage-revalidate-experimental")
                return Stage("RevalidateExperimental", args[1]);
            if (args.Length == 2 && args[0] == "--stage-restore")
                return Stage("Restore", args[1]);
            if (args.Length != 0) return 2;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var window = new SetupWindow()) { Application.Run(window); return window.Result; }
        }
        catch (Exception error)
        {
            if (!args.Contains("--inspect"))
                MessageBox.Show(error.Message, "AgentDesk · 首次配置", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }

    private static string FindRoot()
    {
        var location = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        var current = new DirectoryInfo(location);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "vendor", "termwrap", "backend-manifest.json")) ||
                File.Exists(Path.Combine(current.FullName, "vendor", "termwrap", "Backend.ps1")))
                return current.FullName;
            current = current.Parent;
        }
        // Fallback for recovery when the install payload directory is missing:
        // tools\setup\AgentDesk.BackendSetup.exe -> two levels up.
        var setupDir = new DirectoryInfo(location);
        if (setupDir.Name.Equals("setup", StringComparison.OrdinalIgnoreCase) &&
            setupDir.Parent != null && setupDir.Parent.Name.Equals("tools", StringComparison.OrdinalIgnoreCase) &&
            setupDir.Parent.Parent != null)
            return setupDir.Parent.Parent.FullName;
        return location;
    }

    private static bool IsHex64(string value)
    {
        return !String.IsNullOrEmpty(value) && value.Length == 64 && value.All(Uri.IsHexDigit);
    }

    private static string Hash(FileStream file)
    {
        file.Position = 0;
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "");
    }

    private static void OrdinaryPath(string path)
    {
        for (var current = Path.GetFullPath(path); !String.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("首次配置不接受重解析点路径，请解压到普通的本地文件夹。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void CheckHandle(FileStream file, bool allowSystemHardLinks)
    {
        FileDetails details;
        if (!GetFileInformationByHandle(file.SafeFileHandle, out details) || details.Links == 0 ||
            (!allowSystemHardLinks && details.Links != 1) ||
            (details.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("文件链接或文件类型不符合后端维护要求。");
    }

    private static FileStream OpenCheckedFile(string path)
    {
        OrdinaryPath(path);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            string systemDll = Path.Combine(Environment.SystemDirectory, "termsrv.dll");
            CheckHandle(file, String.Equals(Path.GetFullPath(path), systemDll, StringComparison.OrdinalIgnoreCase));
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OSVERSIONINFOW
    {
        public int Size, Major, Minor, Build, Platform;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string ServicePack;
    }

    [DllImport("ntdll.dll", CharSet = CharSet.Unicode)]
    private static extern int RtlGetVersion(ref OSVERSIONINFOW version);

    private static int[] ReadNativeOsVersion()
    {
        try
        {
            var info = new OSVERSIONINFOW { Size = Marshal.SizeOf(typeof(OSVERSIONINFOW)) };
            if (RtlGetVersion(ref info) == 0) return new[] { info.Major, info.Minor, info.Build };
        }
        catch { }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(IntPtr hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

    private static bool IsX64Machine()
    {
        if (!Environment.Is64BitOperatingSystem) return false;
        try
        {
            ushort processMachine, nativeMachine;
            if (IsWow64Process2(Process.GetCurrentProcess().Handle, out processMachine, out nativeMachine))
                return nativeMachine == 0x8664; // IMAGE_FILE_MACHINE_AMD64
        }
        catch { }
        return false;
    }

    private static bool CheckInstalledComponent(string directory, string filename, string expectedHash)
    {
        try
        {
            string full = Path.Combine(directory, filename);
            using (var file = OpenCheckedFile(full))
                return file.Length > 0 && file.Length <= 2 * 1024 * 1024 &&
                    ProtectedAccess(file.GetAccessControl()) && String.Equals(Hash(file), expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool InstalledRegistryMatchesExpected(string wrapper)
    {
        try
        {
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                var svc = ReadRegistryRecord(machine, ServiceKey, "ServiceDll");
                var deny = ReadRegistryRecord(machine, ServerKey, "fDenyTSConnections");
                var single = ReadRegistryRecord(machine, ServerKey, "fSingleSessionPerUser");
                var polSingle = ReadRegistryRecord(machine, PolicyKey, "fSingleSessionPerUser");
                return SameRecord(svc, new RegRecord { Path = ServiceKey, Name = "ServiceDll", Exists = true, Kind = "ExpandString", Value = wrapper }) &&
                       SameRecord(deny, new RegRecord { Path = ServerKey, Name = "fDenyTSConnections", Exists = true, Kind = "DWord", Value = 0 }) &&
                       SameRecord(single, new RegRecord { Path = ServerKey, Name = "fSingleSessionPerUser", Exists = true, Kind = "DWord", Value = 0 }) &&
                       SameRecord(polSingle, new RegRecord { Path = PolicyKey, Name = "fSingleSessionPerUser", Exists = true, Kind = "DWord", Value = 0 });
            }
        }
        catch { return false; }
    }

    internal sealed class PlanInputs
    {
        internal bool PackageValid;
        internal string PackageError;
        internal bool IsX64;
        internal bool TermsrvExists;
        internal bool TermsrvAuthentic;
        internal string ActualTermsrvHash;
        internal string TermsrvFileVersion;
        internal bool PolicyBlocksRdp;
        internal bool ProviderInstalled;
        internal bool ProviderNative;
        internal bool SnapshotFileExists;
        internal Snapshot SavedSnapshot;
        internal bool InstalledComponentsValid;
        internal bool InstalledRegistryMatches;
        internal bool RebootedAfterRestore;
        internal bool RebootedAfterInstall;
        internal string OsSummary;
        internal Dictionary<string, object> NativeWindows;
        internal Dictionary<string, object> RegistryWindows;
    }

    internal static Dictionary<string, object> EvaluatePlan(PlanInputs input)
    {
        bool supportedBuild = input.IsX64 && input.TermsrvExists && input.TermsrvAuthentic &&
            String.Equals(input.ActualTermsrvHash, TargetHash, StringComparison.OrdinalIgnoreCase);
        bool validSnapshot = input.SavedSnapshot != null;
        bool restored = validSnapshot && input.SavedSnapshot.Status == "RestoredPendingReboot";
        bool installedSnapshot = validSnapshot && input.SavedSnapshot.Status == "InstalledPendingReboot";
        bool snapshotBlocksNewInstall = input.SnapshotFileExists && !input.RebootedAfterRestore;
        bool currentMatchesSnapshot = validSnapshot && !String.IsNullOrEmpty(input.ActualTermsrvHash) &&
            String.Equals(input.ActualTermsrvHash, input.SavedSnapshot.TermsrvHash, StringComparison.OrdinalIgnoreCase);

        string installMode = "none";
        bool userOptedExperimental = false;
        if (validSnapshot)
        {
            if (String.Equals(input.SavedSnapshot.InstallMode, "experimental", StringComparison.OrdinalIgnoreCase) &&
                input.SavedSnapshot.UserOptedExperimental)
            {
                installMode = "experimental";
                userOptedExperimental = true;
            }
            else if (String.Equals(input.SavedSnapshot.InstallMode, "verified", StringComparison.OrdinalIgnoreCase) ||
                (String.IsNullOrEmpty(input.SavedSnapshot.InstallMode) &&
                 String.Equals(input.SavedSnapshot.TermsrvHash, TargetHash, StringComparison.OrdinalIgnoreCase)))
            {
                installMode = "verified";
            }
            else
            {
                installMode = "legacy";
            }
        }

        bool hardPrereqsMet = input.PackageValid && input.IsX64 && input.TermsrvExists && input.TermsrvAuthentic &&
            IsHex64(input.ActualTermsrvHash) && !input.PolicyBlocksRdp;
        bool canInstall = hardPrereqsMet && supportedBuild && input.ProviderNative && !snapshotBlocksNewInstall;
        bool canExperimentalInstall = hardPrereqsMet && !supportedBuild && input.ProviderNative && !snapshotBlocksNewInstall;
        bool windowsUpdateDrift = input.ProviderInstalled && installedSnapshot && input.InstalledComponentsValid && !currentMatchesSnapshot;
        bool canRevalidateExperimental = hardPrereqsMet && windowsUpdateDrift && input.InstalledRegistryMatches;
        // Restore MUST NOT depend on verified Windows build whitelist or vendor install payload.
        bool canRestore = (input.ProviderInstalled || input.ProviderNative) && validSnapshot && !restored;

        bool deploymentReady = hardPrereqsMet && input.ProviderInstalled && input.InstalledComponentsValid &&
            input.InstalledRegistryMatches && input.RebootedAfterInstall && installedSnapshot && currentMatchesSnapshot && canRestore;
        bool verifiedDeploymentAccepted = deploymentReady && supportedBuild && installMode == "verified";
        bool experimentalDeploymentAccepted = deploymentReady && installMode == "experimental" && userOptedExperimental;

        var blockers = new List<string>();
        if (!input.PackageValid) blockers.Add(String.IsNullOrEmpty(input.PackageError) ? "随包会话组件校验失败。" : input.PackageError);
        if (!input.IsX64) blockers.Add("当前系统不是 x64 Windows，与工位后端架构不匹配。");
        if (!input.TermsrvExists) blockers.Add("未找到系统文件 System32\\termsrv.dll。");
        else if (!input.TermsrvAuthentic) blockers.Add("System32\\termsrv.dll 未通过 Windows 系统文件签名与 x64 PE 真实性校验。");
        if (input.PolicyBlocksRdp) blockers.Add("组策略禁止远程桌面连接，或 fDenyTSConnections 的类型或数值无法识别，请管理员核对。");
        if (!input.ProviderInstalled && !input.ProviderNative) blockers.Add("远程桌面服务已使用第三方自定义提供程序，不能覆盖。");
        if (input.ProviderInstalled && !input.InstalledComponentsValid) blockers.Add("ProgramData\\MultiSessionSeat 中的已安装组件缺失或校验不通过。");
        if (input.ProviderInstalled && !input.InstalledRegistryMatches) blockers.Add("四项已登记的服务或会话策略与安装记录不一致。");
        if (input.ProviderInstalled && (!validSnapshot || !installedSnapshot)) blockers.Add("已登记独立会话组件，但受保护的安装记录缺失或处于中断状态。");
        if (input.ProviderNative && input.SnapshotFileExists && !validSnapshot) blockers.Add("检测到无法验证的旧安装记录，请保留现场并人工核对。");

        string category;
        string reason;
        if (restored && !input.RebootedAfterRestore)
        {
            category = "restart_pending";
            reason = "上次还原原始配置已登记，请先保存工作并正常重启 Windows，再重新打开 AgentDesk。";
        }
        else if (hardPrereqsMet && input.ProviderInstalled && installedSnapshot && input.InstalledComponentsValid && input.InstalledRegistryMatches && currentMatchesSnapshot && !input.RebootedAfterInstall)
        {
            category = "restart_pending";
            reason = installMode == "experimental"
                ? "实验性会话组件已登记，尚未重启 Windows。请保存工作并正常重启后，在 AgentDesk 内完成本机自测。"
                : "独立会话组件已登记，尚未重启 Windows。请保存工作并正常重启后再打开 AgentDesk。";
        }
        else if (verifiedDeploymentAccepted)
        {
            category = "verified_ready";
            reason = "已登记并匹配历史已验证的独立会话配置；正常启动会继续核验状态，无需重复安装。";
        }
        else if (experimentalDeploymentAccepted)
        {
            category = "experimental_ready";
            reason = "已登记实验性独立会话配置（与当前系统 termsrv.dll 指纹一致）。重启后须在 AgentDesk 内通过本机自测才开放任务分配，可随时恢复原始配置。";
        }
        else if (windowsUpdateDrift)
        {
            category = "windows_update_drift";
            reason = canRevalidateExperimental
                ? "检测到 Windows 更新导致 termsrv.dll 发生变化，原实验验证已失效。原始配置快照已保留；可选择“重新实验性登记”后重新自测，或“恢复原始配置”。"
                : "检测到 Windows 更新导致 termsrv.dll 变化，且当前服务配置或组件存在额外变更。已保留原始快照，请先核对或恢复原始配置。";
        }
        else if (input.ProviderInstalled || (input.ProviderNative && input.SnapshotFileExists && !input.RebootedAfterRestore))
        {
            category = "recovery_review";
            reason = blockers.Count > 0 ? String.Join(" ", blockers) : "上次配置中断或记录与当前服务配置不一致，请先恢复原始配置并保留安装记录。";
        }
        else if (canInstall)
        {
            category = "verified_installable";
            reason = "本机与历史已验证的兼容配置精确匹配，可以进行一次性的首次配置。";
        }
        else if (canExperimentalInstall)
        {
            category = "unverified_experimental_eligible";
            reason = "当前 Windows 构建未在历史已验证清单内，但 x64 架构、系统 termsrv.dll 真实性、服务提供程序、组件完整性和策略条件均满足。未知构建不等于不支持；你可以明确选择“实验性尝试”，或导出诊断报告并复制本地适配提示词。";
        }
        else
        {
            category = "blocked";
            reason = blockers.Count > 0 ? String.Join(" ", blockers) : "当前环境不满足独立工位配置条件，已阻止安装。";
        }

        return new Dictionary<string, object>
        {
            { "schemaVersion", 1 },
            { "canInstall", canInstall },
            { "canExperimentalInstall", canExperimentalInstall },
            { "canRevalidateExperimental", canRevalidateExperimental },
            { "canRestore", canRestore },
            { "snapshotFingerprint", validSnapshot ? input.SavedSnapshot.ContentHash : "" },
            { "restoredAfterReboot", restored && input.ProviderNative && input.RebootedAfterRestore },
            { "installed", input.ProviderInstalled },
            { "packageValid", input.PackageValid },
            { "supportedBuild", supportedBuild },
            { "verifiedBuild", supportedBuild },
            { "experimentalEligible", canExperimentalInstall },
            { "installMode", installMode },
            { "userOptedExperimental", userOptedExperimental },
            { "currentTermsrvMatchesSnapshot", currentMatchesSnapshot },
            { "installedComponentsValid", input.InstalledComponentsValid },
            { "experimentalDeploymentAccepted", experimentalDeploymentAccepted },
            { "verifiedDeploymentAccepted", verifiedDeploymentAccepted },
            { "windowsUpdateDrift", windowsUpdateDrift },
            { "compatibilityCategory", category },
            { "actualTermsrvHash", input.ActualTermsrvHash ?? "" },
            { "verifiedProfileHash", TargetHash },
            { "termsrvFileVersion", input.TermsrvFileVersion ?? "" },
            { "termsrvAuthentic", input.TermsrvAuthentic },
            { "osSummary", input.OsSummary ?? "" },
            { "nativeWindows", input.NativeWindows },
            { "registryWindows", input.RegistryWindows },
            { "blockingReasons", blockers.ToArray() },
            { "reason", reason },
            { "requiresAdministrator", true },
            { "restartIsManual", true }
        };
    }

    internal static Dictionary<string, object> Inspect()
    {
        bool packageValid = true;
        string packageError = "";
        try
        {
            if (String.IsNullOrEmpty(Vendor)) throw new IOException("发行包缺少会话组件目录。");
            for (int i = 0; i < Names.Length; i++)
            {
                var path = Path.Combine(Vendor, Names[i]);
                using (var file = OpenCheckedFile(path))
                    if (!String.Equals(Hash(file), Hashes[i], StringComparison.OrdinalIgnoreCase))
                        throw new IOException("会话组件校验失败：" + Names[i]);
            }
        }
        catch (Exception error)
        {
            packageValid = false;
            packageError = error.Message;
        }

        var systemDll = Path.Combine(Environment.SystemDirectory, "termsrv.dll");
        var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MultiSessionSeat");
        var wrapper = Path.Combine(baseDir, "TermWrap.dll");
        var snapshotPath = Path.Combine(baseDir, "state.json");

        string provider = "";
        bool policyBlocksRdp = true;
        var regWindows = new Dictionary<string, object>();
        try
        {
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                using (var key = machine.OpenSubKey(ServiceKey))
                    provider = key == null ? null : key.GetValue("ServiceDll") as string;
                using (var pol = machine.OpenSubKey(PolicyKey))
                {
                    object deny = pol == null ? null : pol.GetValue("fDenyTSConnections");
                    policyBlocksRdp = deny != null && (!(deny is int) || (int)deny != 0);
                }
                using (var ver = machine.OpenSubKey(WindowsVersionKey))
                    foreach (var name in new[] { "ProductName", "EditionID", "InstallationType", "DisplayVersion", "CurrentBuildNumber", "UBR" })
                        regWindows[name] = ver == null ? null : ver.GetValue(name);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is IOException)
        { /* Installation checks fail closed. Snapshot recovery is evaluated independently. */ }

        int[] nativeVer = ReadNativeOsVersion();
        var nativeDict = nativeVer != null
            ? new Dictionary<string, object> { { "major", nativeVer[0] }, { "minor", nativeVer[1] }, { "build", nativeVer[2] } }
            : null;

        bool termsrvExists = File.Exists(systemDll);
        string actualHash = "";
        string termsrvVersion = "";
        bool termsrvAuthentic = false;
        if (termsrvExists)
        {
            try
            {
                using (var file = OpenCheckedFile(systemDll))
                {
                    actualHash = Hash(file);
                    termsrvVersion = FileVersionInfo.GetVersionInfo(systemDll).FileVersion ?? "";
                    termsrvAuthentic = WindowsSystemBinary.IsAuthentic(systemDll);
                }
            }
            catch { termsrvAuthentic = false; }
        }

        string edition = Convert.ToString(regWindows.ContainsKey("EditionID") ? regWindows["EditionID"] : "");
        string regBuildStr = Convert.ToString(regWindows.ContainsKey("CurrentBuildNumber") ? regWindows["CurrentBuildNumber"] : "");
        string ubrStr = Convert.ToString(regWindows.ContainsKey("UBR") ? regWindows["UBR"] : "");
        string displayVersion = Convert.ToString(regWindows.ContainsKey("DisplayVersion") ? regWindows["DisplayVersion"] : "");
        bool isX64 = IsX64Machine();
        string osPart;
        if (nativeVer != null)
        {
            string regSuffix = !String.IsNullOrEmpty(regBuildStr) && regBuildStr != nativeVer[2].ToString(CultureInfo.InvariantCulture)
                ? "（注册表 " + regBuildStr + "." + ubrStr + "）"
                : (!String.IsNullOrEmpty(ubrStr) ? "." + ubrStr : "");
            osPart = String.Format(CultureInfo.InvariantCulture, "Windows {0} {1}.{2}.{3}{4}", edition, nativeVer[0], nativeVer[1], nativeVer[2], regSuffix);
        }
        else
        {
            osPart = String.Format(CultureInfo.InvariantCulture, "Windows {0} {1}.{2}", edition, regBuildStr, ubrStr);
        }
        if (!String.IsNullOrEmpty(displayVersion)) osPart += " (" + displayVersion + ")";
        string osSummary = osPart + " · " + (isX64 ? "X64" : "Non-X64");

        bool providerInstalled = String.Equals(provider, wrapper, StringComparison.OrdinalIgnoreCase);
        bool providerNative = String.Equals(provider, systemDll, StringComparison.OrdinalIgnoreCase);
        var saved = TrustedSnapshot(snapshotPath, systemDll);
        bool installedComponentsValid = providerInstalled &&
            CheckInstalledComponent(baseDir, "TermWrap.dll", TermWrapHash) &&
            CheckInstalledComponent(baseDir, "Zydis.dll", ZydisHash);
        bool installedRegistryMatches = providerInstalled && InstalledRegistryMatchesExpected(wrapper);

        bool rebootedAfterRestore = false;
        bool rebootedAfterInstall = false;
        if (saved != null && saved.InstalledBoot.HasValue && saved.Prepared.HasValue &&
            saved.InstalledBoot.Value <= saved.Prepared.Value)
        {
            var boot = ReadWindowsBootTime();
            var now = DateTimeOffset.UtcNow;
            if (saved.Status == "RestoredPendingReboot" && saved.Prepared.Value <= saved.Written)
                rebootedAfterRestore = RebootedAfterRestore(boot, saved.Written, now);
            else if (saved.Status == "InstalledPendingReboot" && boot.HasValue && boot.Value <= now)
                rebootedAfterInstall = boot.Value.ToUnixTimeMilliseconds() != saved.InstalledBoot.Value.ToUnixTimeMilliseconds() &&
                    boot.Value > saved.Prepared.Value;
        }

        return EvaluatePlan(new PlanInputs
        {
            PackageValid = packageValid,
            PackageError = packageError,
            IsX64 = isX64,
            TermsrvExists = termsrvExists,
            TermsrvAuthentic = termsrvAuthentic,
            ActualTermsrvHash = actualHash,
            TermsrvFileVersion = termsrvVersion,
            PolicyBlocksRdp = policyBlocksRdp,
            ProviderInstalled = providerInstalled,
            ProviderNative = providerNative,
            SnapshotFileExists = File.Exists(snapshotPath),
            SavedSnapshot = saved,
            InstalledComponentsValid = installedComponentsValid,
            InstalledRegistryMatches = installedRegistryMatches,
            RebootedAfterRestore = rebootedAfterRestore,
            RebootedAfterInstall = rebootedAfterInstall,
            OsSummary = osSummary,
            NativeWindows = nativeDict,
            RegistryWindows = regWindows
        });
    }

    internal sealed class RegRecord
    {
        internal string Path, Name, Kind;
        internal bool Exists;
        internal object Value;
    }

    internal sealed class Snapshot
    {
        internal string Status;
        internal string InstallMode;
        internal bool UserOptedExperimental;
        internal string TermsrvHash, ContentHash;
        internal DateTimeOffset Written;
        internal DateTimeOffset? Prepared, InstalledBoot;
        internal List<RegRecord> Original;
        internal Dictionary<string, object> Raw;
    }

    private static readonly HashSet<string> MachineWriters = new HashSet<string>(StringComparer.Ordinal) {
        "S-1-5-18", "S-1-5-32-544", "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" };

    private static bool ProtectedAccess(FileSystemSecurity security)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl == null) return false;
        const FileSystemRights writes = FileSystemRights.WriteData | FileSystemRights.AppendData |
            FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        bool ownerLimited = false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            string identity = rule.IdentityReference.Value;
            if ((rule.FileSystemRights & writes) != 0 && !MachineWriters.Contains(identity)) return false;
            if (identity == "S-1-3-4" && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (rule.FileSystemRights & writes) == 0) ownerLimited = true;
        }
        // The directory establishes who can create children. On a leaf in a trusted
        // directory an effective read-only OWNER RIGHTS ACE removes implicit WRITE_DAC.
        return MachineWriters.Contains(security.GetOwner(typeof(SecurityIdentifier)).Value) ||
            (security is FileSecurity && ownerLimited);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDetails
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileDetails details);

    private static object Field(Dictionary<string, object> record, string name)
    {
        object value;
        return record.TryGetValue(name, out value) ? value : null;
    }

    private static DateTimeOffset? Timestamp(Dictionary<string, object> value, string name)
    {
        DateTimeOffset time;
        return DateTimeOffset.TryParse(Field(value, name) as string, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
            out time) ? time : (DateTimeOffset?)null;
    }

    private static Snapshot TrustedSnapshot(string path, string nativeDll)
    {
        try
        {
            OrdinaryPath(path);
            string directory = Path.GetDirectoryName(path);
            if (!File.Exists(path) || !ProtectedAccess(Directory.GetAccessControl(directory))) return null;
            string text, contentHash;
            DateTime written;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                FileDetails details;
                if (file.Length == 0 || file.Length > 32768 || !ProtectedAccess(file.GetAccessControl()) ||
                    !GetFileInformationByHandle(file.SafeFileHandle, out details) || details.Links != 1 ||
                    (details.Attributes & (uint)FileAttributes.ReparsePoint) != 0) return null;
                written = DateTime.FromFileTimeUtc(((long)(uint)details.Written.dwHighDateTime << 32) |
                    (uint)details.Written.dwLowDateTime);
                contentHash = Hash(file);
                file.Position = 0;
                using (var reader = new StreamReader(file, new UTF8Encoding(false, true))) text = reader.ReadToEnd();
            }
            var value = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
            if (value == null || !Object.Equals(Field(value, "version"), 1)) return null;
            var status = Field(value, "status") as string;
            if (!new[] { "Prepared", "InstalledPendingReboot", "Restoring", "RestoredPendingReboot" }.Contains(status)) return null;
            string wrapper = Path.Combine(directory, "TermWrap.dll");
            if (!String.Equals(Field(value, "wrapper") as string, wrapper, StringComparison.OrdinalIgnoreCase)) return null;
            var hash = Field(value, "termsrvHash") as string;
            if (!IsHex64(hash)) return null;

            object rawMode = Field(value, "installMode");
            string installMode = null;
            if (rawMode != null)
            {
                installMode = rawMode as string;
                if (installMode != "verified" && installMode != "experimental") return null;
            }
            object rawOpted = Field(value, "userOptedExperimental");
            bool opted = false;
            if (rawOpted != null)
            {
                if (!(rawOpted is bool)) return null;
                opted = (bool)rawOpted;
            }
            if (installMode == "experimental" && !opted) return null;
            if (installMode == "verified" && opted) return null;
            object rawActual = Field(value, "actualTermsrvHash");
            if (rawActual != null)
            {
                var actualStr = rawActual as string;
                if (!IsHex64(actualStr) || !String.Equals(actualStr, hash, StringComparison.OrdinalIgnoreCase)) return null;
            }

            var records = Field(value, "original") as IList;
            if (records == null || records.Count != 4) return null;
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ServiceKey + "|ServiceDll",
                ServerKey + "|fDenyTSConnections",
                ServerKey + "|fSingleSessionPerUser",
                PolicyKey + "|fSingleSessionPerUser"
            };
            var parsedRecords = new List<RegRecord>();
            foreach (var raw in records)
            {
                var record = raw as Dictionary<string, object>;
                if (record == null || !(Field(record, "exists") is bool)) return null;
                string recPath = Field(record, "path") as string;
                string recName = Field(record, "name") as string;
                string key = recPath + "|" + recName;
                if (!allowed.Remove(key)) return null;
                bool exists = (bool)record["exists"];
                var kind = Field(record, "kind") as string;
                var original = Field(record, "value");
                if (key.EndsWith("|ServiceDll", StringComparison.OrdinalIgnoreCase))
                {
                    if (!exists || (kind != "String" && kind != "ExpandString") || !(original is string)) return null;
                    string service = kind == "ExpandString" ? Environment.ExpandEnvironmentVariables((string)original) : (string)original;
                    if (!String.Equals(service, nativeDll, StringComparison.OrdinalIgnoreCase)) return null;
                }
                else if (!exists)
                {
                    if (Field(record, "kind") != null || original != null) return null;
                }
                else if (kind == "DWord")
                {
                    if (!(original is int) && !(original is long)) return null;
                    var number = Convert.ToInt64(original);
                    if (number < Int32.MinValue || number > Int32.MaxValue) return null;
                    original = (int)number;
                }
                else if ((kind != "String" && kind != "ExpandString") || !(original is string)) return null;

                parsedRecords.Add(new RegRecord { Path = recPath, Name = recName, Exists = exists, Kind = kind, Value = original });
            }
            return new Snapshot
            {
                Status = status,
                InstallMode = installMode,
                UserOptedExperimental = opted,
                TermsrvHash = hash.ToUpperInvariant(),
                ContentHash = contentHash,
                Written = written,
                Prepared = Timestamp(value, "preparedAt"),
                InstalledBoot = Timestamp(value, "boot"),
                Original = parsedRecords,
                Raw = value
            };
        }
        catch { return null; }
    }

    private static bool RebootedAfterRestore(DateTimeOffset? boot, DateTimeOffset written, DateTimeOffset observedAt)
    {
        return boot.HasValue && written < boot.Value && boot.Value <= observedAt;
    }

    private static DateTimeOffset? ReadWindowsBootTime()
    {
        var read = System.Threading.Tasks.Task.Run<DateTimeOffset?>(delegate
        {
            try
            {
                using (var query = new ManagementObjectSearcher(@"root\cimv2", "SELECT LastBootUpTime FROM Win32_OperatingSystem"))
                using (var result = query.Get())
                    foreach (ManagementObject row in result)
                    using (row)
                    {
                        var value = row["LastBootUpTime"] as string;
                        int minutes;
                        DateTime local;
                        if (value == null || value.Length != 25 || (value[21] != '+' && value[21] != '-') ||
                            !Int32.TryParse(value.Substring(22), NumberStyles.None, CultureInfo.InvariantCulture, out minutes) || minutes > 840 ||
                            !DateTime.TryParseExact(value.Substring(0, 21), "yyyyMMddHHmmss.ffffff", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out local)) return null;
                        return new DateTimeOffset(local, TimeSpan.FromMinutes(value[21] == '-' ? -minutes : minutes)).ToUniversalTime();
                    }
            }
            catch (Exception error) when (error is ManagementException || error is COMException ||
                error is UnauthorizedAccessException || error is System.Security.SecurityException || error is ArgumentException) { }
            return null;
        });
        return read.Wait(TimeSpan.FromSeconds(4)) ? read.Result : null;
    }

    private static RegRecord ReadRegistryRecord(RegistryKey machine, string path, string name)
    {
        using (var key = machine.OpenSubKey(path))
        {
            if (key == null || !key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase))
                return new RegRecord { Path = path, Name = name, Exists = false };
            var kind = key.GetValueKind(name).ToString();
            var val = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return new RegRecord { Path = path, Name = name, Exists = true, Kind = kind, Value = val };
        }
    }

    private static bool SameRecord(RegRecord left, RegRecord right)
    {
        if (left.Exists != right.Exists) return false;
        if (!left.Exists) return true;
        if (!String.Equals(left.Kind, right.Kind, StringComparison.Ordinal)) return false;
        if (left.Kind == "DWord") return Convert.ToInt32(left.Value, CultureInfo.InvariantCulture) == Convert.ToInt32(right.Value, CultureInfo.InvariantCulture);
        return String.Equals(Convert.ToString(left.Value), Convert.ToString(right.Value), StringComparison.Ordinal);
    }

    private static RegRecord InstalledRecordFor(RegRecord original, string wrapper)
    {
        if (original.Path.Equals(ServiceKey, StringComparison.OrdinalIgnoreCase) &&
            original.Name.Equals("ServiceDll", StringComparison.OrdinalIgnoreCase))
            return new RegRecord { Path = ServiceKey, Name = "ServiceDll", Exists = true, Kind = "ExpandString", Value = wrapper };
        return new RegRecord { Path = original.Path, Name = original.Name, Exists = true, Kind = "DWord", Value = 0 };
    }

    private static void WriteRegistryRecord(RegistryKey machine, RegRecord record)
    {
        using (var key = record.Exists ? machine.CreateSubKey(record.Path) : machine.OpenSubKey(record.Path, true))
        {
            if (!record.Exists)
            {
                if (key != null) key.DeleteValue(record.Name, false);
            }
            else
            {
                var kind = (RegistryValueKind)Enum.Parse(typeof(RegistryValueKind), record.Kind);
                object val = kind == RegistryValueKind.DWord ? (object)Convert.ToInt32(record.Value, CultureInfo.InvariantCulture) : record.Value;
                key.SetValue(record.Name, val, kind);
            }
        }
        var actual = ReadRegistryRecord(machine, record.Path, record.Name);
        if (!SameRecord(actual, record)) throw new IOException("注册表回读不一致：" + record.Path + " / " + record.Name);
    }

    private static void SaveStateAtomic(string baseDir, string stateFile, Dictionary<string, object> stateObj)
    {
        string temp = Path.Combine(baseDir, "state-" + Guid.NewGuid().ToString("N") + ".tmp");
        byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(stateObj));
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!ProtectedAccess(stream.GetAccessControl())) throw new IOException("临时快照的权限不安全。");
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            OrdinaryPath(stateFile);
            if (File.Exists(stateFile)) File.Replace(temp, stateFile, null);
            else File.Move(temp, stateFile);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Trusted C# restore fallback: restores the exact 4 original registry records
    // from protected ProgramData\MultiSessionSeat\state.json even if the vendor
    // install payload or Backend.ps1 is absent or corrupted.
    private static int RestoreNativeFallback(string expectedSnapshotHash)
    {
        string systemDll = Path.Combine(Environment.SystemDirectory, "termsrv.dll");
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MultiSessionSeat");
        using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            RestoreOriginalRegistry(machine, baseDir, systemDll, expectedSnapshotHash);
        MessageBox.Show("原始配置已恢复。请先保存所有桌面的工作，然后正常重启 Windows。", "AgentDesk · 等待重启",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 4;
    }

    private static void RestoreOriginalRegistry(RegistryKey machine, string baseDir, string systemDll, string expectedSnapshotHash)
    {
        string wrapper = Path.Combine(baseDir, "TermWrap.dll");
        string stateFile = Path.Combine(baseDir, "state.json");
        OrdinaryPath(baseDir);
        if (!Directory.Exists(baseDir) || !ProtectedAccess(Directory.GetAccessControl(baseDir)))
            throw new IOException("受保护的后端目录不可用或权限不安全。");
        string lockPath = Path.Combine(baseDir, ".install.lock");
        OrdinaryPath(lockPath);
        using (var lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            CheckHandle(lockFile, false);
            if (!ProtectedAccess(lockFile.GetAccessControl())) throw new IOException("维护锁的权限不安全。");
            var saved = TrustedSnapshot(stateFile, systemDll);
            if (saved == null) throw new IOException("未找到可验证的原始配置快照，无法恢复。");
            if (!IsHex64(expectedSnapshotHash) || !String.Equals(expectedSnapshotHash, saved.ContentHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("确认后原始快照发生变化，请重新打开配置窗口核对。");
            if (saved.Status == "RestoredPendingReboot") throw new IOException("已恢复原始配置，请检查重启状态。");
            var changes = new List<RegRecord>();
            foreach (var record in saved.Original)
            {
                var current = ReadRegistryRecord(machine, record.Path, record.Name);
                if (SameRecord(current, record)) continue;
                if (!SameRecord(current, InstalledRecordFor(record, wrapper)))
                    throw new IOException("检测到配置被安装器之外的程序修改，已保留现场：" + record.Path + " / " + record.Name);
                changes.Add(record);
            }
            saved.Raw["status"] = "Restoring";
            SaveStateAtomic(baseDir, stateFile, saved.Raw);
            foreach (var record in changes)
            {
                var current = ReadRegistryRecord(machine, record.Path, record.Name);
                if (SameRecord(current, record)) continue;
                if (!SameRecord(current, InstalledRecordFor(record, wrapper)))
                    throw new IOException("恢复过程中配置发生变化，已保留快照。");
                WriteRegistryRecord(machine, record);
            }
            foreach (var record in saved.Original)
                if (!SameRecord(ReadRegistryRecord(machine, record.Path, record.Name), record))
                    throw new IOException("恢复完成核验时发现外部变更，请保留快照并检查。");
            saved.Raw["status"] = "RestoredPendingReboot";
            SaveStateAtomic(baseDir, stateFile, saved.Raw);
        }
    }

    private static int Stage(string action, string approvedHash)
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 3;
        int result;
        var files = new List<FileStream>();
        try
        {
            if (action == "Restore") return RestoreNativeFallback(approvedHash);

            if (!IsHex64(approvedHash)) throw new IOException("缺少有效的目标 termsrv.dll 哈希参数，拒绝配置。");
            if (String.IsNullOrEmpty(Vendor)) throw new IOException("发行包缺少会话组件目录。");
            for (int i = 0; i < Names.Length; i++)
            {
                var path = Path.Combine(Vendor, Names[i]);
                var file = OpenCheckedFile(path);
                files.Add(file);
                if (!String.Equals(Hash(file), Hashes[i], StringComparison.OrdinalIgnoreCase))
                    throw new IOException("会话组件在打开时校验失败：" + Names[i]);
            }

            string systemDll = Path.Combine(Environment.SystemDirectory, "termsrv.dll");
            var nativeFile = OpenCheckedFile(systemDll);
            files.Add(nativeFile);
            string liveHash = Hash(nativeFile);
            if (!String.Equals(liveHash, approvedHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("提权前后系统 termsrv.dll 发生变化，已拒绝本次配置。请重新检查环境。");

            var plan = Inspect();
            string requiredKey = action == "Install" ? "canInstall"
                : action == "InstallExperimental" ? "canExperimentalInstall"
                : "canRevalidateExperimental";
            if (!(bool)plan[requiredKey]) throw new IOException(Convert.ToString(plan["reason"]));

            result = RunApprovedFiles(files, action, liveHash);
        }
        finally { foreach (var file in files) file.Dispose(); }

        string notice = action == "RevalidateExperimental"
            ? "已更新实验记录。请重新打开 AgentDesk 并完成本机自测。"
            : "配置已登记。请保存所有桌面的工作，然后手动重启 Windows。";
        MessageBox.Show(notice, "AgentDesk · 首次配置", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return result;
    }

    private static int RunApprovedFiles(IList<FileStream> files, string action, string systemHash)
    {
        // PowerShell opens its script and manifest by name. Execute a private copy of the
        // verified bytes so a changed portable directory cannot redirect that second lookup.
        string parent = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        OrdinaryPath(parent);
        string stage = Path.Combine(parent, "AgentDesk-Maintenance-" + Guid.NewGuid().ToString("N"));
        string arch = Path.Combine(stage, "x64");
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
        Directory.CreateDirectory(stage, security);
        try
        {
            OrdinaryPath(stage);
            if (!ProtectedAccess(Directory.GetAccessControl(stage))) throw new IOException("暂存目录未通过权限校验。");
            Directory.CreateDirectory(arch);
            for (int i = 0; i < Names.Length; i++)
            {
                string destination = Path.Combine(stage, Names[i]);
                files[i].Position = 0;
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    files[i].CopyTo(output);
                using (var copy = OpenCheckedFile(destination))
                    if (!String.Equals(Hash(copy), Hashes[i], StringComparison.OrdinalIgnoreCase))
                        throw new IOException("暂存组件未通过哈希校验：" + Names[i]);
            }
            return RunFixedBackendScript(Path.Combine(stage, "Backend.ps1"), action, systemHash);
        }
        finally
        {
            // Delete only the known files created for this invocation.
            foreach (var name in Names)
            {
                string file = Path.Combine(stage, name);
                if (File.Exists(file)) File.Delete(file);
            }
            if (Directory.Exists(arch)) Directory.Delete(arch);
            Directory.Delete(stage);
        }
    }

    private static int RunFixedBackendScript(string scriptPath, string action, string expectedTermsrvHash)
    {
        var powerShellHome = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0");
        var start = new ProcessStartInfo(Path.Combine(powerShellHome, "powershell.exe"));
        start.WorkingDirectory = Environment.SystemDirectory;
        start.EnvironmentVariables["PSModulePath"] = Path.Combine(powerShellHome, "Modules");
        var argBuilder = new StringBuilder();
        argBuilder.Append("-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"").Append(scriptPath).Append("\" -Action ").Append(action);
        if (!String.IsNullOrEmpty(expectedTermsrvHash))
            argBuilder.Append(" -ExpectedTermsrvHash ").Append(expectedTermsrvHash);
        start.Arguments = argBuilder.ToString();
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.WindowStyle = ProcessWindowStyle.Hidden;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;
        using (var process = Process.Start(start))
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            System.Threading.Tasks.Task.WaitAll(stdout, stderr);
            int expectedCode = action == "RevalidateExperimental" ? 0 : 4;
            if (process.ExitCode != expectedCode)
                throw new IOException("配置未完成，未自动重启或停止服务。请保留安装记录。\n" + SanitizeText(stderr.Result));
            return expectedCode;
        }
    }

    private static string SanitizeText(string text)
    {
        if (String.IsNullOrEmpty(text)) return "";
        string result = text;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!String.IsNullOrEmpty(profile)) result = result.Replace(profile, "<user-profile>");
        string user = Environment.UserName;
        if (!String.IsNullOrEmpty(user) && user.Length > 1) result = result.Replace(user, "<user>");
        return result.Length > 2000 ? result.Substring(0, 2000) : result;
    }

    private static string KnownText(object value, params string[] choices)
    {
        string text = value as string;
        return choices.Contains(text, StringComparer.Ordinal) ? text : "unknown";
    }

    private static int? ReportNumber(object value)
    {
        int number;
        if (value is int) number = (int)value;
        else if (!(value is string) || !Int32.TryParse((string)value, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return null;
        return number >= 0 && number <= 9999999 ? (int?)number : null;
    }

    private static string ReportVersion(object value)
    {
        var match = Regex.Match(value as string ?? "", @"^([0-9]{1,5}(?:\.[0-9]{1,5}){3})(?:\s|$)");
        return match.Success ? match.Groups[1].Value : "";
    }

    private static object ReportDword(RegistryKey key, string name)
    {
        if (key == null || !key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase) ||
            key.GetValueKind(name) != RegistryValueKind.DWord) return null;
        object value = key.GetValue(name);
        return value is int ? value : null;
    }

    private static string ReportProvider(string value)
    {
        if (String.IsNullOrEmpty(value)) return "unknown";
        if (String.Equals(value, Path.Combine(Environment.SystemDirectory, "termsrv.dll"), StringComparison.OrdinalIgnoreCase)) return "native";
        string wrapper = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MultiSessionSeat", "TermWrap.dll");
        return String.Equals(value, wrapper, StringComparison.OrdinalIgnoreCase) ? "agentdesk" : "other";
    }

    private static Dictionary<string, object> PublicPlan(Dictionary<string, object> plan)
    {
        var summary = new Dictionary<string, object>();
        foreach (string flag in new[] { "canInstall", "canExperimentalInstall", "canRevalidateExperimental", "canRestore",
            "restoredAfterReboot", "installed", "packageValid", "supportedBuild", "verifiedBuild", "experimentalEligible",
            "userOptedExperimental", "currentTermsrvMatchesSnapshot", "installedComponentsValid", "experimentalDeploymentAccepted",
            "verifiedDeploymentAccepted", "windowsUpdateDrift", "termsrvAuthentic" })
            summary[flag] = Object.Equals(Field(plan, flag), true);

        var category = KnownText(Field(plan, "compatibilityCategory"), "verified_installable", "unverified_experimental_eligible",
            "windows_update_drift", "experimental_ready", "verified_ready", "restart_pending", "recovery_review", "blocked");
        summary["compatibilityCategory"] = category;
        summary["installMode"] = KnownText(Field(plan, "installMode"), "none", "legacy", "verified", "experimental");
        string hash = Field(plan, "actualTermsrvHash") as string;
        summary["actualTermsrvHash"] = IsHex64(hash) ? hash.ToUpperInvariant() : "";
        summary["termsrvFileVersion"] = ReportVersion(Field(plan, "termsrvFileVersion"));
        var kernel = Field(plan, "nativeWindows") as Dictionary<string, object> ?? new Dictionary<string, object>();
        var native = new Dictionary<string, object>();
        foreach (string field in new[] { "major", "minor", "build" }) native[field] = ReportNumber(Field(kernel, field));
        summary["nativeWindows"] = native;

        var os = Field(plan, "registryWindows") as Dictionary<string, object> ?? new Dictionary<string, object>();
        var release = Field(os, "DisplayVersion") as string ?? "";
        var registry = new Dictionary<string, object> {
            { "EditionID", KnownText(Field(os, "EditionID"), "Core", "CoreSingleLanguage", "CoreN", "Professional", "ProfessionalN",
                "ProfessionalWorkstation", "Enterprise", "EnterpriseS", "EnterpriseN", "Education", "ServerStandard", "ServerDatacenter") },
            { "InstallationType", KnownText(Field(os, "InstallationType"), "Client", "Server", "Server Core") },
            { "DisplayVersion", Regex.IsMatch(release, @"\A[0-9]{2}H[12]\z") ? release : "" },
            { "CurrentBuildNumber", ReportNumber(Field(os, "CurrentBuildNumber")) },
            { "UBR", ReportNumber(Field(os, "UBR")) }
        };
        summary["registryWindows"] = registry;
        summary["osSummary"] = String.Format(CultureInfo.InvariantCulture, "Windows {0} {1}.{2}.{3} ({4})",
            registry["EditionID"], native["major"], native["minor"], native["build"], registry["DisplayVersion"]);
        return summary;
    }

    internal static Dictionary<string, object> BuildSanitizedReport(Dictionary<string, object> plan)
    {
        var terminalServer = new Dictionary<string, object>();
        var groupPolicy = new Dictionary<string, object>();
        var listener = new Dictionary<string, object>();
        string provider = "unknown";
        try
        {
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                using (var svc = machine.OpenSubKey(ServiceKey))
                    provider = ReportProvider(svc == null ? null : svc.GetValue("ServiceDll") as string);
                using (var ts = machine.OpenSubKey(ServerKey))
                using (var gp = machine.OpenSubKey(PolicyKey))
                    foreach (string field in new[] { "fDenyTSConnections", "fSingleSessionPerUser" })
                    {
                        terminalServer[field] = ReportDword(ts, field);
                        groupPolicy[field] = ReportDword(gp, field);
                    }
                using (var l = machine.OpenSubKey(ListenerKey))
                    listener["PortNumber"] = ReportDword(l, "PortNumber");
            }
        }
        catch { }

        string kernelVersion = "";
        try { kernelVersion = ReportVersion(FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "kernel32.dll")).FileVersion); } catch { }
        var safe = PublicPlan(plan);
        return new Dictionary<string, object>
        {
            { "schemaVersion", 2 }, { "collectedAt", DateTimeOffset.UtcNow.ToString("o") }, { "readOnly", true }, { "sanitized", true },
            { "excludes", new[] { "passwords", "mcpTokens", "leaseTokens", "uiTokens", "runtimePool", "userSid", "username", "screenshots" } },
            { "osSummary", safe["osSummary"] }, { "nativeWindows", safe["nativeWindows"] }, { "registryWindows", safe["registryWindows"] },
            { "termsrv", new Dictionary<string, object> {
                { "fileVersion", safe["termsrvFileVersion"] }, { "sha256", safe["actualTermsrvHash"] },
                { "authentic", safe["termsrvAuthentic"] }, { "matchesHistoricalVerifiedProfile", safe["supportedBuild"] }
            }},
            { "kernel32FileVersion", kernelVersion }, { "serviceProvider", provider }, { "terminalServer", terminalServer },
            { "groupPolicy", groupPolicy }, { "listener", listener }, { "backendInspection", safe }
        };
    }

    internal static string BuildAdaptationPrompt(Dictionary<string, object> plan, string exportedReportFile)
    {
        string template = null;
        if (!String.IsNullOrEmpty(Root))
        {
            string templatePath = Path.Combine(Root, "docs", "setup", "local-adaptation-prompt.zh-CN.txt");
            if (File.Exists(templatePath))
            {
                try { template = File.ReadAllText(templatePath, Encoding.UTF8); } catch { }
            }
        }
        if (String.IsNullOrWhiteSpace(template))
        {
            template = "请在我的本机 Windows 上协助排查或适配 AgentDesk 的多会话工位环境。\r\n" +
                "1. 先查看本机 AgentDesk 目录、随包源码或适配文档，以及导出的脱敏诊断报告（AgentDesk-Compatibility-Report.json）。\r\n" +
                "2. 不要修改磁盘上的 Windows DLL，不要读取或转发密码、令牌或 SID，不要自动注销或重启现有会话。\r\n" +
                "3. 保持默认两席、独立 WTS 会话隔离、直接原生接管、关闭工位真正释放资源及可恢复原始配置。";
        }
        var sb = new StringBuilder();
        sb.AppendLine(template.Trim());
        sb.AppendLine();
        sb.AppendLine("--- 当前机器脱敏摘要（不含密码、令牌、SID 与用户名）---");
        var safe = PublicPlan(plan);
        sb.AppendLine("系统版本：" + Convert.ToString(safe["osSummary"]));
        sb.AppendLine("termsrv.dll 版本：" + Convert.ToString(safe["termsrvFileVersion"]));
        sb.AppendLine("termsrv.dll SHA-256：" + Convert.ToString(safe["actualTermsrvHash"]));
        sb.AppendLine("兼容分类：" + Convert.ToString(safe["compatibilityCategory"]));
        if (!String.IsNullOrEmpty(exportedReportFile)) sb.AppendLine("已导出兼容性报告，请选取本机保存的报告文件。");
        return sb.ToString();
    }

    private static string FormatJson(object obj)
    {
        // Compact valid JSON output with UTF-8 friendly structure.
        return new JavaScriptSerializer().Serialize(obj);
    }

    private sealed class SetupWindow : Form
    {
        internal int Result;
        private readonly Label heading = new Label();
        private readonly TextBox summaryBox = new TextBox();
        private readonly Label detail = new Label();
        private readonly Button install = new Button();
        private readonly Button experimental = new Button();
        private readonly Button restore = new Button();
        private readonly Button exportReport = new Button();
        private readonly Button copyPrompt = new Button();
        private readonly Button close = new Button();
        private Dictionary<string, object> currentPlan;
        private string lastExportedFile;
        private bool busy;

        internal SetupWindow()
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            Text = "AgentDesk · 首次配置与兼容性检查";
            ClientSize = new Size(710, 470);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9F);

            heading.Font = new Font(Font.FontFamily, 15F, FontStyle.Bold);
            heading.Location = new Point(24, 20);
            heading.Size = new Size(662, 32);

            summaryBox.Location = new Point(24, 62);
            summaryBox.Size = new Size(662, 235);
            summaryBox.Multiline = true;
            summaryBox.ReadOnly = true;
            summaryBox.ScrollBars = ScrollBars.Vertical;
            summaryBox.BackColor = SystemColors.Window;
            summaryBox.BorderStyle = BorderStyle.FixedSingle;

            detail.Text = "管理员操作仅按固定可审查计划执行：启用远程桌面、登记受保护组件和四项固定策略并备份原值。\n" +
                "不替换磁盘上的 Windows DLL，不修改防火墙规则，不自动停止服务、注销或重启；密码仅在本机 Windows 原生窗口输入。\n" +
                "实验模式重启后须先通过本机自测才会开放任务分配，且随时可恢复原始配置。";
            detail.Location = new Point(24, 308);
            detail.Size = new Size(662, 58);

            install.Text = "配置独立工位";
            install.Location = new Point(24, 376);
            install.Size = new Size(148, 32);

            experimental.Text = "实验性尝试";
            experimental.Location = new Point(182, 376);
            experimental.Size = new Size(158, 32);

            restore.Text = "恢复原始配置";
            restore.Location = new Point(350, 376);
            restore.Size = new Size(140, 32);

            exportReport.Text = "导出诊断报告";
            exportReport.Location = new Point(24, 418);
            exportReport.Size = new Size(148, 32);

            copyPrompt.Text = "复制适配提示词";
            copyPrompt.Location = new Point(182, 418);
            copyPrompt.Size = new Size(158, 32);

            close.Text = "关闭";
            close.Location = new Point(586, 418);
            close.Size = new Size(100, 32);

            close.Click += delegate { Close(); };
            install.Click += delegate { Elevate("Install"); };
            experimental.Click += delegate
            {
                bool revalidate = currentPlan != null && (bool)currentPlan["canRevalidateExperimental"];
                Elevate(revalidate ? "RevalidateExperimental" : "InstallExperimental");
            };
            restore.Click += delegate { Elevate("Restore"); };
            exportReport.Click += delegate { ExportReport(); };
            copyPrompt.Click += delegate { CopyPrompt(); };

            Controls.AddRange(new Control[] { heading, summaryBox, detail, install, experimental, restore, exportReport, copyPrompt, close });
            FormClosing += delegate (object sender, FormClosingEventArgs e) { if (busy) e.Cancel = true; };
            RefreshPlan(null);
        }

        private void RefreshPlan(string prefixMessage)
        {
            currentPlan = Inspect();
            string category = Convert.ToString(currentPlan["compatibilityCategory"]);
            if (category == "verified_installable") heading.Text = "准备两个独立工位（已验证构建）";
            else if (category == "unverified_experimental_eligible") heading.Text = "当前 Windows 构建未验证（可实验性尝试）";
            else if (category == "windows_update_drift") heading.Text = "Windows 更新后需要重新验证或恢复";
            else if (category == "experimental_ready") heading.Text = "实验性多会话环境已登记";
            else if (category == "verified_ready") heading.Text = "已验证的独立工位环境已就绪";
            else if (category == "restart_pending") heading.Text = "配置或还原已登记，等待手动重启";
            else heading.Text = "本机环境存在阻断项或配置冲突";

            bool canInstall = (bool)currentPlan["canInstall"];
            bool canExp = (bool)currentPlan["canExperimentalInstall"];
            bool canReval = (bool)currentPlan["canRevalidateExperimental"];
            bool canRestore = (bool)currentPlan["canRestore"];

            install.Enabled = canInstall;
            experimental.Enabled = canExp || canReval;
            experimental.Text = canReval ? "重新实验性登记" : "实验性尝试";
            restore.Enabled = canRestore;

            var sb = new StringBuilder();
            if (!String.IsNullOrEmpty(prefixMessage))
            {
                sb.AppendLine(prefixMessage);
                sb.AppendLine();
            }
            sb.AppendLine("【检查结论】");
            sb.AppendLine(Convert.ToString(currentPlan["reason"]));
            sb.AppendLine();
            sb.AppendLine("【本机检测详情】");
            sb.AppendLine("系统版本：" + Convert.ToString(currentPlan["osSummary"]));
            var nat = currentPlan["nativeWindows"] as Dictionary<string, object>;
            if (nat != null)
                sb.AppendLine(String.Format(CultureInfo.InvariantCulture, "内核实际版本 (RtlGetVersion)：{0}.{1}.{2}", nat["major"], nat["minor"], nat["build"]));
            sb.AppendLine("termsrv.dll 版本：" + Convert.ToString(currentPlan["termsrvFileVersion"]));
            sb.AppendLine("termsrv.dll 真实性校验：" + ((bool)currentPlan["termsrvAuthentic"] ? "通过（有效 Windows 系统文件签名）" : "未通过"));
            sb.AppendLine("termsrv.dll SHA-256：" + Convert.ToString(currentPlan["actualTermsrvHash"]));
            sb.AppendLine("历史已验证配置匹配：" + ((bool)currentPlan["supportedBuild"] ? "是" : "否（未知构建不等于不支持）"));
            sb.AppendLine("当前记录模式：" + Convert.ToString(currentPlan["installMode"]));
            var blockers = currentPlan["blockingReasons"] as string[];
            if (blockers != null && blockers.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【阻断与核对项】");
                foreach (var b in blockers) sb.AppendLine("- " + b);
            }
            sb.AppendLine();
            sb.AppendLine("默认容量为两席，首次进入时请在 Windows 原生窗口输入当前账号密码。");
            summaryBox.Text = sb.ToString();
            summaryBox.SelectionStart = 0;
            summaryBox.SelectionLength = 0;
        }

        private void ExportReport()
        {
            try
            {
                var plan = Inspect();
                var report = BuildSanitizedReport(plan);
                using (var dialog = new SaveFileDialog())
                {
                    dialog.Title = "导出脱敏兼容性诊断报告";
                    dialog.Filter = "JSON 报告 (*.json)|*.json";
                    dialog.FileName = "AgentDesk-Compatibility-Report.json";
                    dialog.InitialDirectory = String.IsNullOrEmpty(Root) ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop) : Root;
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    File.WriteAllText(dialog.FileName, FormatJson(report), new UTF8Encoding(false));
                    lastExportedFile = dialog.FileName;
                    MessageBox.Show("脱敏诊断报告已导出至：\n" + dialog.FileName + "\n\n报告已排除密码、令牌、账号 SID、用户名与桌面截图。",
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("导出报告失败：" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void CopyPrompt()
        {
            try
            {
                var plan = Inspect();
                string prompt = BuildAdaptationPrompt(plan, lastExportedFile);
                Clipboard.SetText(prompt);
                MessageBox.Show("已复制本地编程 Agent 适配提示词到剪贴板。\n可直接粘贴给本机编程 Agent，结合当前目录与导出的脱敏报告排查。",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("复制适配提示词失败：" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async void Elevate(string action)
        {
            var plan = Inspect();
            string expectedHash = Convert.ToString(plan["actualTermsrvHash"]);
            string explanation;
            string stageArgs;
            if (action == "Install")
            {
                explanation = "将申请本机管理员权限（UAC），登记已验证的会话组件与四项固定策略，并完整备份原值。\n配置完成后需要你保存工作并手动重启 Windows。";
                stageArgs = "--stage-install " + expectedHash;
            }
            else if (action == "InstallExperimental")
            {
                explanation = "你正在明确选择【实验性尝试】当前未验证的 Windows 构建。\n\n" +
                    "本次管理员操作将：\n" +
                    "1. 仅记录本机真实 termsrv.dll 指纹与实验模式（不修改磁盘上的 Windows DLL）；\n" +
                    "2. 登记受保护的 TermWrap/Zydis 组件并备份原服务与策略；\n" +
                    "3. 不自动停止服务、不注销会话、不自动重启；\n" +
                    "4. 你手动重启 Windows 后，须在 AgentDesk 内通过本机自测才会开放任务分配。\n\n" +
                    "如果本机测试失败，可随时点击“恢复原始配置”撤销全部变更。";
                stageArgs = "--stage-install-experimental " + expectedHash;
            }
            else if (action == "RevalidateExperimental")
            {
                explanation = "检测到 Windows 更新修改了系统 termsrv.dll。将申请管理员权限，仅更新实验记录为当前真实 termsrv.dll 指纹，完整保留原始配置快照，不覆盖其他系统更改。\n更新后须在 AgentDesk 内重新完成本机自测。";
                stageArgs = "--stage-revalidate-experimental " + expectedHash;
            }
            else
            {
                explanation = "将申请本机管理员权限（UAC），根据受保护快照恢复安装前记录的服务提供程序与会话策略。\n恢复后需要你保存工作并手动重启 Windows。";
                stageArgs = "--stage-restore " + Convert.ToString(plan["snapshotFingerprint"]);
            }

            if (MessageBox.Show(explanation + "\n\n确认现在继续？", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            install.Enabled = experimental.Enabled = restore.Enabled = false;
            busy = true;
            ControlBox = false;
            string lastError = null;
            try
            {
                var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, stageArgs)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var process = Process.Start(start))
                {
                    await System.Threading.Tasks.Task.Run(delegate { process.WaitForExit(); });
                    Result = process.ExitCode;
                }
                int expectedExit = action == "RevalidateExperimental" ? 0 : 4;
                if (Result != expectedExit)
                {
                    lastError = "操作未完成或已取消；现有安装记录与系统原配置已保留。如需排查，可点击“导出诊断报告”或“复制适配提示词”。";
                }
                else if (action == "RevalidateExperimental")
                {
                    RefreshPlan("已针对当前 Windows 构建重新登记实验记录。请关闭此窗口并重新打开 AgentDesk 完成本机自测。");
                    return;
                }
                else
                {
                    RefreshPlan("配置已登记。请保存所有工作并正常重启 Windows，然后再次打开 AgentDesk。");
                    install.Enabled = experimental.Enabled = restore.Enabled = false;
                    return;
                }
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                lastError = error.NativeErrorCode == 1223 ? "已取消管理员授权，未修改系统配置。" : error.Message;
            }
            finally
            {
                busy = false;
                ControlBox = true;
                int expectedExit = action == "RevalidateExperimental" ? 0 : 4;
                if (Result != expectedExit) RefreshPlan(lastError);
            }
        }
    }
}
