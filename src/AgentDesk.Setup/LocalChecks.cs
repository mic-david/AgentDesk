using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using AgentDesk.Compatibility;

namespace AgentDesk.Setup;

internal static class LocalChecks
{
    internal const string HistoricalVerifiedHash = "78A3819896BD4A43D696E41A7E7610213E2B4E686D27D5B092869DBCB36910C7";
    internal const string TermWrapHash = "0D213D44A0FE0E6D174D81D7D986C29D306466F460E429B1B946D994F562A2D4";
    internal const string ZydisHash = "AFBDBAF38B8F2789731AB83700B1F4F0095056C3F073288CFE773A103DDBDF81";

    private const string WindowsVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string ServiceParameters = @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
    private const string PolicyParameters = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string Listener = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";

    internal static HostFacts Read()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var version = machine.OpenSubKey(WindowsVersion);
        string StringValue(string name) => version?.GetValue(name)?.ToString() ?? "";
        string edition = StringValue("EditionID"), installationType = StringValue("InstallationType");
        string displayVersion = StringValue("DisplayVersion"), ubr = StringValue("UBR");
        int.TryParse(StringValue("CurrentBuildNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out int registryBuild);

        int[]? nativeVersion = ReadNativeOsVersion();
        int? nativeBuild = nativeVersion != null && nativeVersion[2] > 0 ? nativeVersion[2] : null;
        int effectiveBuild = nativeBuild ?? registryBuild;

        string architecture = ReadNativeArchitecture();
        string nativeDll = Path.Combine(Environment.SystemDirectory, "termsrv.dll");
        bool termsrvExists = File.Exists(nativeDll) && (File.GetAttributes(nativeDll) & FileAttributes.ReparsePoint) == 0;
        string? termsrvFileVersion = null;
        string? termsrvHash = null;
        bool termsrvAuthentic = false;
        if (termsrvExists)
        {
            try
            {
                termsrvFileVersion = FileVersionInfo.GetVersionInfo(nativeDll).FileVersion;
                using var dllStream = File.OpenRead(nativeDll);
                termsrvHash = Convert.ToHexString(SHA256.HashData(dllStream));
                termsrvAuthentic = WindowsSystemBinary.IsAuthentic(nativeDll);
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                termsrvAuthentic = false;
            }
        }

        string osBase;
        if (nativeVersion != null && nativeBuild.HasValue)
        {
            string regPart = registryBuild > 0 && registryBuild != nativeBuild.Value
                ? $"（注册表 {registryBuild}.{ubr}）"
                : (!string.IsNullOrEmpty(ubr) ? "." + ubr : "");
            osBase = $"Windows {edition} {nativeVersion[0]}.{nativeVersion[1]}.{nativeBuild.Value}{regPart}";
        }
        else
        {
            osBase = $"Windows {edition} {registryBuild}.{ubr}";
        }
        if (!string.IsNullOrWhiteSpace(displayVersion)) osBase += $" ({displayVersion})";
        string operatingSystem = string.IsNullOrWhiteSpace(termsrvFileVersion)
            ? osBase
            : $"{osBase} / termsrv {termsrvFileVersion.Split(' ')[0]}";

        string legacyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MultiSessionSeat");
        string legacyDll = Path.Combine(legacyDir, "TermWrap.dll");
        Provider provider;
        using (var parameters = machine.OpenSubKey(ServiceParameters))
        {
            string? path = parameters?.GetValue("ServiceDll") as string;
            provider = string.IsNullOrWhiteSpace(path) ? Provider.Unknown :
                path.Equals(nativeDll, StringComparison.OrdinalIgnoreCase) ? Provider.Windows :
                path.Equals(legacyDll, StringComparison.OrdinalIgnoreCase) ? Provider.Legacy : Provider.Other;
        }

        bool policyDeniesRdp = false;
        using (var policy = machine.OpenSubKey(PolicyParameters))
        {
            object? deny = policy?.GetValue("fDenyTSConnections");
            policyDeniesRdp = PolicyBlocksRdp(deny);
        }

        var observedAt = DateTimeOffset.UtcNow;
        var legacy = ReadLegacyState(legacyDir, nativeDll, termsrvHash, provider, observedAt);
        DateTimeOffset? boot = null;
        if (legacy != null && provider is Provider.Legacy or Provider.Windows)
        {
            try { boot = Task.Run(ReadBootTime).WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is TimeoutException || IsReadFailure(ex)) { }
        }
        int? role = null, accepts = null, single = null, drain = null, port = null;
        bool? serviceRunning = null;
        if (provider == Provider.Windows && architecture == "X64")
        {
            // Access to the TS WMI namespace may be denied by policy. Fail closed and
            // bound the delay even if COM cannot reach the local WMI provider.
            var query = Task.Run(ReadHostSettings);
            try
            {
                (role, accepts, single, drain, serviceRunning) = query.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is TimeoutException || IsReadFailure(ex)) { }
            using var listener = machine.OpenSubKey(Listener);
            port = listener?.GetValue("PortNumber") as int?;
        }
        return new(operatingSystem, architecture, installationType, edition, effectiveBuild, provider, legacy,
            boot, observedAt, role, accepts, single, drain, port, serviceRunning, ReadRuntime(),
            nativeBuild, registryBuild > 0 ? registryBuild : null, termsrvFileVersion, termsrvHash,
            termsrvExists, termsrvAuthentic, policyDeniesRdp);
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

    private static int[]? ReadNativeOsVersion()
    {
        try
        {
            var info = new OSVERSIONINFOW { Size = Marshal.SizeOf<OSVERSIONINFOW>() };
            if (RtlGetVersion(ref info) == 0) return [info.Major, info.Minor, info.Build];
        }
        catch { }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(IntPtr hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

    private static string ReadNativeArchitecture()
    {
        try
        {
            if (IsWow64Process2(Process.GetCurrentProcess().Handle, out _, out ushort nativeMachine))
            {
                return nativeMachine switch
                {
                    0x8664 => "X64",
                    0xAA64 => "Arm64",
                    0x014C => "X86",
                    _ => RuntimeInformation.OSArchitecture.ToString()
                };
            }
        }
        catch { }
        return RuntimeInformation.OSArchitecture.ToString();
    }

    internal static bool PolicyBlocksRdp(object? value) => value != null && !Equals(value, 0);

    private static DateTimeOffset? ReadBootTime()
    {
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: false);
        if (locatorType == null) return null;
        dynamic locator = Activator.CreateInstance(locatorType)!;
        dynamic os = locator.ConnectServer(".", @"root\cimv2");
        foreach (dynamic row in os.ExecQuery("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
        {
            string? value = row.Properties_.Item("LastBootUpTime").Value as string;
            return ParseWmiBootTime(value);
        }
        return null;
    }

    internal static DateTimeOffset? ParseWmiBootTime(string? value)
    {
        // DMTF datetime ends in a signed UTC offset measured in minutes.
        if (value is not { Length: 25 } || value[21] is not ('+' or '-') ||
            !int.TryParse(value.AsSpan(22), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) || minutes > 840 ||
            !DateTime.TryParseExact(value.AsSpan(0, 21), "yyyyMMddHHmmss.ffffff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local)) return null;
        var offset = TimeSpan.FromMinutes(value[21] == '-' ? -minutes : minutes);
        try { return new DateTimeOffset(local, offset).ToUniversalTime(); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    internal static (bool Passed, string? Failure) ReadExperimentalSelfTestReceipt(
        string receiptPath, string? actualTermsrvHash, DateTimeOffset? preparedAt, DateTimeOffset? installBoot,
        DateTimeOffset observedAt, DateTimeOffset? revalidatedAt = null)
    {
        var receipt = ExperimentalReceipt.Read(receiptPath, actualTermsrvHash, TermWrapHash, ZydisHash,
            preparedAt, installBoot, observedAt, revalidatedAt);
        // This report describes the default two-seat configuration. The monitor checks
        // the current capacity before allowing allocations, including single-seat pools.
        return (receipt is { Status: "passed", TwoSeatVerified: true }, receipt?.FailureReason);
    }

    private static LegacyState? ReadLegacyState(string directory, string nativeDll, string? actualTermsrvHash, Provider provider, DateTimeOffset observedAt)
    {
        string path = Path.Combine(directory, "state.json");
        try
        {
            // Never follow an untrusted junction or read user-supplied file paths
            // from this diagnostic snapshot.
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return InvalidState();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 32768) return InvalidState();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int schema) || schema != 1) return InvalidState();
            string? Get(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            DateTimeOffset? When(string name) => DateTimeOffset.TryParse(Get(name), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var value) ? value : null;

            string? installMode = null;
            if (root.TryGetProperty("installMode", out var modeProp) && modeProp.ValueKind != JsonValueKind.Null)
            {
                if (modeProp.ValueKind != JsonValueKind.String) return InvalidState();
                installMode = modeProp.GetString();
                if (installMode is not ("verified" or "experimental")) return InvalidState();
            }
            bool userOptedExperimental = false;
            if (root.TryGetProperty("userOptedExperimental", out var optProp) && optProp.ValueKind != JsonValueKind.Null)
            {
                if (optProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return InvalidState();
                userOptedExperimental = optProp.GetBoolean();
            }
            if (installMode == "experimental" && !userOptedExperimental) return InvalidState();
            if (installMode == "verified" && userOptedExperimental) return InvalidState();

            string? recordedHash = Get("termsrvHash");
            if (root.TryGetProperty("actualTermsrvHash", out var actualProp) && actualProp.ValueKind != JsonValueKind.Null)
            {
                if (actualProp.ValueKind != JsonValueKind.String || recordedHash == null ||
                    !string.Equals(actualProp.GetString(), recordedHash, StringComparison.OrdinalIgnoreCase))
                    return InvalidState();
            }

            bool componentsMatch = provider == Provider.Legacy &&
                IsRecordedBinary(directory, "TermWrap.dll", TermWrapHash) &&
                IsRecordedBinary(directory, "Zydis.dll", ZydisHash);

            bool matches = false;
            if (componentsMatch && recordedHash is { Length: 64 } && recordedHash.All(Uri.IsHexDigit))
            {
                string? liveHash = actualTermsrvHash;
                if (liveHash == null && File.Exists(nativeDll))
                {
                    using var file = File.OpenRead(nativeDll);
                    liveHash = Convert.ToHexString(SHA256.HashData(file));
                }
                matches = liveHash != null && recordedHash.Equals(liveHash, StringComparison.OrdinalIgnoreCase);
            }

            DateTimeOffset? preparedAt = When("preparedAt");
            DateTimeOffset? installBoot = When("boot");
            DateTimeOffset? revalidatedAt = When("revalidatedAt");
            if (root.TryGetProperty("revalidatedAt", out var revalidation) && revalidation.ValueKind != JsonValueKind.Null &&
                (revalidatedAt == null || preparedAt == null || revalidatedAt < preparedAt || revalidatedAt > observedAt))
                return InvalidState();
            bool selfTestPassed = false;
            string? selfTestFailure = null;
            if (installMode == "experimental" && userOptedExperimental && matches)
            {
                string receiptPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AgentDesk", "experimental-verification.json");
                (selfTestPassed, selfTestFailure) = ReadExperimentalSelfTestReceipt(
                    receiptPath, actualTermsrvHash, preparedAt, installBoot, observedAt, revalidatedAt);
            }

            return new(Get("status") ?? "", preparedAt, installBoot, modified, matches,
                componentsMatch, installMode, userOptedExperimental, recordedHash, selfTestPassed, selfTestFailure);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (IsReadFailure(ex) || ex is JsonException) { return InvalidState(); }
    }

    // Fingerprints of the packaged components identify an existing setup.
    // Only fixed local files beneath the backend directory are inspected.
    private static bool IsRecordedBinary(string directory, string filename, string expected)
    {
        string path = Path.Combine(directory, filename);
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length > 2 * 1024 * 1024)
            return false;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.Ordinal);
    }

    private static LegacyState InvalidState() => new("Unreadable", null, null, DateTimeOffset.MinValue, false);
    internal static bool IsReadFailure(Exception ex) => ex is UnauthorizedAccessException or SecurityException or
        IOException or COMException or InvalidOperationException or FormatException or OverflowException or
        Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static (int?, int?, int?, int?, bool?) ReadHostSettings()
    {
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: false);
        if (locatorType == null) return (null, null, null, null, null);
        dynamic locator = Activator.CreateInstance(locatorType)!;
        dynamic os = locator.ConnectServer(".", @"root\cimv2");
        bool? running = null;
        foreach (dynamic row in os.ExecQuery("SELECT State FROM Win32_Service WHERE Name='TermService'"))
        {
            string? state = row.Properties_.Item("State").Value;
            running = state == null ? null : state == "Running";
            break;
        }
        dynamic services = locator.ConnectServer(".", @"root\cimv2\TerminalServices");
        services.Security_.AuthenticationLevel = 6; // wbemAuthenticationLevelPktPrivacy
        dynamic result = services.ExecQuery("SELECT TerminalServerMode, AllowTSConnections, SingleSession, SessionBrokerDrainMode FROM Win32_TerminalServiceSetting");
        foreach (dynamic row in result)
        {
            int? Number(string name)
            {
                object? raw = row.Properties_.Item(name).Value;
                return raw == null ? null : Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            }
            return (Number("TerminalServerMode"), Number("AllowTSConnections"), Number("SingleSession"), Number("SessionBrokerDrainMode"), running);
        }
        return (null, null, null, null, running);
    }

    private static string ReadRuntime()
    {
        var active = ".NET " + Environment.Version;
        var runtimeDir = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        if (runtimeDir.Parent?.Name != "Microsoft.NETCore.App" || runtimeDir.Parent.Parent?.Name != "shared")
            return active + "（启动组件自带的运行时）";
        var shared = runtimeDir.Parent.Parent;
        string Installed(string framework)
        {
            var location = new DirectoryInfo(Path.Combine(shared.FullName, framework));
            if (!location.Exists) return "未检测到";
            var version = location.EnumerateDirectories().Select(d => Version.TryParse(d.Name, out var v) ? v : null)
                .Where(v => v?.Major == 8).OrderDescending().FirstOrDefault();
            return version?.ToString() ?? "未检测到";
        }
        return $"{active}；同一运行时目录的 ASP.NET Core 8 {Installed("Microsoft.AspNetCore.App")}，Windows Desktop 8 {Installed("Microsoft.WindowsDesktop.App")}";
    }
}
