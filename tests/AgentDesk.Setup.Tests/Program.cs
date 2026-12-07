using AgentDesk.Setup;

var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
var host = new HostFacts("Windows Server", "X64", "Server", "ServerStandard", 26100, Provider.Windows,
    null, now.AddHours(-1), now, 1, 1, 0, 0, 3389, true, ".NET 8",
    TermsrvExists: true, TermsrvAuthentic: true, TermsrvHash: LocalChecks.HistoricalVerifiedHash);
int count = 0;
void Expect(HostFacts facts, string status)
{
    var report = Assessment.Evaluate(facts);
    if (report.Status != status || report.SchemaVersion != 1 || string.IsNullOrWhiteSpace(report.NextStep))
        throw new Exception($"Expected {status}; received {report.Status}.");
    count++;
}
Expect(host, "nativeHostDetected");
Expect(host with { InstallationType = "Client", Edition = "ServerRdsh" }, "nativeHostDetected");
Expect(host with { InstallationType = "Server Core" }, "nativeHostDetected");
Expect(host with { InstallationType = "Unknown edition", TerminalServerMode = null }, "unknown");
Expect(host with { Edition = "ServerRdsh", PolicyDeniesRdp = true }, "unsupported");
Expect(host with { TermsrvAuthentic = false }, "unsupported");
Expect(host with { Architecture = "Arm64" }, "unsupported");
Expect(host with { Build = 0 }, "nativeHostDetected");
Expect(host with { Build = 9600 }, "nativeHostDetected");
Expect(host with { Build = 9600, ListenerPort = 3390 }, "configurationRequired");
Expect(host with { TerminalServerMode = 0 }, "configurationRequired");
Expect(host with { TerminalServerMode = null }, "unknown");
Expect(host with { SingleSession = 1 }, "configurationRequired");
Expect(host with { DrainMode = 2 }, "configurationRequired");
Expect(host with { DrainMode = null }, "unknown");
Expect(host with { AllowsConnections = 0 }, "configurationRequired");
Expect(host with { ServiceRunning = false }, "configurationRequired");
Expect(host with { ServiceRunning = null }, "unknown");
Expect(host with { ListenerPort = null }, "unknown");
Expect(host with { ListenerPort = 3390 }, "configurationRequired");
Expect(host with { Provider = Provider.Other }, "recoveryReview");
Expect(host with { Provider = Provider.Unknown }, "unknown");
var preparedAt = now.AddDays(-1);
var installedBoot = now.AddDays(-2).AddTicks(1_234);
var state = new LegacyState("InstalledPendingReboot", preparedAt, installedBoot, preparedAt, true,
    ComponentsMatch: true, RecordedTermsrvHash: LocalChecks.HistoricalVerifiedHash);
var legacy = host with { Provider = Provider.Legacy, Legacy = state, InstallationType = "Client",
    TermsrvExists = true, TermsrvAuthentic = true, TermsrvHash = LocalChecks.HistoricalVerifiedHash };
Expect(legacy, "legacyConfigured");
Expect(legacy with { Legacy = state with { FingerprintMatches = false } }, "recoveryReview");
Expect(legacy with { Legacy = null }, "recoveryReview");
Expect(legacy with { Legacy = state with { Status = "Prepared" } }, "recoveryReview");
Expect(legacy with { Legacy = state with { Boot = now } }, "recoveryReview");
Expect(legacy with { Legacy = state with { PreparedAt = now.AddSeconds(1) } }, "recoveryReview");
Expect(legacy with { CurrentBoot = installedBoot }, "restartPending");
Expect(legacy with { CurrentBoot = installedBoot.AddTicks(1) }, "restartPending");
Expect(legacy with { CurrentBoot = preparedAt.AddSeconds(30) }, "legacyConfigured");
Expect(legacy with { CurrentBoot = preparedAt }, "recoveryReview");
Expect(legacy with { CurrentBoot = installedBoot.AddSeconds(-1) }, "recoveryReview");
Expect(legacy with { CurrentBoot = null }, "recoveryReview");
Expect(legacy with { CurrentBoot = now.AddSeconds(1) }, "recoveryReview");
Expect(host with { Legacy = state }, "recoveryReview");
var lastWrite = now.AddMinutes(-10);
var restored = host with { Legacy = state with { Status = "RestoredPendingReboot", LastWrite = lastWrite } };
Expect(restored with { CurrentBoot = lastWrite.AddSeconds(-1) }, "restartPending");
Expect(restored with { CurrentBoot = lastWrite.AddSeconds(1) }, "nativeHostDetected");
Expect(restored with { CurrentBoot = lastWrite }, "recoveryReview");
Expect(restored with { CurrentBoot = null }, "recoveryReview");
Expect(restored with { CurrentBoot = now.AddSeconds(1) }, "recoveryReview");
Expect(restored with { CurrentBoot = installedBoot.AddSeconds(-1) }, "recoveryReview");
Expect(restored with { Legacy = restored.Legacy! with { LastWrite = preparedAt.AddSeconds(-1) } }, "recoveryReview");
Expect(restored with { Legacy = restored.Legacy! with { LastWrite = now.AddSeconds(1) } }, "recoveryReview");

// New capability-detection, unverified-build, experimental-mode, drift, and backward-compatibility coverage
var unknownHash = new string('A', 64);
var verifiedHash = LocalChecks.HistoricalVerifiedHash;
var clientBase = host with
{
    InstallationType = "Client",
    Edition = "Professional",
    TerminalServerMode = 0,
    Build = 26200,
    NativeBuild = 26200,
    RegistryBuild = 26200,
    TermsrvExists = true,
    TermsrvAuthentic = true,
    TermsrvFileVersion = "10.0.26100.9949",
    TermsrvHash = unknownHash
};
var unverifiedReport = Assessment.Evaluate(clientBase);
if (unverifiedReport.Status != "unverifiedBuild" || unverifiedReport.CompatibilityMode != "unverified" || unverifiedReport.Experimental)
    throw new Exception($"Expected unverifiedBuild; received {unverifiedReport.Status}/{unverifiedReport.CompatibilityMode}.");
count++;

Expect(clientBase with { TermsrvHash = verifiedHash }, "configurationRequired");
Expect(clientBase with { Architecture = "Arm64" }, "unsupported");
Expect(clientBase with { PolicyDeniesRdp = true }, "unsupported");
Expect(clientBase with { TermsrvAuthentic = false }, "unsupported");
Expect(clientBase with { TermsrvExists = false }, "unsupported");
Expect(clientBase with { Build = 9600 }, "unverifiedBuild");
Expect(clientBase with { Build = 0, NativeBuild = null, RegistryBuild = null }, "unverifiedBuild");
Expect(clientBase with { Build = 9600, Edition = "ServerRdsh" }, "unverifiedBuild");
Expect(clientBase with { Build = 9600, Edition = "ServerRdsh", TermsrvAuthentic = false }, "unsupported");
Expect(clientBase with { Build = 9600, TermsrvHash = verifiedHash }, "configurationRequired");

// Experimental installation lifecycle: restartPending -> experimentalConfigured (pending self-test) -> experimentalConfigured (verified)
var expState = new LegacyState("InstalledPendingReboot", preparedAt, installedBoot, preparedAt,
    FingerprintMatches: true, ComponentsMatch: true, InstallMode: "experimental", UserOptedExperimental: true,
    RecordedTermsrvHash: unknownHash, ExperimentalSelfTestPassed: false);
var expHost = clientBase with { Provider = Provider.Legacy, Legacy = expState };

var expRestart = Assessment.Evaluate(expHost with { CurrentBoot = installedBoot });
if (expRestart.Status != "restartPending" || !expRestart.Experimental)
    throw new Exception("Experimental install on same boot must require manual restart.");
count++;

var expPending = Assessment.Evaluate(expHost with { CurrentBoot = preparedAt.AddMinutes(5) });
if (expPending.Status != "experimentalConfigured" || !expPending.Experimental || expPending.SelfTestVerified ||
    expPending.CompatibilityMode != "experimentalPendingSelfTest")
    throw new Exception($"Experimental post-reboot before self-test misclassified: {expPending.Status}/{expPending.CompatibilityMode}.");
count++;

var expVerified = Assessment.Evaluate(expHost with { CurrentBoot = preparedAt.AddMinutes(5), Legacy = expState with { ExperimentalSelfTestPassed = true } });
if (expVerified.Status != "experimentalConfigured" || !expVerified.Experimental || !expVerified.SelfTestVerified ||
    expVerified.CompatibilityMode != "experimentalVerified")
    throw new Exception("Experimental verified state must keep Experimental=true and mark SelfTestVerified=true.");
count++;

var failedReport = Assessment.Evaluate(expHost with { Legacy = expState with { ExperimentalSelfTestFailure = "private-label-01" } });
if (failedReport.SelfTestVerified || failedReport.Detail.Contains("private-label-01"))
    throw new Exception("Preflight echoed the contents of a local failure message.");
count++;

// Experimental state without explicit UserOptedExperimental is rejected into recoveryReview
Expect(expHost with { Legacy = expState with { UserOptedExperimental = false } }, "recoveryReview");
Expect(expHost with { Legacy = expState with { InstallMode = "verified", UserOptedExperimental = false } }, "recoveryReview");
Expect(legacy with { Legacy = state with { RecordedTermsrvHash = null } }, "recoveryReview");
Expect(expHost with { PolicyDeniesRdp = true }, "recoveryReview");
Expect(expHost with { TermsrvAuthentic = false }, "recoveryReview");
Expect(expHost with { Architecture = "Arm64" }, "recoveryReview");
Expect(clientBase with { TermsrvHash = null }, "unknown");
if (LocalChecks.PolicyBlocksRdp(null) || LocalChecks.PolicyBlocksRdp(0) || !LocalChecks.PolicyBlocksRdp(1) ||
    !LocalChecks.PolicyBlocksRdp("0") || !LocalChecks.PolicyBlocksRdp(2)) throw new Exception("Invalid remote desktop policy allowed.");
count++;
// Old v0.9 snapshot with unknown hash and no InstallMode cannot silently bypass verification
Expect(expHost with { Legacy = expState with { InstallMode = null, UserOptedExperimental = false, RecordedTermsrvHash = unknownHash } }, "recoveryReview");
// Old v0.9 snapshot without InstallMode matching HistoricalVerifiedHash remains backward-compatible
Expect(expHost with { Legacy = expState with { InstallMode = null, UserOptedExperimental = false, RecordedTermsrvHash = verifiedHash } }, "legacyConfigured");

// Windows Update drift: components match, termsrv hash changed -> recoveryReview with UpdateDrift=true
var driftReport = Assessment.Evaluate(expHost with { Legacy = expState with { FingerprintMatches = false, ComponentsMatch = true } });
if (driftReport.Status != "recoveryReview" || !driftReport.UpdateDrift || !driftReport.Experimental)
    throw new Exception("Windows Update drift on experimental install must report recoveryReview + UpdateDrift=true.");
count++;

// File-level self-test receipt checks
var tempDir = Directory.CreateTempSubdirectory("agentdesk-setup-receipt-");
try
{
    string receipt = Path.Combine(tempDir.FullName, "experimental-verification.json");
    void WriteReceipt(object payload) => File.WriteAllText(receipt, System.Text.Json.JsonSerializer.Serialize(payload));
    var valid = new Dictionary<string, object>
    {
        ["schemaVersion"] = 2, ["installMode"] = "experimental", ["status"] = "passed",
        ["termsrvHash"] = unknownHash, ["termWrapHash"] = LocalChecks.TermWrapHash, ["zydisHash"] = LocalChecks.ZydisHash,
        ["installPreparedAt"] = preparedAt.ToString("O"), ["installBoot"] = installedBoot.ToString("O"),
        ["verifiedAtUtc"] = preparedAt.AddMinutes(10).ToString("O"), ["singleSeatVerified"] = true, ["twoSeatVerified"] = true,
        ["verifiedSeatCount"] = 2, ["verifiedSessions"] = new[] { 2, 3 }
    };
    (bool Passed, string? Failure) Read(string? hash = null, DateTimeOffset? revalidatedAt = null) =>
        LocalChecks.ReadExperimentalSelfTestReceipt(receipt, hash ?? unknownHash, preparedAt, installedBoot, now, revalidatedAt);

    WriteReceipt(valid);
    if (Read() != (true, null)) throw new Exception("Valid experimental self-test receipt was rejected.");
    count++;
    if (Read(new string('B', 64)).Passed || Read(revalidatedAt: preparedAt.AddMinutes(2)).Passed)
        throw new Exception("Old receipt survived a Windows file change or a new registration.");
    count++;

    foreach (var (name, value) in new (string, object)[] {
        ("schemaVersion", 1), ("installMode", "verified"), ("installPreparedAt", installedBoot.ToString("O")),
        ("singleSeatVerified", false), ("twoSeatVerified", false), ("verifiedSessions", new[] {2, 2}),
        ("verifiedSessions", new[] {2, 0}), ("verifiedSessions", new[] {3}), ("verifiedSeatCount", 1),
        ("verifiedAtUtc", now.AddMinutes(1).ToString("O")), ("verifiedAtUtc", preparedAt.AddMinutes(-1).ToString("O")),
        ("termWrapHash", unknownHash), ("zydisHash", unknownHash), ("installRevalidatedAt", "bad stamp") })
    {
        WriteReceipt(new Dictionary<string, object>(valid) { [name] = value });
        if (Read().Passed) throw new Exception($"Inconsistent receipt accepted for {name}.");
        count++;
    }
    var revalidated = preparedAt.AddMinutes(2);
    WriteReceipt(new Dictionary<string, object>(valid) { ["installRevalidatedAt"] = revalidated.ToString("O") });
    if (!Read(revalidatedAt: revalidated).Passed || Read().Passed || Read(revalidatedAt: revalidated.AddMinutes(1)).Passed)
        throw new Exception("Receipt did not bind to exact revalidation.");
    count++;
    WriteReceipt(new Dictionary<string, object>(valid) {
        ["verifiedSessions"] = new[] {2}, ["verifiedSeatCount"] = 1, ["twoSeatVerified"] = false });
    if (Read().Passed) throw new Exception("A single-seat result certified the default two-seat preflight.");
    count++;
    WriteReceipt(new Dictionary<string, object>(valid) { ["status"] = "failed", ["failureReason"] = "多个工位共享 Windows 会话或代理进程。" });
    if (Read() != (false, "多个工位共享 Windows 会话或代理进程。"))
        throw new Exception("Failed self-test receipt did not surface the failure.");
    WriteReceipt(new Dictionary<string, object>(valid) { ["status"] = "failed", ["failureReason"] = "FIXTURE-PRIVATE-PATH" });
    if (Read().Item2?.Contains("FIXTURE-PRIVATE-PATH") != false)
        throw new Exception("A local receipt must not inject arbitrary text into the diagnostic report.");
    count++;
}
finally { tempDir.Delete(true); }

void ExpectBootTime(string? input, DateTimeOffset? expected)
{
    DateTimeOffset? parsed = LocalChecks.ParseWmiBootTime(input);
    if (parsed != expected || (parsed.HasValue && parsed.Value.Offset != TimeSpan.Zero))
        throw new Exception($"Expected WMI timestamp '{input}' to yield '{expected:O}', received '{parsed:O}'.");
    count++;
}

ExpectBootTime("20261206123456.123456+330",
    new DateTimeOffset(2026, 12, 6, 7, 4, 56, TimeSpan.Zero).AddTicks(1_234_560));
ExpectBootTime("20261206195958.654321-480",
    new DateTimeOffset(2026, 12, 7, 3, 59, 58, TimeSpan.Zero).AddTicks(6_543_210));
ExpectBootTime("20261206120000.000000+000", now);
foreach (string? input in new[] { null, "", "20261206120000.000000+00", "20261206120000.000000+841",
    "20261206120000.000000Z000", "20261206120000.000000+0*0", "20260230120000.000000+000",
    "20261206120000.******+000", "00010101000000.000000+001" })
    ExpectBootTime(input, null);

Console.WriteLine($"{count} AgentDesk preflight cases passed.");
