using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using AiDesktopSeat.Core;

namespace AiDesktopSeat;

/// <summary>
/// 主控端调用子会话内 SeatAgent 的管道客户端，每次通讯前/握手时严格核验子会话 ID 与用户 SID。
/// </summary>
internal sealed class AgentClient
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetNamedPipeServerSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out uint sessionId);
    [System.Runtime.InteropServices.DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out uint processId);
    private AgentHelloInfo? _pinnedAgent;
    internal bool HasPin => _pinnedAgent != null;
    internal void PinSession(AgentHelloInfo hello) {
        int session = hello.SessionId;
        if(session<=0 || session==System.Diagnostics.Process.GetCurrentProcess().SessionId) throw new InvalidOperationException("Parent/service session cannot be pinned.");
        if(_pinnedAgent != null && (_pinnedAgent.SessionId != session || _pinnedAgent.ProcessId != hello.ProcessId || _pinnedAgent.StartedAtUtc != hello.StartedAtUtc))
            throw new InvalidOperationException("Seat cannot change its pinned agent.");
        _pinnedAgent=hello;
    }
    private readonly string _pipeName = SeatConstants.GetPipeName();
    private readonly string _expectedSid;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
    private static extern bool WaitNamedPipeW(string name, uint milliseconds);

    internal bool PipeExists()
    {
        if (WaitNamedPipeW(@"\\.\pipe\" + _pipeName, 100)) return true;
        int error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        return error switch {
            2 or 3 => false, // file/path not found
            121 or 231 => true, // timeout or busy
            _ => throw new System.ComponentModel.Win32Exception(error)
        };
    }

    internal AgentClient()
    {
        using var id = WindowsIdentity.GetCurrent();
        _expectedSid = id.User?.Value ?? "";
    }

    internal async Task<JsonElement> CallAsync(string action, object? parameters = null, int timeoutMs = 10000, CancellationToken ct = default)
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        await pipe.ConnectAsync(timeoutMs, cts.Token);
        if(!GetNamedPipeServerSessionId(pipe.SafePipeHandle,out uint serverSession))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        if(serverSession==0 || serverSession==System.Diagnostics.Process.GetCurrentProcess().SessionId)
            throw new InvalidOperationException("Pipe server is in parent/service session; input refused.");
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out uint serverPid))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        var pinned = _pinnedAgent;
        if(pinned != null && (serverSession != pinned.SessionId || serverPid != pinned.ProcessId))
            throw new InvalidOperationException("Pipe server session differs from the pinned seat.");
        if(action!="hello" && pinned == null)
            throw new InvalidOperationException("Input/control requires a verified pinned session.");

        JsonElement? paramElement = parameters == null
            ? null
            : JsonSerializer.SerializeToElement(parameters, SeatConstants.JsonOptions);

        await FramedStream.WriteJsonAsync(pipe, new PipeRequest { Action = action, Params = paramElement, ExpectedAgentStartedAt = pinned?.StartedAtUtc }, cts.Token);
        string? raw = await FramedStream.ReadStringAsync(pipe, cts.Token);
        if (string.IsNullOrEmpty(raw))
            throw new IOException("子桌面代理返回空响应");

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
        if (!ok)
        {
            string err = root.TryGetProperty("error", out var errEl) ? (errEl.GetString() ?? "未知错误") : "未知错误";
            throw new InvalidOperationException(err);
        }

        var data = root.TryGetProperty("data", out var dataEl) ? dataEl.Clone() : default;
        if(action=="hello") {
            var hello=data.Deserialize<AgentHelloInfo>(SeatConstants.JsonOptions);
            if(hello==null || hello.ProcessId!=serverPid || hello.SessionId!=(int)serverSession ||
                (pinned != null && hello.StartedAtUtc != pinned.StartedAtUtc) || !string.Equals(hello.UserSid,_expectedSid,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Agent hello does not match pipe peer session/account.");
        }
        return data;
    }

    internal async Task<AgentHelloInfo?> TryVerifyHelloAsync(uint? expectedChildSessionId, int timeoutMs = 1500)
    {
        try
        {
            var data = await CallAsync("hello", null, timeoutMs);
            var hello = data.Deserialize<AgentHelloInfo>(SeatConstants.JsonOptions);
            if (hello == null || !hello.IsRemoteSession || !string.Equals(hello.UserSid, _expectedSid, StringComparison.OrdinalIgnoreCase) ||
                expectedChildSessionId.HasValue && hello.SessionId != (int)expectedChildSessionId.Value)
            { LastHelloResult="identity-mismatch"; return null; }
            LastHelloResult="verified";
            return hello;
        }
        catch(Exception error)
        {
            LastHelloResult=error switch {
                TimeoutException or OperationCanceledException => "pipe-timeout",
                UnauthorizedAccessException => "pipe-access-denied",
                InvalidOperationException => "peer-rejected",
                _ => error.GetType().Name
            };
            return null;
        }
    }
    internal string? LastHelloResult { get; private set; }
}
