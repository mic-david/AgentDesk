using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDesk.Mcp;

internal sealed class DeskTools(DeskBroker broker)
{
    private readonly string clientId = $"mcp-{Guid.NewGuid():N}";
    internal string ClientName { get; set; } = "MCP Agent";
    private readonly ConcurrentDictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lease> leases = new(StringComparer.Ordinal);

    private sealed class Job(string title, string name, bool checkpoint)
    {
        public string Title { get; } = title;
        public string Name { get; } = name;
        public bool Checkpoint { get; } = checkpoint;
        public string RequestId { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public SemaphoreSlim Gate { get; } = new(1);
        public string? TaskId { get; set; }
    }

    private sealed class Lease(string id, string token)
    {
        public string Id { get; } = id;
        public string Token { get; } = token;
        public string Path => $"/api/tasks/{Uri.EscapeDataString(Id)}";
        public SemaphoreSlim Gate { get; } = new(1);
        // Each status snapshot is immutable after publication. The liveness loop can read it during an action.
        public volatile JsonObject Status = new();
        public long SignalEpoch;
        public volatile bool Closed;
        public Frame? Frame { get; set; }
        public long? FailedObservationGeneration { get; set; }
    }

    private sealed record Frame(long LeaseGeneration, long DisplayGeneration, int Width, int Height);

    internal static object Text(string text, bool isError = false) => new { content = new[] { new { type = "text", text } }, isError };
    private static object Data(object value) => Text(JsonSerializer.Serialize(value));

    internal async Task<object> CallAsync(string name, JsonObject args, CancellationToken cancel)
    {
        Catalog.ByName[name].Fields.Validate(args);
        if (name == "desk_acquire") return await Acquire(args, cancel);
        var id = args["taskId"]!.GetValue<string>();
        if (!leases.TryGetValue(id, out var lease)) throw new ToolError("This MCP connection does not own that taskId.");
        if (name == "desk_wait") return await Wait(lease, args, cancel);
        await lease.Gate.WaitAsync(cancel);
        try
        {
            switch (name)
            {
                case "desk_task_status":
                    return Data(await Refresh(lease, cancel));
                case "desk_capabilities":
                    var state = await Refresh(lease, cancel);
                    var schemas = new JsonObject();
                    foreach (var action in Available(state))
                    {
                        if (!Catalog.Actions.TryGetValue(action, out var fields)) continue;
                        var schema = fields.Schema();
                        if (action == "mouse_click" && !CanHoldMouse(state))
                            schema["properties"]!["action"]!["enum"] = new JsonArray("click", "double", "up");
                        schemas[action] = schema;
                    }
                    return Data(new { task = state, actionSchemas = schemas });
                case "desk_observe":
                    return await Observe(lease, cancel);
            }
            long expected = args["leaseGeneration"]!.GetValue<long>();
            if (expected != Number(lease.Status, "leaseGeneration"))
                throw new ToolError("Stale leaseGeneration. Read desk_task_status and observe the assigned desktop again.");
            if (name == "desk_act") return await Act(lease, expected, args, cancel);
            if (name == "desk_retry_startup")
            {
                if (!TaskStartup.IsTrue(lease.Status["autoWakeSupported"]))
                    throw new ToolError("feature_unavailable: this broker does not advertise task-driven startup.");
                bool requestUnlock = args["requestUnlock"]?.GetValue<bool>() ?? false;
                string permission = requestUnlock ? "canRequestUnlock" : "canRetry";
                bool inspectAssigned = requestUnlock && lease.FailedObservationGeneration == expected &&
                    TaskStartup.IsTrue(lease.Status["canCheckAssignedDesktop"]);
                if (!inspectAssigned && !TaskStartup.IsTrue(lease.Status["startup"]?[permission]))
                    throw new ToolError("The current startup state does not permit this request. Read desk_task_status and follow nextAction.");
                if (inspectAssigned)
                {
                    lease.FailedObservationGeneration = null;
                    var consumed = (JsonObject)lease.Status.DeepClone();
                    consumed["canCheckAssignedDesktop"] = false;
                    consumed["nextAction"] = "desk_task_status";
                    lease.Status = consumed;
                }
                var updated = await broker.SendAsync($"{lease.Path}/retry-startup", lease.Token,
                    new { leaseGeneration = expected, requestUnlock }, cancel);
                ApplyStatus(lease, updated);
                return Data(lease.Status);
            }
            if (name == "desk_heartbeat")
            {
                if (!HasConnectionGuard(lease.Status)) throw new ToolError("This broker does not advertise heartbeat support.");
                var status = await broker.SendAsync($"{lease.Path}/heartbeat", lease.Token, new { leaseGeneration = expected }, cancel);
                ApplyStatus(lease, status);
                return Data(lease.Status);
            }
            string route = name switch { "desk_complete" => "complete", "desk_cancel" => "cancel",
                "desk_set_waiting" => "waiting", "desk_checkpoint" => "checkpoint", _ => throw new ToolError("Unknown task operation.") };
            var body = (JsonObject)args.DeepClone();
            body.Remove("taskId");
            await broker.SendAsync($"{lease.Path}/{route}", lease.Token, body, cancel);
            return Data(await Refresh(lease, cancel));
        }
        finally { lease.Gate.Release(); }
    }

    private async Task<object> Acquire(JsonObject args, CancellationToken cancel)
    {
        string key = args["requestKey"]!.GetValue<string>(), title = args["title"]!.GetValue<string>();
        string name = args["agentName"]?.GetValue<string>() ?? ClientName;
        bool checkpoint = args["supportsCheckpoint"]?.GetValue<bool>() ?? false;
        var job = jobs.GetOrAdd(key, _ => new(title, name, checkpoint));
        if (job.Title != title || job.Name != name || job.Checkpoint != checkpoint)
            throw new ToolError("This requestKey already identifies a different job. Use the original parameters or a distinct key.");
        await job.Gate.WaitAsync(cancel);
        try
        {
            if (job.TaskId != null)
            {
                var existing = leases[job.TaskId];
                await existing.Gate.WaitAsync(cancel);
                try { return Data(await Refresh(existing, cancel)); }
                finally { existing.Gate.Release(); }
            }
            var result = await broker.SendAsync("/api/tasks/acquire", null, new { clientId, agentName = name, title,
                capabilities = checkpoint ? new[] { "checkpoint" } : Array.Empty<string>(), requestId = job.RequestId }, cancel);
            string id = String(result, "taskId"), token = String(result, "leaseToken");
            if (id.Length is < 1 or > 160 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                token.Length is < 16 or > 4096 || !token.All(c => char.IsAsciiLetterOrDigit(c) || "-._~+/=".Contains(c)))
                throw new ToolError("Broker returned an invalid task identity.");
            var lease = new Lease(id, token);
            ApplyStatus(lease, result);
            if (!leases.TryAdd(id, lease)) throw new ToolError("Broker returned a duplicate task identity.");
            job.TaskId = id;
            return Data(lease.Status);
        }
        finally { job.Gate.Release(); }
    }

    private async Task<object> Wait(Lease lease, JsonObject args, CancellationToken cancel)
    {
        int timeout = args["timeoutMs"]?.GetValue<int>() ?? 5000;
        if (timeout == 0) return Data(lease.Status);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);
        JsonObject latest = lease.Status;
        var initial = latest;
        try
        {
            while (true)
            {
                await lease.Gate.WaitAsync(deadline.Token);
                try { latest = await Refresh(lease, deadline.Token); }
                finally { lease.Gate.Release(); }
                string phase = latest["startupState"]!.GetValue<string>();
                bool pending = String(latest, "status") == "queued" || phase is "starting" or "awaiting_windows_credentials";
                if (!pending || phase == "failed" || TaskStartup.Changed(initial, latest)) break;
                await Task.Delay(350, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && deadline.IsCancellationRequested) { }
        return Data(latest);
    }

    private async Task<JsonObject> Refresh(Lease lease, CancellationToken cancel)
    {
        var raw = await broker.SendAsync(lease.Path, lease.Token, null, cancel);
        ApplyStatus(lease, raw);
        return lease.Status;
    }

    internal async Task Heartbeats(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stopping))
                await SignalConnections("heartbeat", stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    internal Task Disconnect() => SignalConnections("disconnect", CancellationToken.None);

    private async Task SignalConnections(string verb, CancellationToken stopping)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var candidates = leases.Values.Where(lease => HasConnectionGuard(lease.Status) && !lease.Closed)
                .OrderBy(lease => String(lease.Status, "status") == "queued");
            await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 12, CancellationToken = deadline.Token },
                async (lease, cancel) =>
                {
                    var epoch = Interlocked.Read(ref lease.SignalEpoch);
                    try
                    {
                        try
                        {
                            var response = await broker.SendAsync($"{lease.Path}/{verb}", lease.Token, new { leaseGeneration = epoch }, cancel);
                            if (String(response, "taskId") == lease.Id && Terminal(response)) lease.Closed = true;
                        }
                        catch (ToolError ex) when (ex.StatusCode == 409)
                        {
                            // A queued task can be assigned without a foreground status request.
                            // Retry only this connection signal; no input or application action is replayed.
                            var current = await broker.SendAsync(lease.Path, lease.Token, null, cancel);
                            if (String(current, "taskId") != lease.Id) return;
                            if (Terminal(current)) { lease.Closed = true; return; }
                            long updated = Number(current, "leaseGeneration");
                            Interlocked.CompareExchange(ref lease.SignalEpoch, updated, epoch);
                            await broker.SendAsync($"{lease.Path}/{verb}", lease.Token, new { leaseGeneration = updated }, cancel);
                        }
                    }
                    catch (ToolError) { /* A disconnected broker applies its own expiry policy. */ }
                });
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
    }

    private static bool Terminal(JsonObject state) => String(state, "status") is "ended" or "completed";
    private static bool HasConnectionGuard(JsonObject state) => state["heartbeatTimeoutSeconds"] is JsonValue x &&
        x.TryGetValue<int>(out int ttl) && ttl > 0;

    private static void ApplyStatus(Lease lease, JsonObject raw)
    {
        if (String(raw, "taskId") != lease.Id) throw new ToolError("Broker response did not match the requested task.");
        long epoch = Number(raw, "leaseGeneration");
        var state = new JsonObject();
        foreach (var key in new[] { "taskId", "status", "seatId", "leaseGeneration", "displayGeneration",
            "checkpointRequestId", "checkpointRef", "checkpointDeadline", "queuePosition", "heartbeatTimeoutSeconds" })
            if (raw.TryGetPropertyValue(key, out var value)) state[key] = value?.DeepClone();
        if (raw["queueReason"] is JsonValue reason && reason.TryGetValue<string>(out var queueReason))
            state["queueReason"] = TaskStartup.PublicMessage(queueReason, lease.Token);
        if (raw["availableActions"] is JsonArray reported)
        {
            state["mouseHoldSupported"] = HasConnectionGuard(state) && reported.Any(a => a?.GetValue<string>() == "mouse_hold");
            state["availableActions"] = new JsonArray(Available(raw).Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        }
        TaskStartup.Project(raw, state, lease.Token);
        if (lease.FailedObservationGeneration != epoch || !TaskStartup.IsTrue(state["autoWakeSupported"]) ||
            TaskStartup.Fenced(state) || String(state, "status") is not ("running" or "waiting"))
            lease.FailedObservationGeneration = null;
        MarkFailedObservation(lease, state);
        if (TaskStartup.Fenced(state))
        {
            state["availableActions"] = new JsonArray();
            state["mouseHoldSupported"] = false;
        }
        if (raw["task"] is JsonObject task)
        {
            foreach (var key in new[] { "title", "agentName", "capabilities", "checkpointRequestId", "checkpointRef",
                "checkpointDeadline", "disconnected", "lastSeenAt" })
                if (!state.ContainsKey(key) && task.TryGetPropertyValue(key, out var value)) state[key] = value?.DeepClone();
            if (task["error"] is JsonValue e && e.TryGetValue<string>(out var detail) && !string.IsNullOrEmpty(detail))
            {
                string safe = detail.Replace(lease.Token, "[redacted]", StringComparison.Ordinal);
                safe = Regex.Replace(safe, @"(?i)(Bearer\s+\S+|[0-9a-f]{32,})", "[redacted]");
                state["error"] = safe[..Math.Min(512, safe.Length)];
            }
        }
        if (lease.Frame is { } frame && (frame.LeaseGeneration != epoch ||
            state["displayGeneration"]?.GetValue<long>() != frame.DisplayGeneration ||
            String(state, "status") is not ("running" or "waiting") || TaskStartup.Fenced(state))) lease.Frame = null;
        lease.Status = state;
        Interlocked.Exchange(ref lease.SignalEpoch, epoch);
        if (Terminal(state)) lease.Closed = true;
    }

    private async Task<object> Observe(Lease lease, CancellationToken cancel)
    {
        // Observations can safely discover a queued task's new assignment, unlike a replay of mutated input.
        lease.Frame = null;
        lease.FailedObservationGeneration = null;
        var status = await Refresh(lease, cancel);
        if (TaskStartup.Fenced(status)) throw new ToolError("The workstation is not available for capture. Read desk_task_status and follow nextAction.");
        long epoch = Number(status, "leaseGeneration");
        JsonObject result;
        try
        {
            result = await broker.SendAsync($"{lease.Path}/actions", lease.Token,
                new { leaseGeneration = epoch, action = "screenshot", args = new { } }, cancel);
        }
        catch (ToolError ex) when (ex.StatusCode is 423 or 502 or 503 or 504 &&
            TaskStartup.IsTrue(status["autoWakeSupported"]) && String(status, "status") is "running" or "waiting")
        {
            lease.FailedObservationGeneration = epoch;
            var failed = (JsonObject)status.DeepClone();
            MarkFailedObservation(lease, failed);
            lease.Status = failed;
            throw new ToolError($"{ex.Message} Check nextAction for a task-scoped desktop readiness check.", ex.StatusCode);
        }
        if (Number(result, "leaseGeneration") != epoch || result["data"] is not JsonObject data)
            throw new ToolError("The screenshot response did not match the requested lease.");
        var frame = ImageFrame.Parse(data);
        long display = Number(result, "displayGeneration");
        lease.Frame = new(epoch, display, frame.Width, frame.Height);
        return new { content = new object[] {
            new { type = "text", text = JsonSerializer.Serialize(new { taskId = lease.Id, leaseGeneration = epoch,
                displayGeneration = display, width = frame.Width, height = frame.Height }) },
            new { type = "image", mimeType = frame.MimeType, data = frame.Base64 }
        }, isError = false };
    }

    private async Task<object> Act(Lease lease, long epoch, JsonObject input, CancellationToken cancel)
    {
        if (TaskStartup.Fenced(lease.Status) || lease.FailedObservationGeneration.HasValue)
            throw new ToolError("Workstation input is gated. Read desk_task_status and follow nextAction.");
        var action = String(input, "action");
        var args = (JsonObject)input["args"]!;
        Catalog.Actions[action].Validate(args);
        if (lease.Status["availableActions"] is JsonArray && !Available(lease.Status).Contains(action))
            throw new ToolError("This action is unavailable on the current seat. Read desk_capabilities.");
        if (args.ContainsKey("x") != args.ContainsKey("y")) throw new ToolError("Supply x and y together.");
        if (action == "mouse_click" && args["action"]?.GetValue<string>() == "down" && !CanHoldMouse(lease.Status))
            throw new ToolError("This seat supports bounded clicks and drags. Use mouse_drag for a held drag.");
        if (action == "keyboard_type" && (args["delayMs"]?.GetValue<int>() ?? 0) * args["text"]!.GetValue<string>().Length > 1500)
            throw new ToolError("The typing delay exceeds 1500 ms. Reduce delayMs or split the text.");
        if (action == "window_focus" && args.ContainsKey("hwnd") == args.ContainsKey("title"))
            throw new ToolError("Supply exactly one of hwnd and title.");
        if (action == "mouse_scroll" && (args["deltaX"]?.GetValue<int>() ?? 0) == 0 && (args["deltaY"]?.GetValue<int>() ?? 0) == 0)
            throw new ToolError("Scroll requires a non-zero deltaX or deltaY.");
        long? display = input["displayGeneration"]?.GetValue<long>();
        if (action is "mouse_move" or "mouse_click" or "mouse_drag" or "mouse_scroll")
        {
            if (lease.Frame is not { } frame || frame.LeaseGeneration != epoch || frame.DisplayGeneration != display)
                throw new ToolError("Use desk_observe for this task and pass the returned displayGeneration.");
            foreach (string x in new[] { "x", "x1", "x2" })
                if (args[x]?.GetValue<int>() >= frame.Width) throw new ToolError("x is outside the observed image.");
            foreach (string y in new[] { "y", "y1", "y2" })
                if (args[y]?.GetValue<int>() >= frame.Height) throw new ToolError("y is outside the observed image.");
        }
        var body = (JsonObject)input.DeepClone();
        body.Remove("taskId");
        var result = await broker.SendAsync($"{lease.Path}/actions", lease.Token, body, cancel);
        if (Number(result, "leaseGeneration") != epoch) throw new ToolError("The action acknowledgement did not match the lease. Observe before retrying.");
        return Data(new { taskId = lease.Id, action, leaseGeneration = epoch, displayGeneration = result["displayGeneration"], data = result["data"] });
    }

    private static IEnumerable<string> Available(JsonObject state) => (state["availableActions"] as JsonArray ?? new())
        .Select(item => item!.GetValue<string>()).Where(s => s == "screenshot" || Catalog.Actions.ContainsKey(s));
    private static bool CanHoldMouse(JsonObject state) => state["mouseHoldSupported"]?.GetValue<bool>() == true;
    private static void MarkFailedObservation(Lease lease, JsonObject state)
    {
        state["canCheckAssignedDesktop"] = lease.FailedObservationGeneration.HasValue;
        if (!lease.FailedObservationGeneration.HasValue) return;
        state["startupState"] = "verification_required";
        state["nextAction"] = "verify_assigned_desktop";
        state["availableActions"] = new JsonArray("screenshot");
        state["mouseHoldSupported"] = false;
    }
    private static string String(JsonObject obj, string field) => obj[field]?.GetValue<string>() ?? throw new ToolError($"Missing field: {field}.");
    private static long Number(JsonObject obj, string field) => obj[field] is JsonValue v && v.TryGetValue<long>(out long value) && value >= 0 ?
        value : throw new ToolError($"Invalid broker generation: {field}.");
}
