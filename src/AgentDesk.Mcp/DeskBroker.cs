using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDesk.Mcp;

internal sealed class ToolError(string message, int? statusCode = null) : Exception(message)
{
    public int? StatusCode { get; } = statusCode;
}

internal sealed class DeskBroker : IDisposable
{
    private readonly HttpClient http;
    private readonly string bootstrap;

    internal DeskBroker(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint ?? "http://127.0.0.1:17900", UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp || uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new ArgumentException("AGENTDESK_BROKER_URL must be an HTTP loopback IP origin with an optional port.");
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            uri = new UriBuilder(uri) { Host = "127.0.0.1" }.Uri;
        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) || !IPAddress.IsLoopback(ip))
            throw new ArgumentException("AGENTDESK_BROKER_URL must refer to a loopback address.");
        var credentialFile = Environment.GetEnvironmentVariable("AGENTDESK_BOOTSTRAP_FILE") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "broker", "bootstrap.token");
        bootstrap = ReadCredential(credentialFile);
        http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = uri,
            Timeout = TimeSpan.FromSeconds(45),
            MaxResponseContentBufferSize = 32 * 1024 * 1024
        };
    }

    private static string ReadCredential(string file)
    {
        try
        {
            if (!Path.IsPathFullyQualified(file)) throw new InvalidDataException();
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 64 or > 128) throw new InvalidDataException();
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            string token = reader.ReadToEnd().Trim();
            if (token.Length != 64 || !token.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            throw new ArgumentException("Cannot read the AgentDesk bootstrap credential. Start the broker under this Windows account and check AGENTDESK_BOOTSTRAP_FILE.");
        }
    }

    internal async Task<JsonObject> SendAsync(string path, string? lease, object? body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        string? credential = path == "/api/tasks/acquire" ? bootstrap : lease;
        if (credential != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (body != null)
        {
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancel);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancel);
            JsonObject? result = bytes.Length > 0 ? JsonNode.Parse(bytes) as JsonObject : null;
            if (!response.IsSuccessStatusCode)
            {
                // Never put arbitrary upstream response bodies or credential-bearing messages into tool logs.
                string code = result?["code"] is JsonValue val && val.TryGetValue<string>(out var actual) &&
                    actual.Length <= 64 && actual.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
                    actual != credential && actual != bootstrap ? actual : "broker_error";
                throw new ToolError($"Broker returned HTTP {(int)response.StatusCode} ({code}). Read desk_task_status before deciding whether to retry.", (int)response.StatusCode);
            }
            return result ?? throw new ToolError("The broker returned an empty or malformed object.");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new ToolError("The broker timed out. A submitted action may have run. Check task status and observe before retrying.");
        }
        catch (HttpRequestException)
        {
            throw new ToolError("The broker is unavailable or its response exceeded the transport limit. Check AgentDesk and the task before retrying.");
        }
        catch (JsonException)
        {
            throw new ToolError("The broker returned malformed JSON.");
        }
    }

    public void Dispose() => http.Dispose();
}
