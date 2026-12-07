using System.Net;
using System.Text;
using System.Text.Json;
using AiDesktopSeat.Core;

namespace AiDesktopSeat;

/// <summary>
/// 仅绑定 127.0.0.1 本机回环的轻量级 HTTP 控制接口，供 CLI、MCP Server 及任意本地脚本调用。
/// </summary>
internal sealed class HttpApiServer : IDisposable
{
    private readonly MainForm _host;
    private readonly AgentClient _agent;
    private readonly int _port;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _poolGate = new(1);
    private readonly bool _poolMode;
    private PoolAccess? _poolAccess;

    internal HttpApiServer(MainForm host, AgentClient agent, int port, bool poolMode)
    {
        _host = host;
        _agent = agent;
        _port = port;
        _poolMode = poolMode;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    internal void Start()
    {
        _listener.Start();
        try { if (_poolMode) _poolAccess = new PoolAccess(); }
        catch { _listener.Close(); throw; }
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext? ctx = null;
            try
            {
                ctx = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
            }
            catch (ObjectDisposedException) { break; }
            catch (HttpListenerException) { break; }
            catch { }
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        bool enteredPoolGate = false;
        try
        {
            string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
            if (string.IsNullOrEmpty(path)) path = "/";
            string method = req.HttpMethod.ToUpperInvariant();
            int session = 0;
            DateTimeOffset started = default;
            if (req.Headers["Origin"] != null || req.Headers["Sec-Fetch-Site"] == "cross-site")
            {
                await WriteJsonAsync(res, 403, new { ok = false, error = "Direct local clients only." });
                return;
            }
            if (_poolMode && !(method == "GET" && path is "/" or "/status"))
            {
                if (_poolAccess?.IsAuthorized(req.Headers["X-Seat-Token"]) != true)
                {
                    await WriteJsonAsync(res, 403, new { ok = false, error = "Invalid local controller token." });
                    return;
                }
                if (path == "/setup/present" && method == "POST")
                {
                    _host.PresentPendingSetup(req.Headers["X-Seat-Controller"]);
                    await WriteJsonAsync(res, 200, new { ok = true, data = _host.GetStatusObject() });
                    return;
                }
                if (!path.StartsWith("/guarded/", StringComparison.Ordinal))
                {
                    await WriteJsonAsync(res, 404, new { ok = false, error = "Use the guarded pool endpoint." });
                    return;
                }
                path = path["/guarded".Length..];
                // A capture or input already in flight must finish before the native credential window opens.
                await _poolGate.WaitAsync(ct);
                enteredPoolGate = true;
                if (path is "/seat/connect" or "/seat/logoff")
                {
                    await WriteJsonAsync(res, 403, new { ok = false, error = "Use the interactive controller for session lifecycle." });
                    return;
                }
                if (!int.TryParse(req.Headers["X-Seat-Session"], out session) ||
                    !DateTimeOffset.TryParse(req.Headers["X-Seat-Agent-Started"], out started) ||
                    !_host.MatchesIdentity(session, started))
                {
                    await WriteJsonAsync(res, 409, new { ok = false, error = "The pinned seat identity is not online." });
                    return;
                }
                if (method != "POST" && !(method == "GET" && path is "/status" or "/gpu" or "/windows" or "/mouse/pos" or "/screenshot" or "/selftest/read"))
                {
                    await WriteJsonAsync(res, 405, new { ok = false, error = "Unsupported request method." });
                    return;
                }
                if (_host.NativeLoginActive && !SeatConstants.IsLoginManagementPath(path))
                {
                    await WriteJsonAsync(res, 409, new { ok = false, error = "This workstation is reserved for local Windows sign-in." });
                    return;
                }
                if ((path is "/seat/operator" or "/seat/operator-hide" or "/seat/shutdown" || _host.OperatorDesktop) &&
                    req.Headers["X-Seat-Controller"] != _host.ControllerInstance)
                {
                    await WriteJsonAsync(res, 409, new { ok = false, error = "The native controller instance changed." });
                    return;
                }
                if (_host.OperatorDesktop && path is "/seat/login" or "/seat/hide")
                {
                    await WriteJsonAsync(res,409,new {ok=false,error="The workstation is reserved for the operator."});
                    return;
                }
            }

            JsonElement? body = null;
            if (method == "POST" && req.HasEntityBody)
            {
                using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                string rawBody = await sr.ReadToEndAsync(ct);
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    body = doc.RootElement.Clone();
                }
            }

            async Task<DesktopReadiness?> ReadinessOrConflict()
            {
                try { return await _host.ReadDesktopReadinessAsync(session, started, ct); }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or
                    OperationCanceledException or JsonException or System.ComponentModel.Win32Exception)
                {
                    await WriteJsonAsync(res, 409, new { ok = false, error = "The pinned desktop readiness could not be verified." });
                    return null;
                }
            }

            switch (path)
            {
                case "/seat/shutdown" when _poolMode && method=="POST":
                {
                    SeatShutdown target;
                    try { target=SeatShutdown.Parse(body); }
                    catch(ArgumentException error)
                    {
                        await WriteJsonAsync(res,400,new {ok=false,error=error.Message});
                        return;
                    }
                    object receipt;
                    try { receipt=await _host.ShutdownVerifiedDesktopAsync(target,session,started,ct); }
                    catch(Exception error) when(error is InvalidOperationException or IOException or TimeoutException or
                        UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    {
                        await WriteJsonAsync(res,409,new {ok=false,error=error.Message});
                        return;
                    }
                    // Only a verified old-logon disappearance reaches here. Even a lost reply must not
                    // leave an empty controller occupying the canonical port.
                    try { await WriteJsonAsync(res,200,new {ok=true,data=receipt}); }
                    finally { _host.ExitAfterVerifiedShutdown(); }
                    return;
                }
                case "/seat/operator" when _poolMode && method=="POST":
                case "/seat/operator-hide" when _poolMode && method=="POST":
                    try
                    {
                        if(path=="/seat/operator") _host.OpenNativeLogin(session,started,true);
                        else _host.HideOperatorDesktop(session,started,GetBool(body,"onlyIfClosed") ?? true);
                    }
                    catch(InvalidOperationException ex)
                    {
                        await WriteJsonAsync(res,409,new {ok=false,error=ex.Message});
                        return;
                    }
                    await WriteJsonAsync(res,200,new {ok=true,data=_host.GetStatusObject()});
                    return;
                case "/seat/readiness" when _poolMode && method == "POST":
                    if (body.HasValue && (body.Value.ValueKind != JsonValueKind.Object || body.Value.EnumerateObject().Any()))
                    {
                        await WriteJsonAsync(res, 400, new { ok = false, error = "Readiness accepts an empty object." });
                        return;
                    }
                    var readiness = await ReadinessOrConflict();
                    if (readiness != null) await WriteJsonAsync(res, 200, new { ok = true, data = readiness });
                    return;
                case "/":
                case "/status":
                    await WriteJsonAsync(res, 200, new { ok = true, data = _host.GetStatusObject() });
                    return;

                case "/seat/connect":
                {
                    bool recreate = GetBool(body, "recreateIfNoAgent") ?? true;
                    int? w = GetInt(body, "width");
                    int? h = GetInt(body, "height");
                    var st = await _host.EnsureConnectedAsync(recreate, w, h);
                    await WriteJsonAsync(res, 200, new { ok = true, data = st });
                    return;
                }

                case "/seat/login" when _poolMode:
                    if (body is { } loginBody)
                    {
                        if (loginBody.ValueKind != JsonValueKind.Object || loginBody.TryGetProperty("requireLocked", out var flag) &&
                            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            await WriteJsonAsync(res, 400, new { ok = false, error = "Use a boolean requireLocked option." });
                            return;
                        }
                        if (GetBool(body, "requireLocked") == true)
                        {
                            var locked = await ReadinessOrConflict();
                            if (locked == null) return;
                            if (!locked.CanPresentLockedLogin())
                            {
                                await WriteJsonAsync(res, 409, new { ok = false, error = "The pinned child has no verified idle lock screen." });
                                return;
                            }
                        }
                    }
                    try { _host.OpenNativeLogin(session, started); }
                    catch (InvalidOperationException)
                    {
                        await WriteJsonAsync(res, 409, new { ok = false, error = "The pinned workstation is unavailable." });
                        return;
                    }
                    await WriteJsonAsync(res, 200, new { ok = true, data = _host.GetStatusObject() });
                    return;

                case "/seat/show":
                    _host.ShowWindowOnScreen();
                    await WriteJsonAsync(res, 200, new { ok = true, data = _host.GetStatusObject() });
                    return;

                case "/seat/hide":
                    _host.HideOffscreenKeepAlive();
                    await WriteJsonAsync(res, 200, new { ok = true, data = _host.GetStatusObject() });
                    return;

                case "/seat/viewonly":
                {
                    bool vo = GetBool(body, "viewOnly") ?? true;
                    if(_poolMode && (!vo || !_host.CanLockForMonitor()))
                    {
                        await WriteJsonAsync(res,409,new {ok=false,error="Return the native desktop before changing its input mode."});
                        return;
                    }
                    _host.SetViewOnly(vo);
                    await WriteJsonAsync(res, 200, new { ok = true, data = _host.GetStatusObject() });
                    return;
                }
                case "/seat/cursor" when _poolMode:
                    _host.SetShowAiCursor(GetBool(body, "show") ?? throw new ArgumentException("Missing show."));
                    await WriteJsonAsync(res, 200, new { ok = true, data = _host.GetStatusObject() });
                    return;
                case "/seat/resize" when _poolMode:
                {
                    var result = await _host.ResizeAsync(GetInt(body, "width") ?? 0, GetInt(body, "height") ?? 0, ct);
                    await WriteJsonAsync(res, 200, new { ok = true, data = result });
                    return;
                }
                case "/input/release" when _poolMode:
                    await ForwardAsync(res, "input_release", null, ct);
                    return;
                case "/task/cleanup" when _poolMode:
                    await ForwardAsync(res, "task_cleanup", body, ct);
                    return;

                case "/seat/logoff":
                {
                    var st = await _host.LogoffChildAsync(confirm: false);
                    await WriteJsonAsync(res, 200, new { ok = true, data = st });
                    return;
                }

                case "/gpu":
                {
                    await EnsureSeatReadyAsync();
                    var data = await _agent.CallAsync("gpu", null, 10000, ct);
                    await WriteJsonAsync(res, 200, new { ok = true, data });
                    return;
                }

                case "/screenshot":
                {
                    await EnsureSeatReadyAsync();
                    string engine = req.QueryString["engine"] ?? GetStr(body, "engine") ?? "auto";
                    string format = req.QueryString["format"] ?? GetStr(body, "format") ?? "png";
                    int quality = int.TryParse(req.QueryString["quality"], out int q) ? q : (GetInt(body, "quality") ?? 85);
                    bool raw = req.QueryString["raw"] == "1" || string.Equals(req.QueryString["raw"], "true", StringComparison.OrdinalIgnoreCase);

                    var data = await _agent.CallAsync("screenshot", new { engine, format, quality }, 12000, ct);
                    if (raw)
                    {
                        var shot = data.Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
                        byte[] imgBytes = Convert.FromBase64String(shot.ImageBase64);
                        res.StatusCode = 200;
                        res.ContentType = shot.MimeType;
                        res.Headers["X-Capture-Engine"] = shot.Engine;
                        res.Headers["X-Capture-Width"] = shot.Width.ToString();
                        res.Headers["X-Capture-Height"] = shot.Height.ToString();
                        res.Headers["X-Capture-Ms"] = shot.CaptureMs.ToString();
                        res.ContentLength64 = imgBytes.Length;
                        await res.OutputStream.WriteAsync(imgBytes, ct);
                        res.Close();
                        return;
                    }
                    await WriteJsonAsync(res, 200, new { ok = true, data });
                    return;
                }

                case "/mouse/move":
                {
                    await EnsureSeatReadyAsync();
                    var data = await _agent.CallAsync("mouse_move", body, 12000, ct);
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("x", out var x) && data.TryGetProperty("y", out var y))
                        _host.NotifyAiMouseMove(x.GetInt32(), y.GetInt32());
                    await WriteJsonAsync(res, 200, new { ok = true, data });
                    return;
                }
                case "/mouse/click":
                {
                    await EnsureSeatReadyAsync();
                    var data = await _agent.CallAsync("mouse_click", body, 12000, ct);
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("x", out var x) && data.TryGetProperty("y", out var y))
                    {
                        string btn = data.TryGetProperty("button", out var b) ? (b.GetString() ?? "left") : "left";
                        string act = data.TryGetProperty("action", out var a) ? (a.GetString() ?? "click") : "click";
                        _host.NotifyAiMouseClick(x.GetInt32(), y.GetInt32(), btn, act);
                    }
                    await WriteJsonAsync(res, 200, new { ok = true, data });
                    return;
                }
                case "/mouse/drag":
                {
                    await EnsureSeatReadyAsync();
                    var data = await _agent.CallAsync("mouse_drag", body, 12000, ct);
                    if (data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("x1", out var x1) && data.TryGetProperty("y1", out var y1) &&
                        data.TryGetProperty("x2", out var x2) && data.TryGetProperty("y2", out var y2))
                    {
                        _host.NotifyAiMouseDrag(x1.GetInt32(), y1.GetInt32(), x2.GetInt32(), y2.GetInt32());
                    }
                    await WriteJsonAsync(res, 200, new { ok = true, data });
                    return;
                }
                case "/mouse/scroll":
                {
                    await EnsureSeatReadyAsync();
                    var data = await _agent.CallAsync("mouse_scroll", body, 12000, ct);
                    if (GetInt(body, "x") is int sx && GetInt(body, "y") is int sy)
                        _host.NotifyAiMouseMove(sx, sy);
                    await WriteJsonAsync(res, 200, new { ok = true, data });
                    return;
                }
                case "/mouse/pos":
                    await ForwardAsync(res, "mouse_pos", null, ct);
                    return;

                case "/keyboard/type":
                    await ForwardAsync(res, "keyboard_type", body, ct);
                    return;
                case "/keyboard/press":
                    await ForwardAsync(res, "keyboard_press", body, ct);
                    return;
                case "/keyboard/hotkey":
                    await ForwardAsync(res, "keyboard_hotkey", body, ct);
                    return;

                case "/app/launch":
                    if (_poolMode && string.IsNullOrWhiteSpace(GetStr(body, "taskId")))
                        throw new ArgumentException("Pool application launch requires taskId.");
                    await ForwardAsync(res, "app_launch", body, ct);
                    return;
                case "/windows":
                    await ForwardAsync(res, "window_list", null, ct);
                    return;
                case "/windows/focus":
                    await ForwardAsync(res, "window_focus", body, ct);
                    return;

                case "/selftest/open":
                    await ForwardAsync(res, "selftest_open", null, ct);
                    return;
                case "/selftest/read":
                    await ForwardAsync(res, "selftest_read", null, ct);
                    return;
                case "/selftest/close":
                    await ForwardAsync(res, "selftest_close", null, ct);
                    return;

                default:
                    await WriteJsonAsync(res, 404, new { ok = false, error = $"Unknown endpoint: {path}" });
                    return;
            }
        }
        catch (Exception ex)
        {
            try { await WriteJsonAsync(res, 500, new { ok = false, error = ex.Message }); } catch { }
        }
        finally { if (enteredPoolGate) _poolGate.Release(); }
    }

    private async Task EnsureSeatReadyAsync()
    {
        if (!_host.IsRdpConnected || !_host.IsAgentOnline)
        {
            if (_poolMode) throw new InvalidOperationException("The pinned desktop is offline.");
            await _host.EnsureConnectedAsync(recreateIfNoAgent: true);
        }
    }

    private async Task ForwardAsync(HttpListenerResponse res, string action, JsonElement? body, CancellationToken ct)
    {
        await EnsureSeatReadyAsync();
        var data = await _agent.CallAsync(action, body, 12000, ct);
        await WriteJsonAsync(res, 200, new { ok = true, data });
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, SeatConstants.JsonOptions);
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static string? GetStr(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int? GetInt(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.TryGetInt32(out int n)
            ? n : null;

    private static bool? GetBool(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : null;

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        _poolAccess?.Dispose();
        _cts.Dispose();
    }
}
