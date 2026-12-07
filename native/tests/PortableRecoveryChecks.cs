using System.Text.Json;
using AiDesktopSeat;

internal static class PortableRecoveryChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AgentDesk Portable Fixture"));
        string backend = Path.Combine(root, "backend");
        check(OperatorRecovery.PortablePackageRoot(Path.Combine(backend, "release-v09", ".")) == root,
            "portable preflight resolves the canonical package root without a machine-local marker");
        check(OperatorRecovery.PortablePackageRoot(Path.Combine(backend, "release-v08")) == null &&
            OperatorRecovery.PortablePackageRoot(Path.Combine(root, "src", "release-v09")) == null &&
            OperatorRecovery.PortablePackageRoot(root) == null,
            "portable preflight recognizes only the release-v09 backend layout");

        var ready = Report("nativeHostDetected");
        var legacy = Report("legacyConfigured");
        var experimental = Report("experimentalConfigured");
        check(OperatorRecovery.AcceptPortableReport(JsonSerializer.Serialize(ready)) == "nativeHostDetected" &&
            OperatorRecovery.AcceptPortableReport(JsonSerializer.Serialize(legacy)) == "legacyConfigured" &&
            OperatorRecovery.AcceptPortableReport(JsonSerializer.Serialize(experimental)) == "experimentalConfigured",
            "portable preflight accepts complete v1 native, legacy, and experimental ready reports");
        foreach (string field in new[] { "status", "title", "detail", "nextStep", "system", "runtime", "credentialHint" })
        {
            var missing = Report("nativeHostDetected");
            missing.Remove(field);
            check(await Rejects(() => Task.FromResult(OperatorRecovery.AcceptPortableReport(JsonSerializer.Serialize(missing)))),
                $"portable preflight refuses a report without {field}");
        }
        var wrongVersion = Report("nativeHostDetected");
        wrongVersion["schemaVersion"] = "1";
        var wrongText = Report("legacyConfigured");
        wrongText["nextStep"] = " ";
        foreach (string malformed in new[] { "{", "null", "[]", JsonSerializer.Serialize(wrongVersion), JsonSerializer.Serialize(wrongText) })
            check(await Rejects(() => Task.FromResult(OperatorRecovery.AcceptPortableReport(malformed))),
                "portable preflight rejects malformed or mistyped report data");

        string setup = Path.Combine(root, "tools", "setup");
        string setupExe = Path.Combine(setup, "AgentDesk.Setup.exe");
        string inspectExe = Path.Combine(setup, "AgentDesk.BackendSetup.exe");
        string[] preflightArgs = ["--preflight", "--json"];
        string[] inspectArgs = ["--inspect"];
        var calls = new List<(string File, string[] Arguments)>();
        var readyInspection = new Dictionary<string, object>
        {
            ["schemaVersion"] = 1, ["packageValid"] = true, ["supportedBuild"] = true,
            ["installed"] = true, ["canRestore"] = true, ["verifiedDeploymentAccepted"] = true,
            ["currentTermsrvMatchesSnapshot"] = true, ["installedComponentsValid"] = true
        };
        int legacyChecks = 0;
        bool LegacyConnections()
        {
            legacyChecks++;
            return true;
        }
        Task Run(Dictionary<string, object> report, Dictionary<string, object>? inspection = null, Func<bool>? liveLegacy = null)
        {
            calls.Clear();
            legacyChecks = 0;
            return OperatorRecovery.VerifyPortableDeployment(root, (file, args) =>
            {
                calls.Add((file, args));
                return Task.FromResult(JsonSerializer.Serialize(file == setupExe ? report : inspection));
            }, liveLegacy ?? LegacyConnections);
        }
        bool SetupOnly() => calls.Count == 1 && calls[0].File == setupExe && calls[0].Arguments.SequenceEqual(preflightArgs);
        bool SetupAndInspect() => calls.Count == 2 && calls[0].File == setupExe && calls[0].Arguments.SequenceEqual(preflightArgs) &&
            calls[1].File == inspectExe && calls[1].Arguments.SequenceEqual(inspectArgs);

        await Run(ready);
        check(SetupOnly() && legacyChecks == 0, "native recovery starts only the fixed portable preflight command");
        await Run(legacy, readyInspection);
        check(SetupAndInspect() && legacyChecks == 1, "legacy recovery verifies the protected snapshot and then the current listener state");
        foreach (string blocked in new[] { "unverifiedBuild", "restartPending", "recoveryReview", "configurationRequired", "unsupported", "unknown" })
        {
            check(await Rejects(() => Run(Report(blocked), readyInspection)) && SetupOnly() && legacyChecks == 0,
                $"portable recovery rejects {blocked} without falling back to legacy inspection");
        }
        foreach (string key in new[] { "packageValid", "supportedBuild", "installed", "canRestore",
            "verifiedDeploymentAccepted", "currentTermsrvMatchesSnapshot", "installedComponentsValid" })
        {
            var failedInspection = new Dictionary<string, object>(readyInspection) { [key] = false };
            check(await Rejects(() => Run(legacy, failedInspection)) && SetupAndInspect() && legacyChecks == 0,
                $"legacy recovery requires affirmative {key} before checking any listener");
        }
        var experimentalInspection = new Dictionary<string, object>
        {
            ["schemaVersion"] = 1, ["packageValid"] = true, ["supportedBuild"] = false,
            ["installed"] = true, ["canRestore"] = true, ["installMode"] = "experimental",
            ["userOptedExperimental"] = true, ["currentTermsrvMatchesSnapshot"] = true,
            ["installedComponentsValid"] = true, ["experimentalDeploymentAccepted"] = true
        };
        await Run(experimental, experimentalInspection);
        check(SetupAndInspect() && legacyChecks == 1,
            "experimental recovery accepts an explicitly opted-in, hash-consistent experimental build without falsely requiring supportedBuild");
        foreach (string key in new[] { "packageValid", "installed", "canRestore", "userOptedExperimental",
            "currentTermsrvMatchesSnapshot", "installedComponentsValid", "experimentalDeploymentAccepted" })
        {
            var brokenExp = new Dictionary<string, object>(experimentalInspection) { [key] = false };
            check(await Rejects(() => Run(experimental, brokenExp)) && SetupAndInspect() && legacyChecks == 0,
                $"experimental recovery still requires affirmative {key}");
        }
        var wrongMode = new Dictionary<string, object>(experimentalInspection) { ["installMode"] = "verified" };
        check(await Rejects(() => Run(experimental, wrongMode)) && SetupAndInspect() && legacyChecks == 0,
            "experimental recovery rejects mismatched installMode");
        check(await Rejects(() => Run(experimental, experimentalInspection, () => { legacyChecks++; return false; })) &&
            SetupAndInspect() && legacyChecks == 1,
            "experimental recovery still enforces live TermService/listener/policy checks");
        var stringFlag = new Dictionary<string, object>(readyInspection) { ["canRestore"] = "true" };
        check(await Rejects(() => Run(legacy, stringFlag)) && SetupAndInspect() && legacyChecks == 0,
            "legacy recovery rejects a text flag in place of protected snapshot confirmation");
        check(await Rejects(() => Run(legacy, readyInspection, () => { legacyChecks++; return false; })) &&
            SetupAndInspect() && legacyChecks == 1, "a restored snapshot does not bypass missing current listener state");

        calls.Clear();
        legacyChecks = 0;
        check(await Rejects(() => OperatorRecovery.VerifyPortableDeployment(root, (file, args) =>
        {
            calls.Add((file, args));
            throw new FileNotFoundException("Fixture helper unavailable.", file);
        }, LegacyConnections)) && SetupOnly() && legacyChecks == 0,
            "a missing portable preflight executable never falls back to a different source or command");
    }

    private static Dictionary<string, object> Report(string status) => new()
    {
        ["schemaVersion"] = 1, ["status"] = status, ["title"] = "Fixture title", ["detail"] = "Fixture detail",
        ["nextStep"] = "Fixture next step", ["system"] = "Fixture Windows", ["runtime"] = "Fixture runtime",
        ["credentialHint"] = "Fixture credential hint"
    };

    private static async Task<bool> Rejects(Func<Task> scenario)
    {
        try { await scenario(); return false; }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or FileNotFoundException)
        { return true; }
    }
}
