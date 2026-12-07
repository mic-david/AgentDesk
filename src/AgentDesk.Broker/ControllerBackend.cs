using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentDesk.Core;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AgentDesk.AdapterTests")]

namespace AgentDesk.Broker;

internal interface ISystemWindowVerifier : IDisposable
{
    SystemWindowEvidence? Verify(int pid,int expectedSessionId,long hwnd);
    string? FailureReason => null;
}

/// <summary>Controls only the explicitly configured, pinned same-account MultiSessionSeat hosts.</summary>
public sealed partial class ControllerBackend : ISeatBackend, INativeOperatorBackend, IAgentWakeBackend, ICleanupReportBackend, ISystemWindowClassifier, ISeatShutdownBackend
{
    internal const string TextInputWindowClass="Windows.UI.Core.CoreWindow";
    static readonly Dictionary<string,string> Paths = new(StringComparer.Ordinal) {
        ["screenshot"]="/screenshot", ["mouse_pos"]="/mouse/pos", ["mouse_move"]="/mouse/move",
        ["mouse_click"]="/mouse/click", ["mouse_drag"]="/mouse/drag", ["mouse_scroll"]="/mouse/scroll",
        ["keyboard_type"]="/keyboard/type", ["keyboard_press"]="/keyboard/press", ["keyboard_hotkey"]="/keyboard/hotkey",
        ["window_list"]="/windows", ["window_focus"]="/windows/focus", ["app_launch"]="/app/launch",
        ["selftest_open"]="/selftest/open", ["selftest_read"]="/selftest/read", ["selftest_close"]="/selftest/close",
        ["resize"]="/seat/resize", ["cursor"]="/seat/cursor"
    };

    readonly string _receiptDir;
    readonly string _controllerTokenDir;
    readonly string _sid;
    readonly int _parentSession;
    readonly Func<ISystemWindowVerifier> _createSystemWindowVerifier;
    static readonly JsonElement Empty = DeskJson.Element(new {});

    public ControllerBackend() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "receipts")) { }

    public ControllerBackend(string receiptDirectory,string? controllerTokenDirectory=null) :
        this(receiptDirectory,controllerTokenDirectory,static ()=>OperatingSystem.IsWindows()
            ?new TextInputHostVerifier():throw new PlatformNotSupportedException("This backend requires Windows.")) { }

    internal ControllerBackend(string receiptDirectory,string? controllerTokenDirectory,Func<ISystemWindowVerifier> createSystemWindowVerifier)
    {
        _createSystemWindowVerifier=createSystemWindowVerifier;
        _receiptDir = Path.GetFullPath(receiptDirectory);
        _controllerTokenDir = Path.GetFullPath(controllerTokenDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AgentDesk","controllers"));
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This backend requires Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        _sid = identity.User?.Value ?? throw new InvalidOperationException("Cannot verify the active Windows account.");
        using var process = Process.GetCurrentProcess();
        _parentSession = process.SessionId;
    }

    sealed record Peer(string Id, string Identity, int Session, int Pid, string Started, int Width, int Height,
        bool Guarded, bool LocalToken, bool Release, bool Processes, bool Resize, bool Cursor,
        bool ViewOnly, bool Visible, bool CanOpenLogin, bool DedicatedLogin, bool LoginReserved, bool Wake,
        string? WakeAttemptId,int? ControllerPid,long AgentStartUtcTicks,string? ControllerInstance,bool OperatorControls,bool GuardedShutdown);
    sealed record FixtureReceipt(string Identity, string TaskId, long Hwnd);

    static bool Flag(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    static DeskException Conflict(string message) => new(409, "backend_identity", message);
    static DeskException Unsupported(string message) => new(422, "unsupported_action", message);
    static DeskException Bad(string message) => new(400, "invalid_args", message);
    sealed class ControllerResponseError(HttpStatusCode status,string message) : IOException(message)
    {
        internal HttpStatusCode Status { get; }=status;
    }

    // Each transaction checks status, issues commands and checks status again over one TCP connection.
    // Refuse automatic reconnects and replay. Older HTTP hosts have no per-request generation header.
    static HttpClient Connect(SeatConfig seat)
    {
        if (!Regex.IsMatch(seat.Id, @"\A[A-Za-z0-9-]{1,32}\z") ||
            !Uri.TryCreate(seat.Url, UriKind.Absolute, out var url) ||
            url.Scheme != "http" || url.Host != "127.0.0.1" || url.AbsolutePath != "/" ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0 || url.Query.Length != 0)
            throw new ArgumentException("A seat needs a simple ID and an explicit http://127.0.0.1:<port> controller address.");
        int attempts = 0;
        var handler = new SocketsHttpHandler {
            AllowAutoRedirect=false, UseProxy=false, UseCookies=false, MaxConnectionsPerServer=1,
            ConnectCallback=async (_, ct) => {
                if (Interlocked.Increment(ref attempts) != 1) throw new IOException("The controller connection changed during the operation.");
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try {
                    await socket.ConnectAsync(IPAddress.Loopback, url.Port, ct);
                    return new NetworkStream(socket, ownsSocket:true);
                } catch { socket.Dispose(); throw; }
            }
        };
        return new HttpClient(handler) {
            BaseAddress=url, DefaultRequestVersion=HttpVersion.Version11, DefaultVersionPolicy=HttpVersionPolicy.RequestVersionExact,
            Timeout=TimeSpan.FromSeconds(35), MaxResponseContentBufferSize=48 * 1024 * 1024
        };
    }

    async Task<Peer> Identify(HttpClient client, SeatConfig seat, string? expected=null, bool allowOperatorInput=false,
        CancellationToken stop=default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = await client.GetAsync("/status", timeout.Token);
        return ParseStatus(await Data(response),seat,expected,allowOperatorInput);
    }

    Peer ParseStatus(JsonElement st, SeatConfig seat, string? expected, bool allowOperatorInput=false)
    {
        if (st.GetProperty("seatId").GetString() != seat.Id || st.GetProperty("backend").GetString() != "ordinary-wts" ||
            !Flag(st,"rdpConnected") || !Flag(st,"agentOnline") || !Flag(st,"sameAccountDifferentSessions") ||
            st.GetProperty("hostUserSid").GetString() != _sid || st.GetProperty("hostSessionId").GetInt32() != _parentSession)
            throw Conflict("The pool requires the same account, its parent session and an online RDP monitor.");
        if (!st.TryGetProperty("viewOnly",out var view) || view.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            (!allowOperatorInput && (!view.GetBoolean() || Flag(st,"nativeLoginReserved") || Flag(st,"nativeLoginWindowOpen"))))
            throw Conflict("The native RDP monitor is reserved for operator input.");
        var agent = st.GetProperty("agent");
        int session = agent.GetProperty("sessionId").GetInt32(), pid = agent.GetProperty("processId").GetInt32();
        string started = agent.GetProperty("startedAtUtc").GetString()!;
        if (session <= 0 || session == _parentSession || session != st.GetProperty("childSessionId").GetInt32() ||
            agent.GetProperty("userSid").GetString() != _sid || !Flag(agent,"isRemoteSession") || pid <= 0)
            throw Conflict("The agent is not in the pinned independent Windows session.");
        long ticks = agent.GetProperty("startedAtUtc").GetDateTimeOffset().UtcTicks;
        string identity = $"{seat.Id}/{_sid}/{_parentSession}/{session}/{pid}/{ticks}";
        if (expected != null && expected != identity) throw Conflict("The controller agent changed since this workstation was assigned.");
        string? wakeAttempt=ReadInstanceId(st,"taskWakeAttemptId");
        string? controllerInstance=ReadInstanceId(st,"controllerInstance");
        int? controllerPid=null;
        if(st.TryGetProperty("controllerPid",out var process) && process.ValueKind!=JsonValueKind.Null)
        {
            if(process.ValueKind!=JsonValueKind.Number || !process.TryGetInt32(out var parsed) || parsed<=0)
                throw Conflict("The controller returned an invalid process ID.");
            controllerPid=parsed;
        }
        st.TryGetProperty("capabilities", out var caps);
        bool guarded = Flag(caps,"guardedRequests");
        bool dedicatedLogin = guarded && Flag(caps,"nativeLogin");
        bool knownWindowControls = st.TryGetProperty("build",out var build) && build.GetString() is
            "same-account-multiple-experiment-20261206" or "agentdesk-pool-v1";
        bool reportsVisibility = st.TryGetProperty("windowVisibleOnScreen",out var visible) &&
            visible.ValueKind is JsonValueKind.True or JsonValueKind.False;
        bool viewerReleased = st.TryGetProperty("nativeLoginReserved",out var reserved) && reserved.ValueKind==JsonValueKind.False &&
            st.TryGetProperty("nativeLoginWindowOpen",out var loginOpen) && loginOpen.ValueKind==JsonValueKind.False;
        return new Peer(seat.Id, identity, session, pid, started, agent.GetProperty("screenWidth").GetInt32(),
            agent.GetProperty("screenHeight").GetInt32(), guarded, Flag(caps,"localToken"),
            guarded && Flag(caps,"releaseInput"), guarded && Flag(caps,"taskProcesses"),
            guarded && Flag(caps,"dynamicResolution"), guarded && Flag(caps,"cursorOverlay"),
            view.GetBoolean(), reportsVisibility && visible.GetBoolean(),
            reportsVisibility && (knownWindowControls || dedicatedLogin), dedicatedLogin,Flag(st,"nativeLoginReserved"),
            reportsVisibility && dedicatedLogin && Flag(caps,"localToken") && Flag(caps,"releaseInput") && Flag(caps,"desktopReadiness"),
            wakeAttempt,controllerPid,ticks,controllerInstance,Flag(caps,"operatorControls"),viewerReleased && Flag(caps,"guardedShutdown"));
    }

    static string? ReadInstanceId(JsonElement status,string name)
    {
        if (!status.TryGetProperty(name,out var value) || value.ValueKind==JsonValueKind.Null) return null;
        string? text=value.ValueKind==JsonValueKind.String ? value.GetString() : null;
        if (!Guid.TryParseExact(text,"N",out var id) || id.ToString("N")!=text)
            throw Conflict($"The controller returned an invalid {name}.");
        return text;
    }

    static async Task<JsonElement> Data(HttpResponseMessage response)
    {
        var bytes=await response.Content.ReadAsByteArrayAsync();
        if (!response.IsSuccessStatusCode) {
            string detail = response.ReasonPhrase ?? "Request failed";
            try {
                using var failure = JsonDocument.Parse(bytes);
                if (failure.RootElement.TryGetProperty("error",out var err) && err.ValueKind==JsonValueKind.String)
                    detail = err.GetString()!;
            } catch (JsonException) { }
            throw new ControllerResponseError(response.StatusCode,$"Controller returned HTTP {(int)response.StatusCode}: {detail[..Math.Min(detail.Length,400)]}");
        }
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (!Flag(root,"ok") || !root.TryGetProperty("data",out var data))
            throw new IOException(root.TryGetProperty("error",out var error) ? error.GetString() : "Invalid controller response.");
        return data.Clone();
    }

    string TokenFile(Peer p) => Path.Combine(_controllerTokenDir,p.Id+".token");

    async Task<JsonElement> Send(HttpClient client, Peer peer, string path, JsonElement args,CancellationToken stop=default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, (peer.Guarded ? "/guarded" : "") + path) {
            Content = JsonContent.Create(args)
        };
        if (peer.Guarded) {
            request.Headers.Add("X-Seat-Session",peer.Session.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add("X-Seat-Agent-Started",peer.Started);
            if (peer.ControllerInstance!=null) request.Headers.Add("X-Seat-Controller",peer.ControllerInstance);
            if (peer.LocalToken) {
                string token = (await File.ReadAllTextAsync(TokenFile(peer),stop)).Trim();
                if (!Regex.IsMatch(token, @"\A[0-9A-Fa-f]{64}\z")) throw new IOException("Invalid controller credential.");
                request.Headers.Add("X-Seat-Token", token);
            }
        }
        using var response = await client.SendAsync(request,stop);
        return await Data(response);
    }

    static bool CanTrackLocalProcesses(Peer p)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try {
            using var proc = Process.GetProcessById(p.Pid);
            return proc.SessionId == p.Session && proc.ProcessName.Equals("MultiSessionSeatHost",StringComparison.OrdinalIgnoreCase);
        } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    static bool Supported(Peer p, string action) => action switch {
        "resize" => p.Resize, "cursor" => p.Cursor, "app_launch" => p.Processes || (!p.Guarded && CanTrackLocalProcesses(p)),
        _ => Paths.ContainsKey(action)
    };

    public async Task<BackendInfo> ProbeAsync(SeatConfig seat)
    {
        using var client = Connect(seat);
        var p = await Identify(client, seat);
        return Describe(p);
    }

    BackendInfo Describe(Peer p)
    {
        if (p.LocalToken && !File.Exists(TokenFile(p))) throw Conflict("The pool controller credential is unavailable.");
        var capabilities=Paths.Keys.Where(a=>Supported(p,a)).ToList();
        if (p.Release) capabilities.AddRange(["release_input","mouse_hold"]);
        if (p.Processes) capabilities.Add("task_processes");
        if (p.CanOpenLogin) capabilities.Add("native_login");
        if (p.Wake) capabilities.Add("agent_wake");
        if (p.Wake && p.ControllerPid>0 && p.ControllerInstance!=null) capabilities.Add("native_operator");
        if (CanShutdownPeer(p)) capabilities.Add("seat_shutdown");
        return new BackendInfo(p.Identity,p.Session,p.Width,p.Height,capabilities.ToArray(),
            p.WakeAttemptId,p.ControllerPid,p.Pid,p.AgentStartUtcTicks,p.ControllerInstance);
    }

    async Task<Peer> IdentifyAuthenticatedPeer(HttpClient client,SeatConfig config,string expectedIdentity,BackendInfo expectedController)
    {
        var peer=await Identify(client,config,expectedIdentity);
        RequireReportPeer(peer,expectedController);
        // Public status selects the credential scope. Confirm the same peer using its authenticated route.
        var before=ParseStatus(await Send(client,peer,"/status",Empty),config,expectedIdentity);
        RequireReportPeer(before,expectedController);
        RequireReportPeer(before,Describe(peer),exactInstance:true);
        return before;
    }

    public async Task<CleanupWindowRead> ReadCleanupWindowsAsync(SeatConfig config,string expectedIdentity,BackendInfo expectedController)
    {
        using var client=Connect(config);
        var before=await IdentifyAuthenticatedPeer(client,config,expectedIdentity,expectedController);
        var windows=await Send(client,before,"/windows",Empty);
        var after=ParseStatus(await Send(client,before,"/status",Empty),config,expectedIdentity);
        RequireReportPeer(after,Describe(before),exactInstance:true);
        if (windows.ValueKind!=JsonValueKind.Array)
            throw new InvalidDataException("The controller did not return a window list.");
        return new(Describe(after),windows);
    }

    public async Task<SystemWindowCheck> CheckSystemWindowsAsync(SeatConfig config,string expectedIdentity,
        BackendInfo expectedController,IReadOnlyList<SystemWindowCandidate> candidates)
    {
        using var client=Connect(config);
        var before=await IdentifyAuthenticatedPeer(client,config,expectedIdentity,expectedController);
        var initial=IndexWindows(await Send(client,before,"/windows",Empty));
        var requested=candidates.ToHashSet();
        var initialProof=new Dictionary<SystemWindowCandidate,SystemWindowEvidence>();
        var reasons=new Dictionary<SystemWindowCandidate,string>();
        var verifier=_createSystemWindowVerifier();
        bool handedOff=false;
        try
        {
            foreach(var id in requested)
            {
                if(!initial.TryGetValue(id,out var window)) continue;
                if(VerifyWindow(verifier,window,id,before.Session,out var reason) is { } proof) initialProof.Add(id,proof);
                else reasons[id]=reason;
            }
            var windows=await Send(client,before,"/windows",Empty);
            var latest=IndexWindows(windows);
            var after=ParseStatus(await Send(client,before,"/status",Empty),config,expectedIdentity);
            RequireReportPeer(after,Describe(before),exactInstance:true);

            List<SystemWindowEvidence> verified=[];
            List<SystemWindowRejection> rejected=[];
            foreach(var (id,window) in latest)
            {
                if(!requested.Contains(id)) continue;
                if(!initialProof.TryGetValue(id,out var original))
                {
                    rejected.Add(new(id.ProcessId,id.Hwnd,reasons.GetValueOrDefault(id) ?? "此窗口在复核时新出现，缺少两次连续的身份证据。"));
                    continue;
                }
                var final=VerifyWindow(verifier,window,id,after.Session,out var reason);
                if(final==original) verified.Add(final!);
                else rejected.Add(new(id.ProcessId,id.Hwnd,final==null?reason:"窗口对应的进程实例或签名证据发生变化。"));
            }
            // Return every current window, including arrivals outside the original candidates. Core
            // owns the pinned evidence until it commits cleanup or finishes serializing its report.
            var check=new SystemWindowCheck(Describe(after),windows,verified.ToArray(),rejected.ToArray(),verified.Count>0?verifier:null);
            handedOff=verified.Count>0;
            return check;
        }
        finally { if(!handedOff) verifier.Dispose(); }
    }

    static SystemWindowEvidence? VerifyWindow(ISystemWindowVerifier verifier,JsonElement window,SystemWindowCandidate id,int session,out string reason)
    {
        if(!window.TryGetProperty("isForeground",out var fg) || fg.ValueKind!=JsonValueKind.False)
        {
            reason="此窗口在前台，或无法确认其后台状态。"; return null;
        }
        if(!window.TryGetProperty("className",out var cls) || cls.ValueKind!=JsonValueKind.String || !cls.ValueEquals(TextInputWindowClass) ||
            !window.TryGetProperty("processName",out var name) || name.ValueKind!=JsonValueKind.String ||
            !string.Equals("TextInputHost",name.GetString(),StringComparison.OrdinalIgnoreCase))
        {
            reason="窗口类或进程名与 Windows 文本输入组件不符。"; return null;
        }
        var evidence=verifier.Verify(id.ProcessId,session,id.Hwnd);
        if(evidence==null)
        {
            reason=verifier.FailureReason ?? "无法确认该进程的身份和 Windows 签名。"; return null;
        }
        reason="进程身份或签名证据与当前窗口不符。";
        return evidence.ProcessId==id.ProcessId && evidence.Hwnd==id.Hwnd && evidence.SessionId==session &&
            evidence.ProcessStartUtcTicks>0 && evidence.ProcessStartUtcTicks<=DateTimeOffset.MaxValue.UtcTicks &&
            evidence.WindowClass==TextInputWindowClass && !string.IsNullOrWhiteSpace(evidence.ImagePath) &&
            evidence.SignatureStatus=="Valid" && evidence.Signer=="Microsoft Windows" ? evidence : null;
    }

    static Dictionary<SystemWindowCandidate,JsonElement> IndexWindows(JsonElement windows)
    {
        if(windows.ValueKind!=JsonValueKind.Array) throw new InvalidDataException("The controller did not return a window list.");
        Dictionary<SystemWindowCandidate,JsonElement> result=[];
        HashSet<long> handles=[];
        foreach(var window in windows.EnumerateArray())
        {
            if(window.ValueKind!=JsonValueKind.Object || !window.TryGetProperty("processId",out var p) || p.ValueKind!=JsonValueKind.Number ||
                !p.TryGetInt32(out int pid) || pid<=0 || !window.TryGetProperty("hwnd",out var h) || h.ValueKind!=JsonValueKind.Number ||
                !h.TryGetInt64(out long hwnd) || hwnd==0 || !handles.Add(hwnd))
                throw new InvalidDataException("The controller returned a missing, ambiguous or invalid window identity.");
            result.Add(new(pid,hwnd),window);
        }
        return result;
    }

    static void RequireReportPeer(Peer peer,BackendInfo expected,bool exactInstance=false)
    {
        if (!peer.Guarded || !peer.LocalToken || expected.ControllerPid is not >0 ||
            expected.AgentPid is not >0 || expected.AgentStartUtcTicks is not >0 ||
            expected.ControllerPid==expected.AgentPid ||
            expected.ControllerInstance==null && expected.TaskWakeAttemptId==null ||
            expected.Identity!=peer.Identity || expected.SessionId!=peer.Session ||
            expected.ControllerPid!=peer.ControllerPid || expected.AgentPid!=peer.Pid ||
            expected.AgentStartUtcTicks!=peer.AgentStartUtcTicks || expected.TaskWakeAttemptId!=peer.WakeAttemptId ||
            (exactInstance || expected.ControllerInstance!=null) && expected.ControllerInstance!=peer.ControllerInstance)
            throw Conflict("The original guarded controller and child desktop could not be verified.");
    }

    static bool CanShutdownPeer(Peer peer) => peer.GuardedShutdown && peer.Wake && peer.ViewOnly && !peer.Visible &&
        !peer.LoginReserved && peer.ControllerInstance!=null && peer.ControllerPid>0 && peer.ControllerPid!=peer.Pid &&
        peer.AgentStartUtcTicks>0;

    public async Task ShutdownAsync(SeatConfig config,BackendInfo expected)
    {
        if(expected.ControllerInstance==null || !expected.Capabilities.Contains("seat_shutdown"))
            throw Unsupported("此工位尚未登记支持安全关闭的控制器。");
        using var client=Connect(config);
        var peer=await IdentifyAuthenticatedPeer(client,config,expected.Identity,expected);
        if(!CanShutdownPeer(peer)) throw Conflict("无法确认原工位仍允许安全关闭。");
        if(await Desktop(client,peer,default)==DesktopState.Unverified)
            throw Conflict("无法确认子桌面和输入状态。");
        var operationId=Guid.NewGuid().ToString("N");
        var ticks=peer.AgentStartUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var request=DeskJson.Element(new {confirm=true,operationId,sessionId=peer.Session,controllerPid=peer.ControllerPid,
            controllerInstance=peer.ControllerInstance,agentPid=peer.Pid,agentStartUtcTicks=ticks});
        var receipt=await Send(client,peer,"/seat/shutdown",request);
        if(!Flag(receipt,"loggedOff") || !SameString("operationId",operationId) || !SameNumber("sessionId",peer.Session) ||
            !SameNumber("controllerPid",peer.ControllerPid!.Value) || !SameString("controllerInstance",peer.ControllerInstance!) ||
            !SameNumber("agentPid",peer.Pid) || !SameString("agentStartUtcTicks",ticks))
            throw new InvalidDataException("原生控制器未返回本次请求所对应子会话的完整注销回执。");

        bool SameString(string name,string expectedValue) => receipt.TryGetProperty(name,out var field) &&
            field.ValueKind==JsonValueKind.String && field.GetString()==expectedValue;
        bool SameNumber(string name,int expectedValue) => receipt.TryGetProperty(name,out var field) &&
            field.ValueKind==JsonValueKind.Number && field.TryGetInt32(out var value) && value==expectedValue;
    }

    static void RequireLogin(Peer p)
    {
        if (!p.CanOpenLogin) throw Unsupported("This controller does not advertise native RDP window management.");
    }

    public async Task OpenLoginAsync(SeatConfig seat,string expectedIdentity)
    {
        using var client = Connect(seat);
        var peer = await Identify(client,seat,expectedIdentity,allowOperatorInput:true);
        RequireLogin(peer);
        if (peer.DedicatedLogin) {
            await Send(client,peer,"/seat/login",Empty);
        } else {
            await Send(client,peer,"/seat/show",Empty);
            peer = await Identify(client,seat,expectedIdentity,allowOperatorInput:true);
            if (!peer.Visible) throw new IOException("Windows did not confirm that the existing RDP monitor is visible.");
            await Send(client,peer,"/seat/viewonly",DeskJson.Element(new {viewOnly=false}));
        }
        var shown = await Identify(client,seat,expectedIdentity,allowOperatorInput:true);
        if (shown.ViewOnly || !shown.Visible) throw new IOException("Windows did not confirm the interactive RDP monitor.");
    }

    public Task<BackendInfo> ReturnLoginAsync(SeatConfig seat,string expectedIdentity) => ReturnLogin(seat,expectedIdentity,false,default);

    async Task<BackendInfo> ReturnLogin(SeatConfig seat,string expectedIdentity,bool wake,CancellationToken stop)
    {
        using var client = Connect(seat);
        var peer = await Identify(client,seat,expectedIdentity,allowOperatorInput:true,stop:stop);
        RequireLogin(peer);
        if(wake && (!peer.Wake || !peer.LoginReserved)) throw Conflict("The reserved native sign-in window changed.");
        await Send(client,peer,"/seat/viewonly",DeskJson.Element(new {viewOnly=true}),stop);
        peer = await Identify(client,seat,expectedIdentity,stop:stop); // Input must already be locked before capture.
        if(wake) await RequireDesktop(client,peer,stop);
        var frame = await Send(client,peer,"/screenshot",DeskJson.Element(new {format="png",engine="auto"}),stop);
        peer = await Identify(client,seat,expectedIdentity,stop:stop);
        VerifyLoginFrame(frame,peer);
        await Send(client,peer,"/seat/hide",Empty,stop);
        var hidden = await Identify(client,seat,expectedIdentity,stop:stop);
        if (hidden.Visible || hidden.Width!=peer.Width || hidden.Height!=peer.Height)
            throw new IOException("The verified desktop changed while returning the native RDP monitor.");
        return Describe(hidden);
    }

    enum DesktopState { Unverified, Locked, Ready }

    static void RequireWake(Peer peer)
    {
        if(!peer.Wake) throw Unsupported("This workstation cannot attest the active input desktop and input-release state.");
    }

    async Task<DesktopState> Desktop(HttpClient client,Peer peer,CancellationToken stop)
    {
        RequireWake(peer);
        var data=await Send(client,peer,"/seat/readiness",Empty,stop);
        if(!data.TryGetProperty("heldButtons",out var buttons) || !buttons.TryGetInt32(out int b) || b!=0 ||
           !data.TryGetProperty("heldKeys",out var keys) || !keys.TryGetInt32(out int k) || k!=0)
            throw new DeskException(409,"input_release_unverified","The pinned child has not confirmed that all tracked inputs are released.");
        bool ready=data.GetProperty("desktopReady").GetBoolean(), locked=data.GetProperty("sessionLocked").GetBoolean();
        if(ready && locked) throw Conflict("Inconsistent desktop readiness response.");
        if(!ready) return locked ? DesktopState.Locked : DesktopState.Unverified;
        if(peer.Width<=0 || peer.Height<=0 || data.GetProperty("width").GetInt32()!=peer.Width || data.GetProperty("height").GetInt32()!=peer.Height)
            throw Conflict("The input desktop dimensions changed.");
        return DesktopState.Ready;
    }

    async Task RequireDesktop(HttpClient client,Peer peer,CancellationToken stop)
    {
        switch(await Desktop(client,peer,stop))
        {
            case DesktopState.Locked: throw new DeskException(409,"desktop_locked","Windows reports that this assigned workstation is locked.");
            case DesktopState.Unverified: throw new DeskException(409,"desktop_unverified","Windows could not verify the assigned ordinary input desktop.");
        }
    }

    public Task<BackendInfo> VerifyReadyAsync(SeatConfig seat,string expectedIdentity) => VerifyReady(seat,expectedIdentity,default);

    async Task<BackendInfo> VerifyReady(SeatConfig seat,string expectedIdentity,CancellationToken stop)
    {
        if(string.IsNullOrWhiteSpace(expectedIdentity)) throw Conflict("An assigned workstation identity is required.");
        using var client=Connect(seat);
        var peer=await Identify(client,seat,expectedIdentity,stop:stop);
        if(peer.Visible) throw Conflict("The native workstation window is visible.");
        await RequireDesktop(client,peer,stop);
        var frame=await Send(client,peer,"/screenshot",DeskJson.Element(new {format="png",engine="auto"}),stop);
        peer=await Identify(client,seat,expectedIdentity,stop:stop);
        if(peer.Visible) throw Conflict("The native workstation window appeared during capture.");
        DecodeNativeFrame(VerifyLoginFrame(frame,peer),peer.Width,peer.Height);
        await RequireDesktop(client,peer,stop);
        var result=await Identify(client,seat,expectedIdentity,stop:stop);
        RequireWake(result);
        if(result.Visible || result.Width!=peer.Width || result.Height!=peer.Height)
            throw Conflict("The native viewer or its display changed during readiness verification.");
        return Describe(result);
    }

    public async Task<BackendInfo> AwaitUnlockAsync(SeatConfig seat,string expectedIdentity,CancellationToken stop)
    {
        if(string.IsNullOrWhiteSpace(expectedIdentity)) throw Conflict("An assigned workstation identity is required.");
        bool attempted=false;
        try
        {
            using var client=Connect(seat);
            var peer=await Identify(client,seat,expectedIdentity,stop:stop);
            if(peer.Visible) throw Conflict("Another native window is already visible.");
            var initial=await Desktop(client,peer,stop);
            if(initial==DesktopState.Ready) return await VerifyReady(seat,expectedIdentity,stop);
            if(initial!=DesktopState.Locked) throw new DeskException(409,"desktop_unverified","Windows did not confirm that the assigned child is locked.");
            stop.ThrowIfCancellationRequested();
            attempted=true;
            // Once sent, observe the window-opening command before starting cancellation cleanup.
            // Cancelling the HTTP await could race a still-pending UI-thread command on the host.
            try { await Send(client,peer,"/seat/login",DeskJson.Element(new {requireLocked=true})); }
            catch(ControllerResponseError error) when(error.Status==HttpStatusCode.Conflict)
            {
                // The guarded host rejected the precondition before showing anything. An operator
                // may have unlocked independently. Prove readiness instead of replaying the open.
                attempted=false;
                return await VerifyReady(seat,expectedIdentity,stop);
            }
            while(true)
            {
                peer=await Identify(client,seat,expectedIdentity,allowOperatorInput:true,stop:stop);
                RequireWake(peer);
                if(!peer.LoginReserved) throw Conflict("The sign-in reservation changed while waiting.");
                if(await Desktop(client,peer,stop)==DesktopState.Ready) break;
                if(!peer.Visible || peer.ViewOnly)
                    throw new DeskException(409,"wake_window_closed","The sign-in window was closed before Windows confirmed an unlocked desktop.");
                await Task.Delay(TimeSpan.FromMilliseconds(750),stop);
            }
            await ReturnLogin(seat,expectedIdentity,true,stop);
            return await VerifyReady(seat,expectedIdentity,stop);
        }
        catch(Exception error) when(attempted)
        {
            try { await FenceWake(seat,expectedIdentity); }
            catch(Exception fence) {
                throw new DeskException(503,"wake_fence_unconfirmed",$"{error.Message} Could not confirm the original viewer was fenced: {fence.Message}");
            }
            throw;
        }
    }

    async Task FenceWake(SeatConfig seat,string identity)
    {
        // Cancellation of the caller does not interrupt this short, independently pinned recovery.
        // Never hide a different, reconnected controller or an unreserved interactive viewer.
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client=Connect(seat);
        var peer=await Identify(client,seat,identity,allowOperatorInput:true,stop:timeout.Token);
        RequireWake(peer);
        if(peer.LoginReserved)
            await Send(client,peer,"/seat/viewonly",DeskJson.Element(new {viewOnly=true}),timeout.Token);
        peer=await Identify(client,seat,identity,stop:timeout.Token);
        if(peer.Visible) await Send(client,peer,"/seat/hide",Empty,timeout.Token);
        if((await Identify(client,seat,identity,stop:timeout.Token)).Visible) throw Conflict("Native monitor is still visible.");
    }

    static byte[] VerifyLoginFrame(JsonElement frame,Peer peer)
    {
        if (peer.Width<=0 || peer.Height<=0 || frame.GetProperty("width").GetInt32()!=peer.Width ||
            frame.GetProperty("height").GetInt32()!=peer.Height || frame.GetProperty("mimeType").GetString()!="image/png" ||
            frame.GetProperty("isAllBlack").ValueKind!=JsonValueKind.False)
            throw new IOException("尚未取得该工位的有效桌面画面，请重新打开 Windows 登录窗口。");
        byte[] bytes = frame.GetProperty("imageBase64").GetBytesFromBase64();
        ReadOnlySpan<byte> signature = [137,80,78,71,13,10,26,10];
        ReadOnlySpan<byte> end = [0,0,0,0,73,69,78,68,174,66,96,130];
        if (bytes.Length<57 || !bytes.AsSpan().StartsWith(signature) || !bytes.AsSpan().EndsWith(end) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8,4))!=13 || !bytes.AsSpan(12,4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16,4))!=peer.Width ||
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20,4))!=peer.Height || !ContainsImageData(bytes))
            throw new IOException("控制器没有返回尺寸匹配的完整 PNG 桌面帧，工位仍由操作员保留。");
        return bytes;
    }

    static bool ContainsImageData(ReadOnlySpan<byte> png)
    {
        // Skip the validated IHDR and require a structurally complete PNG with nonempty pixel data.
        int offset = 33, end = png.Length-12;
        bool found = false;
        while (offset<end) {
            if (end-offset<12) return false;
            int length = BinaryPrimitives.ReadInt32BigEndian(png.Slice(offset,4));
            if (length<0 || length>end-offset-12) return false;
            if (length>0 && png.Slice(offset+4,4).SequenceEqual("IDAT"u8)) found=true;
            offset+=12+length;
        }
        return found && offset==end;
    }

    // The Windows child emits noninterlaced, 8-bit RGB/RGBA screenshots. Decode and unfilter
    // those actual pixels. IHDR dimensions and the controller's isAllBlack flag alone cannot
    // establish that a full, visible desktop image arrived.
    static void DecodeNativeFrame(byte[] png,int width,int height)
    {
        int channels=png[25] switch { 2=>3, 6=>4, _=>0 };
        if(png[24]!=8 || channels==0 || png[26]!=0 || png[27]!=0 || png[28]!=0 ||
            width>32768 || height>32768 || (long)width*height*channels>128*1024*1024)
            throw new InvalidDataException("Unsupported native desktop pixel format or size.");
        using var compressed=new MemoryStream();
        for(int offset=33;offset<png.Length-12;)
        {
            int length=BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset,4));
            if(png.AsSpan(offset+4,4).SequenceEqual("IDAT"u8)) compressed.Write(png,offset+8,length);
            offset+=length+12;
        }
        compressed.Position=0;
        using var pixels=new ZLibStream(compressed,CompressionMode.Decompress);
        byte[] row=new byte[width*channels], prior=new byte[row.Length];
        bool visible=false;
        for(int y=0;y<height;y++)
        {
            int filter=pixels.ReadByte();
            if(filter is <0 or >4) throw new InvalidDataException("Incomplete native desktop scanline.");
            pixels.ReadExactly(row);
            for(int i=0;filter!=0 && i<row.Length;i++)
            {
                int left=i<channels ? 0 : row[i-channels];
                int up=prior[i];
                int diagonal=i<channels ? 0 : prior[i-channels];
                int prediction=filter switch {1=>left,2=>up,3=>(left+up)/2,_=>Paeth(left,up,diagonal)};
                row[i]=unchecked((byte)(row[i]+prediction));
            }
            for(int i=0;!visible && i<row.Length;i+=channels)
                visible=(row[i]|row[i+1]|row[i+2])!=0 && (channels==3 || row[i+3]!=0);
            (prior,row)=(row,prior);
        }
        if(pixels.ReadByte()!=-1 || !visible) throw new InvalidDataException("The native desktop image is black or has inconsistent dimensions.");
    }

    static int Paeth(int left,int up,int diagonal)
    {
        int guess=left+up-diagonal;
        int dl=Math.Abs(guess-left),du=Math.Abs(guess-up),dd=Math.Abs(guess-diagonal);
        if(dl<=du && dl<=dd) return left;
        return du<=dd ? up : diagonal;
    }

    // Bound all time spent injecting input. A legacy key operation acknowledges only after its matching key-up.
    static void CheckInput(Peer peer, string action, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw Bad("Action arguments must be an object.");
        static int ReadInt(JsonElement obj, string key, int min, int max, int fallback) {
            if (!obj.TryGetProperty(key,out var v)) return fallback;
            if (!v.TryGetInt32(out int i) || i < min || i > max) throw Bad($"Invalid {key}.");
            return i;
        }
        if (action=="mouse_click" && args.TryGetProperty("action",out var mode) &&
            mode.GetString() is not ("click" or "double" or "up") && !(mode.GetString()=="down" && peer.Release))
            throw Bad("This workstation requires a bounded click, double click or mouse_drag.");
        if ((action=="mouse_click" || action=="mouse_drag") && args.TryGetProperty("button",out var button) && button.GetString() is not ("left" or "right" or "middle"))
            throw Bad("Unknown mouse button.");
        if (action=="mouse_drag") {
            ReadInt(args,"steps",2,60,12);
            ReadInt(args,"durationMs",0,3000,180);
        }
        if (action.StartsWith("keyboard_",StringComparison.Ordinal)) {
            ReadInt(args,"holdMs",0,1000,25);
            if (action=="keyboard_hotkey" && (!args.TryGetProperty("keys",out var keys) ||
                keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() is <1 or >8)) throw Bad("Use between one and eight keys.");
            if (action=="keyboard_type") {
                if (!args.TryGetProperty("text",out var txt) || txt.ValueKind!=JsonValueKind.String) throw Bad("Missing text.");
                int delay = ReadInt(args,"delayMs",0,100,0);
                string value = txt.GetString()!;
                if (value.Length>4096 || (long)value.Length * delay + value.Count(ch=>ch=='\n')*25 > 4000)
                    throw Bad("Split the text into shorter input actions.");
                if (Flag(args,"useClipboard")) throw Bad("Use direct Unicode input on pooled workstations.");
            }
        }
    }

    public async Task<JsonElement> CallAsync(SeatConfig seat, string expectedIdentity, string action, JsonElement args)
    {
        if (!Paths.TryGetValue(action,out var path)) throw Unsupported("Unknown workstation action.");
        using var client = Connect(seat);
        var p = await Identify(client,seat,expectedIdentity);
        if (!Supported(p,action)) throw Unsupported($"The active controller does not support {action}.");
        CheckInput(p,action,args);
        JsonElement data;
        if (action.StartsWith("selftest_",StringComparison.Ordinal)) {
            string owner = TaskId(args);
            data = await Fixture(client,p,owner,action);
        } else if (action=="app_launch") {
            _ = TaskId(args);
            data = p.Processes ? await ModernLaunch(client,p,args) : await LegacyLaunch(client,p,args);
        } else {
            data = await Send(client,p,path,args);
            if (action=="resize" && (!Flag(data,"frameVerified") || data.GetProperty("width").GetInt32()!=args.GetProperty("width").GetInt32() ||
                data.GetProperty("height").GetInt32()!=args.GetProperty("height").GetInt32())) throw new IOException("The new desktop dimensions were not confirmed.");
        }
        await Identify(client,seat,expectedIdentity);
        return data;
    }

    static string TaskId(JsonElement args)
    {
        if (!args.TryGetProperty("taskId",out var id) || id.ValueKind!=JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            throw Bad("Missing broker-assigned task ID.");
        return id.GetString()!;
    }

    public async Task ReleaseAsync(SeatConfig seat,string expectedIdentity)
    {
        using var client = Connect(seat);
        var p = await Identify(client,seat,expectedIdentity);
        if (p.Release) {
            var r = await Send(client,p,"/input/release",Empty);
            if (!Flag(r,"released")) throw new IOException("Controller did not confirm input release.");
        } else {
            foreach (string button in new[]{"left","middle","right"}) {
                var r = await Send(client,p,"/mouse/click",DeskJson.Element(new {button,action="up"}));
                if (r.GetProperty("action").GetString()!="up" || r.GetProperty("button").GetString()!=button)
                    throw new IOException("Controller did not acknowledge mouse release.");
            }
            // No standalone key-down is exposed. An uncertain earlier keyboard call is quarantined by the broker.
        }
        await Identify(client,seat,expectedIdentity);
    }

    public async Task CleanupAsync(SeatConfig seat,string expectedIdentity,string taskId,IReadOnlyList<OwnedApp> apps)
    {
        using var client = Connect(seat);
        var p = await Identify(client,seat,expectedIdentity);
        if (ReadReceipt(p) is { } receipt) {
            if (receipt.TaskId!=taskId) throw Conflict("A different task owns a test window on this workstation.");
            await Fixture(client,p,taskId,"selftest_close");
        }
        if (p.Processes) {
            var result = await Send(client,p,"/task/cleanup",DeskJson.Element(new {taskId}));
            if (!Flag(result,"cleaned")) throw new IOException("Task process cleanup was not confirmed.");
            var ids = new HashSet<int>();
            foreach (var key in new[]{"terminated","alreadyExited"})
                if (result.TryGetProperty(key,out var array))
                    foreach (var pid in array.EnumerateArray()) ids.Add(pid.GetInt32());
            if (apps.Any(a=>a.SessionId!=p.Session || !ids.Contains(a.Pid))) throw new IOException("Cleanup did not confirm every recorded task process.");
        } else {
            if (apps.Count>0 && !CanTrackLocalProcesses(p))
                throw new IOException("The broker cannot see the pinned Windows session to confirm process cleanup.");
            foreach (var app in apps) await ConfirmExited(p,app);
        }
        await Identify(client,seat,expectedIdentity);
    }

    string ReceiptPath(Peer p) => Path.Combine(_receiptDir, DeskJson.Hash(p.Identity) + ".json");
    FixtureReceipt? ReadReceipt(Peer p)
    {
        byte[] bytes;
        try { bytes=File.ReadAllBytes(ReceiptPath(p)); }
        catch(FileNotFoundException) { return null; }
        catch(DirectoryNotFoundException) { return null; }
        var receipt=JsonSerializer.Deserialize<FixtureReceipt>(bytes);
        if (receipt==null || receipt.Identity!=p.Identity || string.IsNullOrWhiteSpace(receipt.TaskId)) throw new IOException("Invalid test-window ownership receipt.");
        return receipt;
    }
    void SaveReceipt(Peer p,FixtureReceipt receipt)
    {
        Directory.CreateDirectory(_receiptDir);
        string path=ReceiptPath(p), temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            using (var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                JsonSerializer.Serialize(stream,receipt);
                stream.Flush(flushToDisk:true);
            }
            File.Move(temp,path,overwrite:true);
        } finally { File.Delete(temp); }
    }

    async Task<JsonElement> Fixture(HttpClient client,Peer p,string taskId,string action)
    {
        var receipt=ReadReceipt(p);
        if (receipt!=null && receipt.TaskId!=taskId) throw Conflict("Another task owns this test window.");
        var state = await Send(client,p,"/selftest/read",Empty);
        bool open=Flag(state,"open");
        if (action=="selftest_open") {
            if (open || receipt!=null) throw Conflict("A test window or pending ownership receipt already exists.");
            SaveReceipt(p,new(p.Identity,taskId,0)); // persist before dispatch, so lost acknowledgements cannot transfer ownership
            var created=await Send(client,p,"/selftest/open",Empty);
            long hwnd=created.GetProperty("hwnd").GetInt64();
            if (hwnd==0 || !await VerifyWindow(client,p,hwnd)) throw new IOException("Cannot prove the test-window identity.");
            SaveReceipt(p,new(p.Identity,taskId,hwnd));
            return created;
        }
        if (open && (receipt==null || receipt.Hwnd==0 || !await VerifyWindow(client,p,receipt.Hwnd)))
            throw Conflict("Cannot verify ownership of the current test window.");
        if (action=="selftest_read") return state;
        if (!open && receipt!=null && (receipt.Hwnd==0 || await VerifyWindow(client,p,receipt.Hwnd)))
            throw Conflict("The previous window operation has not been conclusively reconciled.");
        if (open) {
            await Send(client,p,"/selftest/close",Empty);
            for (int i=0;i<12;i++) {
                if (!Flag(await Send(client,p,"/selftest/read",Empty),"open") && !await VerifyWindow(client,p,receipt!.Hwnd)) {
                    open=false; break;
                }
                await Task.Delay(50);
            }
            if (open) throw new IOException("Test-window closure was not confirmed.");
        }
        if (receipt!=null) File.Delete(ReceiptPath(p));
        return DeskJson.Element(new {closed=true});
    }

    async Task<bool> VerifyWindow(HttpClient client,Peer p,long hwnd)
    {
        var windows=await Send(client,p,"/windows",Empty);
        return windows.EnumerateArray().Any(w=>w.GetProperty("hwnd").GetInt64()==hwnd &&
            w.GetProperty("processId").GetInt32()==p.Pid && w.GetProperty("title").GetString()=="AiDesktopSeat SelfTest");
    }

    async Task<JsonElement> ModernLaunch(HttpClient client,Peer p,JsonElement args)
    {
        var r=await Send(client,p,"/app/launch",args);
        int pid=r.GetProperty("pid").GetInt32();
        var start=r.GetProperty("startUtcTicks");
        long ticks=start.ValueKind==JsonValueKind.String ? long.Parse(start.GetString()!,System.Globalization.CultureInfo.InvariantCulture) : start.GetInt64();
        if (!Flag(r,"started") || pid<=0 || ticks<=0 || r.GetProperty("sessionId").GetInt32()!=p.Session)
            throw new IOException("The launched process identity was not confirmed.");
        return DeskJson.Element(new {started=true,pid,startUtcTicks=ticks, sessionId=p.Session});
    }

    async Task<JsonElement> LegacyLaunch(HttpClient client,Peer p,JsonElement args)
    {
        string? target=args.GetProperty("target").GetString();
        if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target) || target.StartsWith(@"\\",StringComparison.Ordinal) ||
            !Path.GetExtension(target).Equals(".exe",StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
            throw Unsupported("Legacy tracked launch requires a local absolute path to a standalone executable.");
        target=Path.GetFullPath(target);
        var existing=new HashSet<int>();
        foreach (var process in Process.GetProcesses()) { using(process) existing.Add(process.Id); }
        long before=DateTime.UtcNow.Ticks;
        var result=await Send(client,p,"/app/launch",args);
        if (!Flag(result,"started") || !result.TryGetProperty("pid",out var id) || !id.TryGetInt32(out int pid) ||
            pid<=0 || pid==p.Pid || existing.Contains(pid)) throw new IOException("The legacy launcher did not return a new process identity.");
        using var handle=OpenProcess(Query|Synchronize,false,pid);
        if (handle.IsInvalid || !ProcessIdToSessionId(pid,out int session) || session!=p.Session ||
            !GetProcessTimes(handle,out long time,out _,out _,out _)) throw new IOException("Cannot verify the launched process handle.");
        long ticks=DateTime.FromFileTimeUtc(time).Ticks;
        var image=new StringBuilder(32768);
        int length=image.Capacity;
        if (ticks<before || !QueryFullProcessImageName(handle,0,image,ref length) ||
            !string.Equals(image.ToString(),target,StringComparison.OrdinalIgnoreCase))
            throw new IOException("The returned process did not match the requested executable and launch interval.");
        return DeskJson.Element(new {started=true,pid,sessionId=session,startUtcTicks=ticks});
    }

    const uint Query=0x1000, Synchronize=0x00100000;
    [DllImport("kernel32.dll",SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint rights,bool inherit,int pid);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool ProcessIdToSessionId(int pid,out int session);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetProcessTimes(SafeProcessHandle handle,out long created,out long exited,out long kernel,out long user);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(SafeProcessHandle handle,int flags,StringBuilder name,ref int size);
    [DllImport("kernel32.dll",SetLastError=true)] static extern uint WaitForSingleObject(SafeProcessHandle handle,uint milliseconds);

    static async Task ConfirmExited(Peer p,OwnedApp app)
    {
        if (app.Pid<=0 || app.Pid==p.Pid || app.SessionId!=p.Session || app.StartUtcTicks<=0)
            throw Conflict("Invalid stored process receipt.");
        using var handle=OpenProcess(Query|Synchronize,false,app.Pid);
        if (handle.IsInvalid) {
            if (Marshal.GetLastWin32Error()==87) return; // ERROR_INVALID_PARAMETER for an absent PID
            throw new IOException("Cannot inspect the task process to confirm cleanup.");
        }
        if (!GetProcessTimes(handle,out long created,out _,out _,out _)) throw new IOException("Cannot verify process birth time.");
        // A different birth time proves the original process exited. Never signal the replacement.
        if (DateTime.FromFileTimeUtc(created).Ticks!=app.StartUtcTicks || WaitForSingleObject(handle,0)==0) return;
        if (!ProcessIdToSessionId(app.Pid,out int session) || session!=app.SessionId) throw Conflict("Process session did not match its ownership receipt.");
        // The legacy child exposes no process-scoped graceful close. Window handles and foreground focus
        // are session-specific: sending WM_CLOSE or Alt+F4 from the parent cannot target this receipt safely.
        if (await Task.Run(()=>WaitForSingleObject(handle,500))!=0)
            throw new IOException($"请在工位保存并关闭任务应用（PID {app.Pid}），再重试清理。");
    }
}
