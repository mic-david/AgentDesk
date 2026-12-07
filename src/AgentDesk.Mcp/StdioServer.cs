using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDesk.Mcp;

internal sealed class StdioServer(DeskTools tools)
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> running = new();
    private readonly SemaphoreSlim outputLock = new(1, 1);
    private readonly Stream output = Console.OpenStandardOutput();
    private int phase;

    internal async Task RunAsync()
    {
        var pending = new List<Task>();
        using var closing = new CancellationTokenSource();
        var heartbeats = tools.Heartbeats(closing.Token);
        try
        {
            await foreach (var line in Frames(Console.OpenStandardInput()))
            {
                pending.RemoveAll(t => t.IsCompletedSuccessfully);
                if (pending.Any(t => t.IsFaulted)) await Task.WhenAll(pending.Where(t => t.IsFaulted));
                JsonObject? request;
                try
                {
                    request = ParseFrame(line);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    await Error(null, -32700, "Malformed or oversized JSON frame.");
                    continue;
                }
                if (request == null || request["jsonrpc"] is not JsonValue protocol || !protocol.TryGetValue<string>(out var rpc) || rpc != "2.0" ||
                    request["method"] is not JsonValue m || !m.TryGetValue<string>(out var method) ||
                    (request.ContainsKey("id") && !IsId(request["id"])))
                {
                    await Error(null, -32600, "Invalid JSON-RPC request.");
                    continue;
                }
                var id = request["id"];
                var parameters = request["params"] as JsonObject;
                if (id == null)
                {
                    if (method == "notifications/initialized" && phase == 1) phase = 2;
                    if (method == "notifications/cancelled" && parameters?["requestId"] is { } cancelledId &&
                        running.TryGetValue(cancelledId.ToJsonString(), out var cts))
                    {
                        try { cts.Cancel(); } catch (ObjectDisposedException) { /* Call already finished. */ }
                    }
                    continue;
                }
                if (request.ContainsKey("params") && parameters == null)
                {
                    await Error(id, -32602, "params must be an object.");
                    continue;
                }
                parameters ??= new();
                if (method == "initialize")
                {
                    if (phase != 0 || parameters["protocolVersion"] is not JsonValue version ||
                        !version.TryGetValue<string>(out var requested))
                    {
                        await Error(id, -32602, "Expected a single initialize request with a protocolVersion.");
                        continue;
                    }
                    phase = 1;
                    if (parameters["clientInfo"] is JsonObject info && info["name"] is JsonValue client &&
                        client.TryGetValue<string>(out var clientName) && !string.IsNullOrWhiteSpace(clientName) &&
                        clientName.Length <= 80 && !clientName.Any(char.IsControl)) tools.ClientName = clientName;
                    var negotiated = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" ? requested : "2025-11-25";
                    await Result(id, new { protocolVersion = negotiated, capabilities = new { tools = new { } },
                        serverInfo = new { name = "AgentDesk", version = "0.6.0" },
                        instructions = "For every Windows desktop job call desk_acquire once. The broker selects or starts a workstation. Poll desk_wait and follow nextAction. Only the user enters credentials directly into Windows; readiness is checked automatically. Stop on an unresolved startup failure. Route observations and actions through this taskId with current generations. Verify the outcome before desk_complete." });
                    continue;
                }
                if (method == "ping") { await Result(id, new { }); continue; }
                if (phase != 2) { await Error(id, -32002, "Initialize the connection and send notifications/initialized."); continue; }
                if (method == "tools/list") { await Result(id, new { tools = Catalog.Tools }); continue; }
                if (method != "tools/call") { await Error(id, -32601, "Method not found."); continue; }
                if (parameters["name"] is not JsonValue nameNode || !nameNode.TryGetValue<string>(out var name) ||
                    !Catalog.ByName.ContainsKey(name) ||
                    (parameters.ContainsKey("arguments") && parameters["arguments"] is not JsonObject))
                {
                    await Error(id, -32602, "Unknown tool or invalid tool parameters.");
                    continue;
                }
                if (running.Count >= 32) { await Error(id, -32000, "Too many concurrent requests."); continue; }
                var requestKey = id.ToJsonString();
                var source = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
                if (!running.TryAdd(requestKey, source))
                {
                    source.Dispose();
                    await Error(id, -32600, "Duplicate active request id.");
                    continue;
                }
                pending.Add(Call(id, name, parameters["arguments"] as JsonObject ?? new(), source));
            }
        }
        finally
        {
            closing.Cancel();
            try { await Task.WhenAll(pending.Append(heartbeats)); }
            finally { await tools.Disconnect(); }
        }
    }

    private async Task Call(JsonNode id, string name, JsonObject args, CancellationTokenSource source)
    {
        try
        {
            object result;
            try { result = await tools.CallAsync(name, args, source.Token); }
            catch (ToolError e) { result = DeskTools.Text(e.Message, true); }
            catch (OperationCanceledException) { await Error(id, -32800, "Request cancelled. Check status before resubmitting a mutation."); return; }
            catch (Exception) { result = DeskTools.Text("Invalid broker data or internal bridge error. Check task status before retrying.", true); }
            await Result(id, result);
        }
        finally
        {
            running.TryRemove(id.ToJsonString(), out _);
            source.Dispose();
        }
    }

    private static bool IsId(JsonNode? id) => id is JsonValue v && (v.TryGetValue<string>(out _) || v.TryGetValue<long>(out _));
    private static JsonObject? ParseFrame(byte[]? line)
    {
        if (line == null) throw new JsonException();
        using var document = JsonDocument.Parse(line);
        CheckKeys(document.RootElement);
        return JsonNode.Parse(line) as JsonObject;
    }

    private static void CheckKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Duplicate key.");
                CheckKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) CheckKeys(item);
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            // Force strict UTF-8 and escape decoding before a message can reach a task.
            _ = element.GetString();
        }
    }
    private Task Error(JsonNode? id, int code, string message) => Write(new { jsonrpc = "2.0", id, error = new { code, message } });
    private Task Result(JsonNode id, object result) => Write(new { jsonrpc = "2.0", id, result });

    private async Task Write(object message)
    {
        byte[] buffer = JsonSerializer.SerializeToUtf8Bytes(message);
        await outputLock.WaitAsync();
        try
        {
            await output.WriteAsync(buffer);
            await output.WriteAsync("\n"u8.ToArray());
            await output.FlushAsync();
        }
        finally { outputLock.Release(); }
    }

    // Drain an oversized frame up to its newline without allocating a second unbounded buffer.
    private static async IAsyncEnumerable<byte[]?> Frames(Stream input, [EnumeratorCancellation] CancellationToken cancel = default)
    {
        byte[] chunk = new byte[8192];
        using var frame = new MemoryStream();
        bool oversized = false;
        int count;
        while ((count = await input.ReadAsync(chunk, cancel)) != 0)
        {
            int start = 0;
            while (start < count)
            {
                int end = Array.IndexOf(chunk, (byte)'\n', start, count - start);
                int length = (end == -1 ? count : end) - start;
                oversized |= frame.Length + length > 1024 * 1024;
                if (!oversized) frame.Write(chunk, start, length);
                if (end == -1) break;
                yield return oversized ? null : frame.ToArray();
                frame.SetLength(0);
                oversized = false;
                start = end + 1;
            }
        }
        if (frame.Length != 0 || oversized) yield return null;
    }
}
