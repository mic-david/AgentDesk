using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDesk.Mcp;

/// <summary>Project the broker's task-scoped startup status into a small, credential-free MCP result.</summary>
internal static class TaskStartup
{
    internal static void Project(JsonObject raw, JsonObject status, string leaseToken)
    {
        string taskState = status["status"]!.GetValue<string>();
        bool supported = raw.TryGetPropertyValue("startup", out var startup);
        status["autoWakeSupported"] = supported;
        string? nativeLogin = raw["nativeLogin"]?.GetValue<string>();
        if (nativeLogin != null)
            status["nativeLogin"] = nativeLogin is "opening" or "active" or "checking" or "needs_attention" ? nativeLogin : "active";
        if (supported) status["startup"] = null;

        string? phase = null;
        bool retry = false, unlock = false;
        if (startup is JsonObject info)
        {
            phase = info["phase"]?.GetValue<string>() switch
            {
                "reserved" => "reserved", "starting" => "starting", "verifying" => "verifying",
                "awaiting_windows_credentials" => "awaiting_windows_credentials", "unlocking" => "unlocking",
                "blocked" => "blocked", _ => "unknown"
            };
            var view = new JsonObject { ["phase"] = phase };
            if (info["seatId"] is JsonValue seat && seat.TryGetValue<string>(out var id) &&
                id.Length is >= 1 and <= 80 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                view["seatId"] = id;
            retry = IsTrue(info["canRetry"]);
            unlock = IsTrue(info["canRequestUnlock"]);
            view["canRetry"] = retry;
            view["canRequestUnlock"] = unlock;
            if (info["message"] is JsonValue message && message.TryGetValue<string>(out var detail))
            {
                view["message"] = PublicMessage(detail, leaseToken);
            }
            status["startup"] = view;
        }
        var (state, next) = (taskState, phase) switch
        {
            ("completed" or "ended", _) => ("terminal", "none"),
            (_, "blocked") => ("failed", unlock ? "request_windows_unlock" : retry ? "desk_retry_startup" : "report_startup_failure"),
            (_, "unlocking" or "awaiting_windows_credentials") => ("awaiting_windows_credentials", "enter_credentials_in_windows"),
            (_, "reserved" or "starting" or "verifying") => ("starting", "desk_wait"),
            (_, "unknown") => ("unknown", "desk_task_status"),
            ("manual" or "paused" or "needs_attention" or "cleaning", _) => ("operator_control", "wait_for_operator"),
            (_, _) when nativeLogin != null => ("operator_control", "wait_for_operator"),
            ("running", _) => ("ready", "desk_observe"),
            ("waiting", _) => ("ready", "wait_for_approval"),
            ("queued", _) when !supported => ("feature_unavailable", "check_broker_version"),
            ("queued", _) => ("queued", "desk_wait"),
            _ => ("unknown", "desk_task_status")
        };
        status["startupState"] = state;
        status["nextAction"] = next;
        if (!supported)
            status["startupNotice"] = "feature_unavailable: this broker does not advertise task-driven startup. Existing online assignment can still work.";
        else if (phase is "starting" or "unlocking" or "awaiting_windows_credentials")
            status["startupNotice"] = "If Windows requests credentials, the user enters them directly in the native Windows window. The broker checks readiness automatically. Poll desk_wait.";
    }

    internal static bool IsTrue(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var yes) && yes;

    internal static string PublicMessage(string detail, string leaseToken)
    {
        string safe = detail.Replace(leaseToken, "[redacted]", StringComparison.Ordinal);
        safe = Regex.Replace(safe, @"(?i)(Bearer\s+\S+|[0-9a-f]{32,}|(?:password|passwd|token|密码)\s*[:=]\s*\S+)", "[redacted]");
        return safe[..Math.Min(safe.Length, 512)];
    }

    internal static bool Fenced(JsonObject status) => status["nativeLogin"] != null ||
        status["startup"] is JsonObject || status["status"]?.GetValue<string>() == "queued";

    internal static bool Changed(JsonObject before, JsonObject after) =>
        before["startupState"]?.ToString() != after["startupState"]?.ToString() ||
        before["startup"]?["phase"]?.ToString() != after["startup"]?["phase"]?.ToString() ||
        before["nextAction"]?.ToString() != after["nextAction"]?.ToString();
}
