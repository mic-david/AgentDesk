using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using AiDesktopSeat.Core;
using AgentDesk.Core;

namespace AiDesktopSeat;

internal sealed class SeatProvisioner
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(3) };
    private readonly int _parent = Process.GetCurrentProcess().SessionId;
    private readonly string _sid;
    private readonly SeatLaunchOptions _options;
    private readonly TaskWakeLease? _wake;
    private OperatorAttemptClaim? _operatorClaim;
    private int Number => _options.Number;
    private string Id => SeatAddress.Id(Number);
    private static string Url(int number) => $"http://127.0.0.1:{SeatAddress.Port(number)}";

    private SeatProvisioner(SeatLaunchOptions options,TaskWakeLease? wake)
    {
        _options = options;
        _wake=wake;
        using var account = WindowsIdentity.GetCurrent();
        _sid = account.User?.Value ?? throw new InvalidOperationException("Missing Windows account identity.");
        if (_parent <= 0) throw new InvalidOperationException("No interactive parent session.");
    }

    internal static int Run(int number, string[] args)
    {
        try
        {
            var options=SeatLaunchOptions.Parse(number,args);
            using var wake=TaskWakeLease.Open(TaskWake.Parse(SeatAddress.Id(number),args));
            var provisioner = new SeatProvisioner(options,wake);
            bool check = args.Contains("--check-only", StringComparer.Ordinal);
            var recovery = OperatorRecovery.Parse(args, provisioner._parent);
            provisioner._operatorClaim=recovery!=null?OperatorAttemptClaim.Parse(SeatAddress.Id(number),args):null;
            using var operatorLease=provisioner._operatorClaim is {} claim?OperatorAttemptLease.Open(SeatAddress.Id(number),claim,viaHelper:false):null;
            // Re-present the existing credential surface while its original creator still holds the pool mutex.
            // The server checks the per-user token, instance id, login state, and absence of a pinned child.
            if (!check && recovery != null && Environment.UserInteractive && !NativeWts.IsAppContainer() &&
                ReadStatus(number).GetAwaiter().GetResult() is JsonElement existing &&
                existing.TryGetProperty("setupLoginPending", out var pending) && pending.ValueKind == JsonValueKind.True)
            {
                provisioner.AssertController(existing, number);
                string instance = provisioner.PresentPending(existing).GetAwaiter().GetResult();
                Console.WriteLine(JsonSerializer.Serialize(provisioner.WaitForDesktop(null, instance).GetAwaiter().GetResult()));
                return 0;
            }
            using var mutex = new Mutex(false, @"Local\AgentDesk_Pool_Create");
            bool held = false;
            try
            {
                if (!check)
                {
                    try
                    {
                        var timer=Stopwatch.StartNew();
                        while (!held && timer.Elapsed<TimeSpan.FromSeconds(220))
                        {
                            wake?.Verify();
                            operatorLease?.Verify();
                            held=mutex.WaitOne(TimeSpan.FromMilliseconds(650));
                        }
                    }
                    catch (AbandonedMutexException) { held = true; }
                    if (!held) throw new TimeoutException("Another desktop sign-in is still in progress.");
                }
                object result = provisioner.EnsureAsync(check, recovery).GetAwaiter().GetResult();
                Console.WriteLine(JsonSerializer.Serialize(result));
                return 0;
            }
            finally { if (held) mutex.ReleaseMutex(); }
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
    }

    private static async Task<JsonElement?> ReadStatus(int number)
    {
        try
        {
            using var response = await Http.GetAsync(Url(number) + "/status");
            response.EnsureSuccessStatusCode();
            JsonElement envelope = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (!envelope.GetProperty("ok").GetBoolean()) throw new IOException("Controller did not report status.");
            return envelope.GetProperty("data");
        }
        catch (HttpRequestException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            return null;
        }
    }

    private void AssertController(JsonElement state, int number)
    {
        if (state.GetProperty("seatId").GetString() != SeatAddress.Id(number) ||
            state.GetProperty("hostSessionId").GetInt32() != _parent || state.GetProperty("hostUserSid").GetString() != _sid)
            throw new InvalidOperationException($"Controller identity mismatch on port {SeatAddress.Port(number)}.");
    }

    private int Verify(JsonElement state, int number)
    {
        AssertController(state, number);
        if (!state.GetProperty("agentOnline").GetBoolean() || !state.GetProperty("rdpConnected").GetBoolean() ||
            !state.GetProperty("sameAccountDifferentSessions").GetBoolean())
            throw new InvalidOperationException($"Seat {number} has no verified independent desktop.");
        var agent = state.GetProperty("agent");
        int child = state.GetProperty("childSessionId").GetInt32();
        if (child <= 0 || child == _parent || agent.GetProperty("sessionId").GetInt32() != child ||
            !agent.GetProperty("isRemoteSession").GetBoolean() || agent.GetProperty("userSid").GetString() != _sid)
            throw new InvalidOperationException($"Seat {number} failed agent isolation checks.");
        return child;
    }

    private async Task<HashSet<int>> OtherSessions()
    {
        var numbers = _options.Peers.Where(n => n != Number);
        var peers = await Task.WhenAll(numbers.Select(async n => (number:n, state:await ReadStatus(n))));
        var sessions = new HashSet<int>();
        foreach (var (number, state) in peers)
        {
            if (!state.HasValue) continue;
            AssertController(state.Value, number);
            if (state.Value.GetProperty("agentOnline").GetBoolean() && !sessions.Add(Verify(state.Value, number)))
                throw new InvalidOperationException("Duplicate session in the workstation pool.");
        }
        return sessions;
    }

    private async Task<bool> UnclaimedByControllers(string seatId, int child)
    {
        if (!SeatAddress.TryNumber(seatId, out int candidate) || !_options.Peers.Contains(candidate)) return false;
        var controllers = await Task.WhenAll(_options.Peers.Select(async n=>(number:n,state:await ReadStatus(n))));
        foreach (var (number, state) in controllers)
        {
            if (state is not { } controller) continue;
            AssertController(controller,number);
            if (controller.GetProperty("seatId").GetString()==seatId ||
                controller.TryGetProperty("childSessionId",out var pinned) && pinned.ValueKind==JsonValueKind.Number && pinned.GetInt32()==child ||
                controller.TryGetProperty("agent",out var agent) && agent.ValueKind==JsonValueKind.Object &&
                agent.GetProperty("sessionId").GetInt32()==child) return false;
        }
        return true;
    }

    private async Task<object> EnsureAsync(bool check, OperatorRecovery? recovery)
    {
        _wake?.Verify();
        var peers = await OtherSessions();
        var current = await ReadStatus(Number);
        bool needsDesktop = !Environment.UserInteractive || NativeWts.IsAppContainer();
        if (current.HasValue)
        {
            AssertController(current.Value, Number);
            if (_wake!=null)
                throw new InvalidOperationException("existing_session_needs_reconnect: 目标工位已有控制器，请由 AgentDesk 重新核对其身份。");
            if (!current.Value.GetProperty("agentOnline").GetBoolean())
            {
                if (!check && recovery != null && !needsDesktop &&
                    current.Value.TryGetProperty("setupLoginPending", out var pending) && pending.ValueKind == JsonValueKind.True)
                {
                    string instance = await PresentPending(current.Value);
                    return await WaitForDesktop(null, instance);
                }
                throw new InvalidOperationException("existing_session_needs_reconnect: 控制器仍在运行，尚未核实目标桌面。请查看 Windows 工位窗口的登录或连接提示，再重试。");
            }
            int child = Verify(current.Value, Number);
            if (peers.Contains(child)) throw new InvalidOperationException("Duplicate session in the workstation pool.");
            if (recovery?.Session is int previous)
            {
                var agent = current.Value.GetProperty("agent");
                if (child != previous || agent.GetProperty("processId").GetInt32() != recovery.Pid ||
                    agent.GetProperty("startedAtUtc").GetDateTimeOffset() != recovery.Started)
                    throw new InvalidOperationException("seat_identity_mismatch: 当前控制器与原工位登记身份不同，请刷新工位列表。");
            }
            return new { ready = true, reused = true, seatId = Id, sessionId = child, build = current.Value.GetProperty("build").GetString() };
        }
        if (check && recovery == null) return new { ready = false, seatId = Id, requiresInteractiveHost = needsDesktop, verifiedPeers = peers.Count };
        if (needsDesktop) throw new InvalidOperationException("interactive_desktop_required: 请从同一 Windows 账户的正常桌面打开 AgentDesk，再启动工位。");
        if (recovery != null)
        {
            bool reconnect = recovery.CanReconnect(Id, _parent, _sid, peers);
            if (!check)
            {
                if (reconnect) recovery.ConfirmReplacement(Id);
                if (!reconnect) await OrphanRecovery.Offer(Id,recovery,_parent,_sid,peers,UnclaimedByControllers);
                // A local confirmation can stay open. Re-read controller ownership before the fresh login.
                peers = await OtherSessions();
                if (await ReadStatus(Number) != null)
                    throw new IOException("seat_identity_mismatch: 目标工位控制器状态已变化，请刷新工位后重试。");
            }
            await recovery.VerifyBeforeOpening(Id, _parent, _sid, peers, reconnect);
        }
        else if (_wake!=null)
        {
            TaskWake.RequireKnownSessions(NativeWts.TaskDesktopSessions(_parent),peers);
            // This is a read-only deployment, agent and WTS preflight. Only the operator branch above may offer recovery.
            await new OperatorRecovery(null,null,null).VerifyBeforeOpening(Id,_parent,_sid,peers);
        }
        else if (peers.Count == 0) throw new InvalidOperationException("deployment_not_ready: 当前没有在线工位，请在 AgentDesk 中点击启动或恢复工位。");
        if (check) return new { ready = false, seatId = Id, canOpenFreshLogin = true, verifiedPeers = peers.Count };

        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Normal };
        foreach (string arg in new[] {
            "--pool", "--autoconnect", "--seat", Id, "--controller-port", _options.ControllerPort.ToString(CultureInfo.InvariantCulture),
            "--initial-width", _options.InitialSize.Width.ToString(CultureInfo.InvariantCulture),
            "--initial-height", _options.InitialSize.Height.ToString(CultureInfo.InvariantCulture)
        }) info.ArgumentList.Add(arg);
        if (_options.EnableFrameBufferRedirection) info.ArgumentList.Add("--enable-frame-buffer-redirection");
        if (recovery != null) info.ArgumentList.Add("--operator-start");
        _operatorClaim?.AddArguments(info);
        if (recovery?.Session is int previousSeat && !peers.Contains(previousSeat))
        {
            info.ArgumentList.Add("--operator-previous-session");
            info.ArgumentList.Add(previousSeat.ToString(CultureInfo.InvariantCulture));
            if (recovery.ReconnectLogon is { } logon)
            {
                info.ArgumentList.Add("--operator-session-logon");
                info.ArgumentList.Add(logon.UtcTicks.ToString(CultureInfo.InvariantCulture));
            }
        }
        _wake?.Claim.AddControllerArguments(info,peers);
        _wake?.Verify();
        using var controller = ControllerProcess.Start(info);
        return await WaitForDesktop(controller, null);
    }

    private string TokenPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "controllers", Id + ".token");

    private async Task<string> PresentPending(JsonElement state)
    {
        string? instance = state.GetProperty("controllerInstance").GetString();
        if (!Guid.TryParseExact(instance, "N", out _)) throw new IOException("seat_identity_mismatch: 工位控制器实例标识无效。");
        using var show = new HttpRequestMessage(HttpMethod.Post, Url(Number) + "/setup/present");
        show.Headers.Add("X-Seat-Token", await File.ReadAllTextAsync(TokenPath()));
        show.Headers.Add("X-Seat-Controller", instance);
        using var response = await Http.SendAsync(show);
        response.EnsureSuccessStatusCode();
        return instance!;
    }

    private async Task<object> WaitForDesktop(Process? controller, string? expectedInstance)
    {
        JsonElement? current = null;
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(190))
        {
            await Task.Delay(650);
            _wake?.Verify();
            current = await ReadStatus(Number);
            if (current is { } state)
            {
                AssertController(state, Number);
                if (_wake!=null && (controller!.HasExited || state.GetProperty("taskWakeAttemptId").GetString()!=_wake.Claim.AttemptId ||
                    state.GetProperty("controllerPid").GetInt32()!=controller!.Id))
                    throw new IOException("seat_identity_mismatch: 任务启动控制器的进程或请求标识已变化。");
                if (expectedInstance != null && state.GetProperty("controllerInstance").GetString() != expectedInstance)
                    throw new IOException("seat_identity_mismatch: 登录过程中工位控制器已更换。");
                string? message = state.GetProperty("message").GetString();
                if (message?.StartsWith("Connection failed:", StringComparison.Ordinal) == true) throw new InvalidOperationException("deployment_not_ready: " + message);
                if (state.GetProperty("agentOnline").GetBoolean()) break;
            }
            if (controller?.HasExited == true) throw new InvalidOperationException("deployment_not_ready: 工位登录窗口在连接完成前已关闭，可从 AgentDesk 重试。");
        }
        if (current is not { } connected) throw new TimeoutException("Desktop sign-in did not finish.");
        int session = Verify(connected, Number);
        _wake?.Verify();
        if ((await OtherSessions()).Contains(session)) throw new InvalidOperationException("New seat resolved to a duplicate session.");
        if (!connected.GetProperty("capabilities").GetProperty("guardedRequests").GetBoolean())
            throw new InvalidOperationException("Unexpected controller on new seat port.");
        if (expectedInstance != null)
            return new { ready = true, reused = true, seatId = Id, sessionId = session, build = connected.GetProperty("build").GetString() };

        using var request = new HttpRequestMessage(HttpMethod.Post, Url(Number) + "/guarded/seat/hide");
        request.Headers.Add("X-Seat-Token", await File.ReadAllTextAsync(TokenPath()));
        request.Headers.Add("X-Seat-Session", session.ToString());
        request.Headers.Add("X-Seat-Agent-Started", connected.GetProperty("agent").GetProperty("startedAtUtc").GetString());
        request.Content = JsonContent.Create(new { });
        using var result = await Http.SendAsync(request);
        result.EnsureSuccessStatusCode();
        var hidden = await result.Content.ReadFromJsonAsync<JsonElement>();
        if (!hidden.GetProperty("ok").GetBoolean() || hidden.GetProperty("data").GetProperty("windowVisibleOnScreen").GetBoolean())
            throw new InvalidOperationException("Desktop is ready but preview could not be hidden.");
        if (_wake!=null)
        {
            var final=hidden.GetProperty("data");
            if (controller!.HasExited || Verify(final,Number)!=session)
                throw new InvalidOperationException("seat_identity_mismatch: 任务工位尚未确认隐藏、只读及登录结束。");
            var receipt=_wake.Claim.Receipt(connected,final,controller.Id,session);
            _wake.Verify();
            return receipt;
        }
        return new { ready = true, reused = false, seatId = Id, sessionId = session, build = connected.GetProperty("build").GetString() };
    }
}
