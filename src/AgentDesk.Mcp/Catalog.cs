using System.Text.Json.Nodes;

namespace AgentDesk.Mcp;

internal sealed record Field(string Kind, bool Required = false, long Min = 0, long Max = 0, string[]? Choices = null, string? Description = null)
{
    internal JsonObject Schema()
    {
        var schema = new JsonObject { ["type"] = Kind };
        if (Description != null) schema["description"] = Description;
        if (Kind == "integer") { schema["minimum"] = Min; schema["maximum"] = Max; }
        if (Kind == "string") { schema["minLength"] = Min; schema["maxLength"] = Max; }
        if (Kind == "array")
        {
            schema["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 32 };
            schema["minItems"] = Min;
            schema["maxItems"] = Max;
        }
        if (Choices != null) schema["enum"] = new JsonArray(Choices.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        return schema;
    }

    internal bool Valid(JsonNode? value) => Kind switch
    {
        "string" => value is JsonValue s && s.TryGetValue<string>(out var text) && text.Length >= Min &&
            text.Length <= Max && (Choices == null || Choices.Contains(text)),
        "integer" => value is JsonValue i && i.TryGetValue<long>(out long n) && n >= Min && n <= Max,
        "boolean" => value is JsonValue b && b.TryGetValue<bool>(out _),
        "array" => value is JsonArray a && a.Count >= Min && a.Count <= Max &&
            a.All(item => item is JsonValue v && v.TryGetValue<string>(out var str) && !string.IsNullOrWhiteSpace(str) && str.Length <= 32),
        "object" => value is JsonObject,
        _ => false
    };
}

internal sealed class Parameters : Dictionary<string, Field>
{
    internal JsonObject Schema()
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, field) in this)
        {
            properties[name] = field.Schema();
            if (field.Required) required.Add(name);
        }
        return new() { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false };
    }

    internal void Validate(JsonObject args)
    {
        foreach (var (name, field) in this)
        {
            bool supplied = args.TryGetPropertyValue(name, out var value);
            if ((!supplied && field.Required) || (supplied && !field.Valid(value)))
                throw new ToolError($"Invalid or missing argument: {name}.");
        }
        if (args.Any(pair => !ContainsKey(pair.Key))) throw new ToolError("Unexpected argument. Check the tool or action schema.");
    }
}

internal sealed record Tool(string Name, string Description, Parameters Fields);

internal static class Catalog
{
    private static Field Str(bool required = true, int max = 160) => new("string", required, 1, max);
    private static Field Num(bool required, long min, long max) => new("integer", required, min, max);
    private static Field Choice(bool required, params string[] choices) => new("string", required, 1, 80, choices);
    private static Field Coord(bool required = true) => Num(required, 0, 65535);
    private static readonly Field Generation = Num(true, 0, long.MaxValue);
    private static readonly Field Button = Choice(false, "left", "right", "middle");

    internal static readonly Dictionary<string, Parameters> Actions = new()
    {
        ["mouse_move"] = new() { ["x"] = Coord(), ["y"] = Coord() },
        ["mouse_click"] = new() { ["x"] = Coord(false), ["y"] = Coord(false), ["button"] = Button,
            ["action"] = Choice(false, "click", "double", "down", "up") },
        ["mouse_drag"] = new() { ["x1"] = Coord(), ["y1"] = Coord(), ["x2"] = Coord(), ["y2"] = Coord(),
            ["button"] = Button, ["steps"] = Num(false, 2, 60), ["durationMs"] = Num(false, 0, 1500) },
        ["mouse_scroll"] = new() { ["x"] = Coord(false), ["y"] = Coord(false),
            ["deltaX"] = Num(false, -12000, 12000), ["deltaY"] = Num(false, -12000, 12000) },
        ["mouse_pos"] = new(),
        ["keyboard_type"] = new() { ["text"] = Str(true, 4096), ["delayMs"] = Num(false, 0, 25) },
        ["keyboard_press"] = new() { ["key"] = Str(true, 32), ["holdMs"] = Num(false, 0, 500) },
        ["keyboard_hotkey"] = new() { ["keys"] = new("array", true, 1, 8), ["holdMs"] = Num(false, 0, 500) },
        ["app_launch"] = new() { ["target"] = Str(true, 1024), ["args"] = Str(false, 4096), ["workingDirectory"] = Str(false, 1024) },
        ["window_list"] = new(),
        ["window_focus"] = new() { ["hwnd"] = Num(false, 1, long.MaxValue), ["title"] = Str(false, 1024) },
        ["selftest_open"] = new(), ["selftest_read"] = new(), ["selftest_close"] = new()
    };

    private static Parameters TaskFields(bool generation = false)
    {
        var fields = new Parameters { ["taskId"] = Str() };
        if (generation) fields["leaseGeneration"] = Generation;
        return fields;
    }

    private static Tool[] Define()
    {
        var wait = TaskFields();
        wait["timeoutMs"] = Num(false, 0, 30000);
        var act = TaskFields(true);
        act["action"] = Choice(true, Actions.Keys.ToArray());
        act["args"] = new("object", true, Description: "Action arguments. Use desk_capabilities for each action's exact schema.");
        act["displayGeneration"] = Num(false, 0, long.MaxValue);
        var checkpoint = TaskFields(true);
        checkpoint["requestId"] = Str();
        checkpoint["checkpointRef"] = Str(true, 2048);
        var waiting = TaskFields(true);
        waiting["waiting"] = new("boolean", true);
        var startup = TaskFields(true);
        startup["requestUnlock"] = new("boolean", false, Description: "True when canCheckAssignedDesktop to verify an assigned desktop after failed capture, or when startup.canRequestUnlock to request native sign-in for a confirmed locked desktop.");
        return [
            new("desk_acquire", "Start every Windows desktop job here. Create one task, automatically request a workstation (including cold startup on supported brokers), and read startupState and nextAction. Use a distinct requestKey per job and reuse it if the result is uncertain.", new()
            {
                ["title"] = Str(true, 160), ["requestKey"] = Str(true, 160),
                ["agentName"] = Str(false, 80), ["supportsCheckpoint"] = new("boolean", false)
            }),
            new("desk_task_status", "Read the task state, startup progress, nextAction, current assignment, generations, checkpoint request and available actions.", TaskFields()),
            new("desk_heartbeat", "Renew this task's connection heartbeat and read its current status. While connected the bridge also renews automatically.", TaskFields(true)),
            new("desk_wait", "Poll a queued task until startup advances, a blocker is reported, assignment occurs or time expires (default 5 s, maximum 30 s; zero returns cached status). Follow nextAction. A Windows credential prompt is handled locally by the user.", wait),
            new("desk_retry_startup", "After correcting a reported failure, request one retry for the owned task if startup.canRetry. With requestUnlock=true, follow verify_assigned_desktop to check readiness or request_windows_unlock to open the native sign-in window. Initial acquire and post-login verification run automatically. Takes no seat selector or credentials.", startup),
            new("desk_capabilities", "List actions supported on this task and each action's argument schema. Use desk_observe for the screenshot action.", TaskFields()),
            new("desk_observe", "Get this task's current screenshot as an MCP image and return its pixel bounds, leaseGeneration and displayGeneration.", TaskFields()),
            new("desk_act", "Send one action to this task. Mouse input requires both generations from desk_observe. Mouse click supports action click/double/down/up when the backend supports these modes. Read desk_capabilities for args.", act),
            new("desk_set_waiting", "Set or clear the task's waiting-for-approval state.", waiting),
            new("desk_checkpoint", "Acknowledge a broker-requested checkpoint using its requestId after saving and verifying durable resumable progress. Pass a reference to the saved checkpoint.", checkpoint),
            new("desk_complete", "Report that the agent verified the task outcome and request cleanup. Read the returned status to confirm release.", TaskFields(true)),
            new("desk_cancel", "Abandon this task and request cleanup. Read the returned status. Queued tasks can be cancelled before assignment.", TaskFields(true))
        ];
    }

    internal static readonly Dictionary<string, Tool> ByName = Define().ToDictionary(t => t.Name);
    internal static readonly object[] Tools = ByName.Values.Select(t => (object)new { name = t.Name, description = t.Description,
        inputSchema = t.Fields.Schema() }).ToArray();
}
