using System.Diagnostics;
using System.Drawing;
using System.IO.Pipes;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AiDesktopSeat.Core;
using Microsoft.Win32.SafeHandles;

namespace AiDesktopSeat;

/// <summary>
/// 运行在 Windows 子会话（Child Session）内部的静默操作代理。
/// 所有截图、鼠标、键盘、窗口操作都在子会话桌面里原生执行，与主桌面完全物理隔离。
/// </summary>
internal static class SeatAgent
{
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    private static readonly CancellationTokenSource ShutdownCts = new();
    private static readonly object InputLock = new();
    private static int _loggingOff;
    private static int _parentSession;
    private static readonly TaskProcesses Processes = new();
    private static Form? _selfTestForm;
    private static Label? _selfTestFrameLabel;
    private static TextBox? _selfTestInputBox;
    private static int _selfTestClicks;
    private static int _selfTestFrameCount;
    private static readonly object _selfTestLock = new();

    internal static int Run(int parentSession)
    {
        // 安全硬拦截：如果当前进程不在子会话/远程会话（例如意外在主桌面启动），立即退出！
        if (!NativeWts.CanStartAgent(Process.GetCurrentProcess().SessionId, parentSession, NativeWts.IsCurrentProcessRemoteOrChildSession()))
        {
            AgentStartup.Record(SeatConstants.SeatId,"session-refused",parentSession);
            return 7;
        }
        _parentSession = parentSession;

        // 代理已成功在子会话启动，立刻移除临时一次性启动钩子
        BootstrapHelper.DisarmAgentBootstrap();

        using var mutex = new Mutex(true, @"Local\MultiSessionSeat_Agent_" + SeatConstants.SeatId, out bool createdNew);
        if (!createdNew) { AgentStartup.Record(SeatConstants.SeatId,"already-running",parentSession); return 0; }

        var pipeName = SeatConstants.GetPipeName();
        var serverTask = Task.Run(() => RunPipeLoopAsync(pipeName, ShutdownCts.Token));

        // 保持消息循环运行（供 STA 剪贴板操作与自检动态测试窗使用）
        var ctx = new ApplicationContext();
        ShutdownCts.Token.Register(() =>
        {
            try { ctx.ExitThread(); } catch { }
        });
        Application.Run(ctx);
        try { serverTask.Wait(1500); } catch { }
        return 0;
    }

    private static PipeSecurity BuildCurrentUserPipeSecurity()
    {
        var security = new PipeSecurity();
        using var id = WindowsIdentity.GetCurrent();
        if (id.User != null)
        {
            security.AddAccessRule(new PipeAccessRule(id.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        return security;
    }

    private static async Task RunPipeLoopAsync(string pipeName, CancellationToken ct)
    {
        bool reportedReady=false,reportedError=false;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 64 * 1024,
                    outBufferSize: 4 * 1024 * 1024,
                    BuildCurrentUserPipeSecurity());

                if(!reportedReady) { AgentStartup.Record(SeatConstants.SeatId,"pipe-ready",_parentSession); reportedReady=true; }
                await server.WaitForConnectionAsync(ct);
                var clientPipe = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(clientPipe, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch(Exception error)
            {
                if(!reportedError) { AgentStartup.Record(SeatConstants.SeatId,"pipe-failed",_parentSession,error.HResult); reportedError=true; }
                await Task.Delay(200, ct);
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private static async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                string? raw = await FramedStream.ReadStringAsync(pipe, ct);
                if (string.IsNullOrEmpty(raw)) return;
                var req = JsonSerializer.Deserialize<PipeRequest>(raw, SeatConstants.JsonOptions);
                if(req?.Action=="logoff_own_session")
                {
                    await LogOffOwnSessionAsync(pipe,req,ct);
                    return;
                }
                PipeResponse resp = req == null
                    ? PipeResponse.Fail("Empty request")
                    : HandleRequest(req);
                await FramedStream.WriteJsonAsync(pipe, resp, ct);
            }
            catch (Exception ex)
            {
                try { await FramedStream.WriteJsonAsync(pipe, PipeResponse.Fail(ex.Message), ct); } catch { }
            }
        }
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe,out uint session);
    [DllImport("advapi32.dll",SetLastError=true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern SafeProcessHandle OpenProcess(uint access,bool inherit,int id);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,System.Text.StringBuilder path,ref int size);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);

    private static SafeProcessHandle PinLogoffController(NamedPipeServerStream pipe,SeatShutdown target)
    {
        if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out var actualPid) || actualPid!=target.ControllerPid ||
            !GetNamedPipeClientSessionId(pipe.SafePipeHandle,out var clientSession) || clientSession!=(uint)_parentSession)
            throw new InvalidOperationException("Only the workstation's actual parent controller can request sign-out.");
        var process=OpenProcess(0x1000|0x100000,false,target.ControllerPid); // Limited query and synchronize.
        try
        {
            int size=32768;
            var path=new System.Text.StringBuilder(size);
            if(process.IsInvalid || WaitForSingleObject(process,0)!=258 ||
               !QueryFullProcessImageNameW(process,0,path,ref size) || !string.Equals(path.ToString(),Environment.ProcessPath,StringComparison.OrdinalIgnoreCase) ||
               !OpenProcessToken(process,8,out var token))
                throw new InvalidOperationException("The parent controller executable could not be verified.");
            using(token)
            using(var caller=new WindowsIdentity(token.DangerousGetHandle()))
            using(var self=WindowsIdentity.GetCurrent())
                if(self.User is not { } localSid || caller.User is not { } controllerSid || !localSid.Equals(controllerSid))
                    throw new InvalidOperationException("The controller account does not match the agent.");
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    private static async Task LogOffOwnSessionAsync(NamedPipeServerStream pipe,PipeRequest req,CancellationToken ct)
    {
        if(req.ExpectedAgentStartedAt!=StartedAt || req.Params is not {ValueKind:JsonValueKind.Object} data)
            throw new InvalidOperationException("A pinned worker is required.");
        var target=SeatShutdown.Parse(data.GetProperty("target"));
        var ticks=data.GetProperty("loginUtcTicks").GetString();
        using var self=Process.GetCurrentProcess();
        target.RequireWorker(self.Id,self.SessionId,StartedAt);
        using var controller=PinLogoffController(pipe,target);
        if(Interlocked.CompareExchange(ref _loggingOff,1,0)!=0)
            throw new InvalidOperationException("A sign-out is already pending.");
        try
        {
            void RequireOriginalLogon()
            {
                var console=NativeWts.WTSGetActiveConsoleSessionId();
                var readiness=DesktopReadiness.Observe(_parentSession);
                if(self.SessionId<=0 || self.SessionId==_parentSession || console==uint.MaxValue || console==(uint)self.SessionId ||
                   WaitForSingleObject(controller,0)!=258 || NativeWts.SessionLogonTime(self.SessionId).UtcTicks.ToString(CultureInfo.InvariantCulture)!=ticks ||
                   !readiness.DesktopReady || readiness.HeldButtons!=0 || readiness.HeldKeys!=0)
                    throw new InvalidOperationException("The original idle remote logon could not be verified.");
            }
            await SeatShutdown.AcknowledgeThenLogoffAsync(
                ()=>{lock(InputLock) RequireOriginalLogon();},
                ()=>FramedStream.WriteJsonAsync(pipe,PipeResponse.Success(new {accepted=true,target.OperationId,loginUtcTicks=ticks}),ct),
                ()=>{
                    // -1 is WTS_CURRENT_SESSION. A recycled numerical WTS ID can never redirect this call.
                    var (ok,error)=NativeWts.LogoffSession(-1,wait:true);
                    if(!ok)
                    {
                        AgentStartup.Record(SeatConstants.SeatId,"self-logoff-failed",_parentSession,error);
                        throw new System.ComponentModel.Win32Exception(error);
                    }
                });
        }
        catch { Volatile.Write(ref _loggingOff,0); throw; }
    }

    private static PipeResponse HandleRequest(PipeRequest req)
    {
        if(Volatile.Read(ref _loggingOff)!=0) return PipeResponse.Fail("This workstation is signing out.");
        if (req.ExpectedAgentStartedAt.HasValue && req.ExpectedAgentStartedAt.Value != StartedAt)
            return PipeResponse.Fail("The requested agent instance has changed.");
        string action = req.Action.ToLowerInvariant();
        if (action.StartsWith("keyboard_") || (action.StartsWith("mouse_") && action != "mouse_pos") ||
            action is "input_release" or "desktop_readiness")
        {
            lock (InputLock)
                return Volatile.Read(ref _loggingOff)==0?ExecuteRequest(req):PipeResponse.Fail("This workstation is signing out.");
        }
        return ExecuteRequest(req);
    }

    private static PipeResponse ExecuteRequest(PipeRequest req)
    {
        try
        {
            var p = req.Params;
            string command = req.Action.ToLowerInvariant();
            if (command == "desktop_readiness")
            {
                if (req.ExpectedAgentStartedAt != StartedAt) return PipeResponse.Fail("Pinned agent identity required.");
                return PipeResponse.Success(DesktopReadiness.Observe(_parentSession));
            }
            if (command is not ("hello" or "ping" or "shutdown") && !DesktopReadiness.Observe(_parentSession).DesktopReady)
                return PipeResponse.Fail("The ordinary unlocked input desktop is unavailable.");
            switch (command)
            {
                case "hello":
                case "ping":
                    return PipeResponse.Success(BuildHello());

                case "gpu":
                    return PipeResponse.Success(ScreenCapture.ProbeGpu());

                case "screenshot":
                {
                    string engine = GetStr(p, "engine") ?? "auto";
                    string format = GetStr(p, "format") ?? "png";
                    int quality = GetInt(p, "quality") ?? 85;
                    var cap = ScreenCapture.Capture(engine, format, quality);
                    if (!DesktopReadiness.Observe(_parentSession).DesktopReady)
                        return PipeResponse.Fail("The input desktop changed during capture.");
                    return PipeResponse.Success(cap);
                }
                case "frame_probe":
                {
                    var shot = ScreenCapture.Capture("gdi", "jpeg", 45);
                    if (!DesktopReadiness.Observe(_parentSession).DesktopReady)
                        return PipeResponse.Fail("The input desktop changed during capture.");
                    using var bytes = new MemoryStream(Convert.FromBase64String(shot.ImageBase64));
                    using var frame = Image.FromStream(bytes);
                    return PipeResponse.Success(new { width = frame.Width, height = frame.Height });
                }

                case "mouse_move":
                {
                    int x = RequireInt(p, "x");
                    int y = RequireInt(p, "y");
                    NativeInput.MoveMouse(x, y);
                    NativeInput.GetCursorPos(out var pt);
                    return PipeResponse.Success(new { x = pt.X, y = pt.Y });
                }

                case "mouse_click":
                {
                    int? x = GetInt(p, "x");
                    int? y = GetInt(p, "y");
                    string button = GetStr(p, "button") ?? "left";
                    string action = GetStr(p, "action") ?? "click";
                    NativeInput.MouseButton(x, y, button, action);
                    NativeInput.GetCursorPos(out var pt);
                    return PipeResponse.Success(new { x = pt.X, y = pt.Y, button, action });
                }

                case "mouse_drag":
                {
                    int x1 = RequireInt(p, "x1");
                    int y1 = RequireInt(p, "y1");
                    int x2 = RequireInt(p, "x2");
                    int y2 = RequireInt(p, "y2");
                    string button = GetStr(p, "button") ?? "left";
                    int steps = GetInt(p, "steps") ?? 12;
                    int durationMs = GetInt(p, "durationMs") ?? 180;
                    NativeInput.DragMouse(x1, y1, x2, y2, button, steps, durationMs);
                    return PipeResponse.Success(new { x1, y1, x2, y2 });
                }

                case "mouse_scroll":
                {
                    int? x = GetInt(p, "x");
                    int? y = GetInt(p, "y");
                    int deltaY = GetInt(p, "deltaY") ?? 0;
                    int deltaX = GetInt(p, "deltaX") ?? 0;
                    NativeInput.ScrollMouse(x, y, deltaY, deltaX);
                    return PipeResponse.Success(new { deltaY, deltaX });
                }

                case "mouse_pos":
                {
                    NativeInput.GetCursorPos(out var pt);
                    return PipeResponse.Success(new { x = pt.X, y = pt.Y });
                }

                case "keyboard_type":
                {
                    string text = GetStr(p, "text") ?? "";
                    bool useClipboard = GetBool(p, "useClipboard") ?? false;
                    int delayMs = GetInt(p, "delayMs") ?? 0;
                    if (useClipboard)
                        TypeViaChildClipboard(text);
                    else
                        NativeInput.TypeUnicodeText(text, delayMs);
                    return PipeResponse.Success(new { length = text.Length, useClipboard });
                }

                case "keyboard_press":
                {
                    string key = GetStr(p, "key") ?? throw new ArgumentException("Missing key");
                    int holdMs = GetInt(p, "holdMs") ?? 25;
                    NativeInput.PressKey(key, holdMs);
                    return PipeResponse.Success(new { key });
                }

                case "keyboard_hotkey":
                {
                    var keys = GetStrList(p, "keys");
                    if (keys.Count == 0) throw new ArgumentException("Missing keys");
                    int holdMs = GetInt(p, "holdMs") ?? 30;
                    NativeInput.PressHotkey(keys, holdMs);
                    return PipeResponse.Success(new { keys });
                }

                case "app_launch":
                {
                    string target = GetStr(p, "target") ?? throw new ArgumentException("Missing target");
                    string? args = GetStr(p, "args");
                    string? workDir = GetStr(p, "workingDirectory");
                    if (GetStr(p, "taskId") is string taskId)
                        return PipeResponse.Success(Processes.Launch(taskId, target, args, workDir));
                    var psi = new ProcessStartInfo
                    {
                        FileName = target,
                        Arguments = args ?? "",
                        UseShellExecute = true
                    };
                    if (!string.IsNullOrWhiteSpace(workDir)) psi.WorkingDirectory = workDir;
                    var proc = Process.Start(psi);
                    return PipeResponse.Success(new { started = true, pid = proc?.Id, target });
                }

                case "input_release":
                {
                    var released = NativeInput.ReleaseHeld();
                    return PipeResponse.Success(new { released = true, buttons = released.Buttons, keys = released.Keys });
                }
                case "task_cleanup":
                    return PipeResponse.Success(Processes.Cleanup(GetStr(p, "taskId") ?? throw new ArgumentException("Missing taskId")));
                case "window_list":
                    return PipeResponse.Success(NativeInput.ListVisibleWindows());

                case "window_focus":
                {
                    long? hwnd = GetLong(p, "hwnd");
                    string? title = GetStr(p, "title");
                    bool ok = NativeInput.FocusWindow(hwnd, title);
                    return PipeResponse.Success(new { focused = ok });
                }

                case "selftest_open":
                    return PipeResponse.Success(OpenSelfTestWindow());

                case "selftest_read":
                    return PipeResponse.Success(ReadSelfTestWindow());

                case "selftest_close":
                    CloseSelfTestWindow();
                    return PipeResponse.Success(new { closed = true });

                case "shutdown":
                    ShutdownCts.Cancel();
                    return PipeResponse.Success(new { shuttingDown = true });

                default:
                    return PipeResponse.Fail($"Unknown action: {req.Action}");
            }
        }
        catch (Exception ex)
        {
            return PipeResponse.Fail(ex.Message);
        }
    }

    private static AgentHelloInfo BuildHello()
    {
        using var id = WindowsIdentity.GetCurrent();
        var (left, top, width, height, dpi) = NativeInput.GetVirtualScreenMetrics();
        return new AgentHelloInfo
        {
            PoolProtocolVersion = 3,
            ProcessId = Environment.ProcessId,
            SessionId = Process.GetCurrentProcess().SessionId,
            ActiveConsoleSessionId = NativeWts.WTSGetActiveConsoleSessionId(),
            IsRemoteSession = NativeWts.IsCurrentProcessRemoteOrChildSession(),
            UserName = Environment.UserName,
            UserSid = id.User?.Value ?? "",
            ScreenWidth = width,
            ScreenHeight = height,
            VirtualLeft = left,
            VirtualTop = top,
            DpiX = dpi,
            DpiY = dpi,
            StartedAtUtc = StartedAt
        };
    }

    private static void TypeViaChildClipboard(string text)
    {
        Exception? err = null;
        var t = new Thread(() =>
        {
            try
            {
                string? prev = Clipboard.ContainsText() ? Clipboard.GetText() : null;
                Clipboard.SetText(text);
                Thread.Sleep(20);
                NativeInput.PressHotkey(["ctrl", "v"]);
                Thread.Sleep(60);
                if (prev != null) Clipboard.SetText(prev);
            }
            catch (Exception ex) { err = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(3000);
        if (err != null) throw err;
    }

    private static object OpenSelfTestWindow()
    {
        object? result = null;
        var ready = new ManualResetEventSlim(false);
        var uiThread = new Thread(() =>
        {
            lock (_selfTestLock)
            {
                CloseSelfTestWindowInternal();
                _selfTestClicks = 0;
                _selfTestFrameCount = 0;
                var form = new Form
                {
                    Text = "AiDesktopSeat SelfTest",
                    StartPosition = FormStartPosition.Manual,
                    Location = new Point(120, 100),
                    Size = new Size(560, 340),
                    BackColor = Color.FromArgb(24, 48, 92),
                    TopMost = true
                };
                var frameLabel = new Label
                {
                    Location = new Point(20, 16),
                    Size = new Size(500, 48),
                    ForeColor = Color.Yellow,
                    Font = new Font("Consolas", 18, FontStyle.Bold),
                    Text = "FRAME #0"
                };
                var clickBtn = new Button
                {
                    Text = "自检点击目标",
                    Location = new Point(20, 80),
                    Size = new Size(200, 56),
                    BackColor = Color.FromArgb(46, 184, 114),
                    ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat,
                    Font = new Font("Microsoft YaHei UI", 12, FontStyle.Bold)
                };
                clickBtn.Click += (_, _) =>
                {
                    Interlocked.Increment(ref _selfTestClicks);
                    clickBtn.Text = $"已命中 {_selfTestClicks} 次";
                };
                var inputBox = new TextBox
                {
                    Location = new Point(20, 160),
                    Size = new Size(500, 42),
                    Font = new Font("Microsoft YaHei UI", 14)
                };
                var timer = new System.Windows.Forms.Timer { Interval = 100 };
                Color[] palette = [Color.FromArgb(24, 48, 92), Color.FromArgb(30, 85, 70), Color.FromArgb(92, 42, 68), Color.FromArgb(80, 64, 24)];
                timer.Tick += (_, _) =>
                {
                    int n = Interlocked.Increment(ref _selfTestFrameCount);
                    frameLabel.Text = $"FRAME #{n}  {DateTime.Now:HH:mm:ss.fff}";
                    form.BackColor = palette[(n / 3) % palette.Length];
                };
                form.Controls.AddRange([frameLabel, clickBtn, inputBox]);
                form.Shown += (_, _) =>
                {
                    timer.Start();
                    var btnCenter = clickBtn.PointToScreen(new Point(clickBtn.Width / 2, clickBtn.Height / 2));
                    var boxCenter = inputBox.PointToScreen(new Point(inputBox.Width / 2, inputBox.Height / 2));
                    result = new
                    {
                        hwnd = form.Handle.ToInt64(),
                        buttonX = btnCenter.X,
                        buttonY = btnCenter.Y,
                        inputX = boxCenter.X,
                        inputY = boxCenter.Y
                    };
                    ready.Set();
                };
                form.FormClosed += (_, _) => timer.Dispose();
                _selfTestForm = form;
                _selfTestFrameLabel = frameLabel;
                _selfTestInputBox = inputBox;
            }
            Application.Run(_selfTestForm);
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();
        if (!ready.Wait(5000)) throw new TimeoutException("SelfTest window did not open in time");
        return result!;
    }

    private static object ReadSelfTestWindow()
    {
        lock (_selfTestLock)
        {
            if (_selfTestForm == null || _selfTestForm.IsDisposed)
                return new { open = false };
            string text = "";
            string frameText = "";
            _selfTestForm.Invoke(() =>
            {
                text = _selfTestInputBox?.Text ?? "";
                frameText = _selfTestFrameLabel?.Text ?? "";
            });
            return new
            {
                open = true,
                clicks = _selfTestClicks,
                frames = _selfTestFrameCount,
                frameText,
                inputText = text
            };
        }
    }

    private static void CloseSelfTestWindow()
    {
        lock (_selfTestLock) CloseSelfTestWindowInternal();
    }

    private static void CloseSelfTestWindowInternal()
    {
        if (_selfTestForm != null && !_selfTestForm.IsDisposed)
        {
            try { _selfTestForm.BeginInvoke((Action)_selfTestForm.Close); } catch { }
        }
        _selfTestForm = null;
        _selfTestFrameLabel = null;
        _selfTestInputBox = null;
    }

    private static string? GetStr(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int? GetInt(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.TryGetInt32(out int n)
            ? n : null;

    private static long? GetLong(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.TryGetInt64(out long n)
            ? n : null;

    private static bool? GetBool(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : null;

    private static int RequireInt(JsonElement? el, string prop) =>
        GetInt(el, prop) ?? throw new ArgumentException($"Missing integer parameter: {prop}");

    private static List<string> GetStrList(JsonElement? el, string prop)
    {
        var result = new List<string>();
        if (el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string s && !string.IsNullOrWhiteSpace(s))
                    result.Add(s);
            }
        }
        return result;
    }
}
