using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using AiDesktopSeat.Core;

namespace AiDesktopSeat;

internal sealed partial class MainForm : Form
{
    private readonly bool _startHidden;
    private readonly bool _autoConnect;
    private readonly int _httpPort;
    private readonly RdpComHelper _rdpCom = new();
    private readonly AgentClient _agentClient = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly bool _poolMode;
    private bool _supportsDisplayUpdate;
    private int _displayGeneration = 1;

    private readonly Panel _toolbar;
    private readonly FlowLayoutPanel _commands;
    private readonly Label _loginBanner;
    private readonly string _normalTitle;
    private volatile bool _nativeLoginActive;
    private volatile bool _operatorDesktop;
    private bool _exitFromTray;
    private readonly bool _operatorStart;
    private readonly TaskWakeLease? _taskWake;
    private bool _taskWakeRetired;
    private readonly string _controllerInstance = Guid.NewGuid().ToString("N");
    private HashSet<int>? _beforeSetup;
    private int? _lateAgentSession;
    private bool _lateProbe;
    private string? _bootstrapStatus;
    private int[]? _newSessions;
    private RdpSessionProof? _connectionProof;
    private InteractiveAgentConnectionProof? _agentConnectionProof;
    private bool _agentBootstrapAttempted;
    private int? _reattachedSession;
    private OperatorAttemptLease? _operatorAttempt;
    private readonly OperatorAttemptClaim? _operatorClaim;
    private int? _humanSession;
    private DateTimeOffset? _humanLogon;
    private readonly int? _previousOperatorSession;
    private readonly DateTimeOffset? _previousOperatorLogon;
    private readonly Panel _viewerContainer;
    private readonly Label _verificationMask;
    private bool _awaitingProof;
    private readonly StatusStrip _statusStrip;
    private readonly ToolStripStatusLabel _statusLabel;
    private readonly Button _btnConnect;
    private readonly Button _btnToggleHide;
    private readonly Button _btnToggleControl;
    private readonly Button _btnToggleCursor;
    private readonly Button _btnLogoff;
    private readonly ComboBox _cmbRes;
    private readonly NotifyIcon _trayIcon;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _cursorTimer;
    private CursorOverlayForm? _cursorOverlay;
    private bool _showAiCursor = true;
    private int _cursorPolling;

    private RdpAxHost? _rdpHost;
    private object? _ocx;
    private HttpApiServer? _httpServer;

    private bool _isHiddenOffscreen;
    private bool _viewOnly = true;
    private bool _isRdpConnected;
    private bool _isConnecting;
    private uint? _childSessionId;
    private AgentHelloInfo? _lastAgentHello;
    private string _lastStateMessage = "就绪：点击“启动 AI 桌面”开始";
    private Rectangle _savedVisibleBounds;
    private TaskCompletionSource<bool>? _loginTcs;
    private int? _lastDisconnectCode;
    private int? _lastExtendedReason;
    private string? _lastDisconnectDescription;
    private ConnectionOptions? _connectionOptions;
    private readonly bool _frameBufferRedirectionRequested;
    private bool? _frameBufferRedirectionReadBack;

    private void RecordRdpEvent(string name,int? code=null,object? ocx=null)
    {
        int? extended=null;string? description=null;
        try { if(ocx!=null) {dynamic client=ocx;extended=(int)client.ExtendedDisconnectReason;} } catch { }
        try { if(ocx!=null && code.HasValue) {dynamic client=ocx;description=(string)client.GetErrorDescription((uint)code.Value,(uint)(extended??0));} } catch { }
        if(code.HasValue){_lastDisconnectCode=code;_lastExtendedReason=extended;_lastDisconnectDescription=description;}
        var entry = new {
            utc = DateTimeOffset.UtcNow, name, code, extended, description, settings = _connectionOptions,
            launchSource = _taskWake!=null?"task-wake":_operatorStart?"operator":"direct",
            taskId = _taskWake?.Claim.TaskId, attemptId = _taskWake?.Claim.AttemptId, brokerPid = _taskWake?.BrokerPid,
            controllerPid = Environment.ProcessId,
            bootstrapStatus=_bootstrapStatus,helloResult=_agentClient.LastHelloResult,
            priorSessions=_bootstrapStatus==null?null:_beforeSetup?.Order().ToArray(),newSessions=_newSessions,newSession=_lateAgentSession,
            startupRegistration=_bootstrapStatus==null?null:BootstrapHelper.RegistrationState(),
            requestedWidth = _desktopWidth, requestedHeight = _desktopHeight,
            frameBufferRedirectionRequested = _frameBufferRedirectionRequested,
            frameBufferRedirectionReadBack = _frameBufferRedirectionReadBack
        };
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory,"rdp-events-"+SeatConstants.SeatId+".jsonl"),JsonSerializer.Serialize(entry)+"\n"); } catch { }
    }

    private int _desktopWidth;
    private int _desktopHeight;

    internal MainForm(bool startHidden, bool autoConnect, int httpPort, DesktopSize initialSize,
        bool frameBufferRedirection, bool poolMode = false, bool operatorStart = false,TaskWakeLease? taskWake=null,int? previousOperatorSession=null,DateTimeOffset? previousOperatorLogon=null,OperatorAttemptClaim? operatorClaim=null)
    {
        _poolMode = poolMode;
        _operatorStart = poolMode && operatorStart;
        _operatorClaim=operatorClaim;
        _previousOperatorSession=_operatorStart?previousOperatorSession:null;
        _previousOperatorLogon=_operatorStart?previousOperatorLogon:null;
        _taskWake=taskWake;
        _startHidden = startHidden;
        _autoConnect = autoConnect;
        _httpPort = httpPort;
        _desktopWidth = initialSize.Width;
        _desktopHeight = initialSize.Height;
        _frameBufferRedirectionRequested = frameBufferRedirection;

        Text = SeatConstants.SeatId + " | AI 独立桌面控制台 (Windows Child Session)";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        _normalTitle = Text;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(1310, 890);
        MinimumSize = new Size(800, 560);
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1440, 900);
        Location = new Point(
            Math.Max(wa.Left, wa.Left + (wa.Width - Width) / 2),
            Math.Max(wa.Top, wa.Top + (wa.Height - Height) / 2));
        _savedVisibleBounds = Bounds;

        // 顶部中文操作栏
        _toolbar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 46,
            BackColor = Color.FromArgb(242, 245, 250),
            Padding = new Padding(8, 7, 8, 7)
        };

        _commands = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = false
        };

        _btnConnect = MakeButton("启动 / 连接 AI 桌面", Color.FromArgb(30, 114, 232), Color.White, 155);
        _btnConnect.Click += async (_, _) => await ConnectFromUiAsync();

        _btnToggleHide = MakeButton("隐藏到后台(不断帧)", Color.FromArgb(52, 138, 92), Color.White, 155);
        _btnToggleHide.Click += (_, _) =>
        {
            if (_isHiddenOffscreen) ShowWindowOnScreen();
            else HideOffscreenKeepAlive();
        };

        _btnToggleControl = MakeButton("当前: 只看防误触 (点此接管)", Color.FromArgb(95, 108, 128), Color.White, 210);
        _btnToggleControl.Click += (_, _) => SetViewOnly(!_viewOnly);

        _btnToggleCursor = MakeButton("AI光标: 开", Color.FromArgb(0, 152, 195), Color.White, 105);
        _btnToggleCursor.Click += (_, _) => SetShowAiCursor(!_showAiCursor);

        _cmbRes = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 120,
            Margin = new Padding(6, 4, 6, 0),
            Font = new Font("Microsoft YaHei UI", 9.5f)
        };
        _cmbRes.Items.AddRange(["1280x800", "1600x900", "1920x1080"]);
        string initialResolution = $"{initialSize.Width}x{initialSize.Height}";
        if (!_cmbRes.Items.Contains(initialResolution)) _cmbRes.Items.Add(initialResolution);
        _cmbRes.SelectedItem = initialResolution;
        _cmbRes.SelectedIndexChanged += (_, _) => ApplySelectedResolution();

        _btnLogoff = MakeButton("注销清理子桌面", Color.FromArgb(196, 62, 62), Color.White, 130);
        _btnLogoff.Click += async (_, _) => await LogoffChildAsync(confirm: true);

        _commands.Controls.AddRange([_btnConnect, _btnToggleHide, _btnToggleControl, _btnToggleCursor, _cmbRes, _btnLogoff]);
        _commands.Enabled = !_poolMode;
        _toolbar.Controls.Add(_commands);
        _loginBanner = new Label {
            Dock = DockStyle.Fill, Visible = false, TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(31, 52, 78), Font = new Font("Microsoft YaHei UI", 10f),
            Text = "请在下方 Windows 界面登录或解锁。完成后，请回到 AgentDesk 确认。"
        };
        _toolbar.Controls.Add(_loginBanner);
        _loginBanner.Click+=(_,_)=>{
            if(_humanSession is not int session || !_awaitingProof || !_isRdpConnected) return;
            if(_lateAgentSession!=session) return;
            string command=AgentStartup.ShellCommand(Environment.ProcessPath!,SeatConstants.SeatId,Process.GetCurrentProcess().SessionId,session);
            MessageBox.Show(this,$"在已核实的独立桌面（Windows 会话 {session}）内按 Win+R，运行下面的命令。\n\n{command}\n\n程序就绪后，AgentDesk 会在当前连接内核对身份。",
                "启动本工位的自动化程序",MessageBoxButtons.OK,MessageBoxIcon.Information);
        };

        // 中间独立桌面画中画容器
        _viewerContainer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(20, 24, 32)
        };
        _verificationMask = new Label {
            Dock = DockStyle.Fill, Visible = false, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.FromArgb(242, 245, 250), ForeColor = Color.FromArgb(31, 52, 78),
            Text = "正在核对 Windows 工位身份…"
        };
        _viewerContainer.Controls.Add(_verificationMask);

        // 底部状态栏
        _statusStrip = new StatusStrip { SizingGrip = false };
        _statusLabel = new ToolStripStatusLabel
        {
            Spring = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Microsoft YaHei UI", 9f),
            Text = _lastStateMessage
        };
        _statusStrip.Items.Add(_statusLabel);

        Controls.Add(_viewerContainer);
        Controls.Add(_toolbar);
        Controls.Add(_statusStrip);

        // 系统托盘图标（隐藏到后台时可随时双击呼出）
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("显示 AI 独立桌面", null, (_, _) => ShowWindowOnScreen());
        trayMenu.Items.Add("隐藏到后台（不断帧）", null, (_, _) => HideOffscreenKeepAlive());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出控制台（保留子桌面）", null, (_, _) => { _exitFromTray = true; Close(); });

        _trayIcon = new NotifyIcon
        {
            Icon = this.Icon ?? SystemIcons.Application,
            Text = "AI 独立桌面控制台",
            Visible = !_poolMode,
            ContextMenuStrip = trayMenu
        };
        _trayIcon.DoubleClick += (_, _) =>
        {
            if (_isHiddenOffscreen) ShowWindowOnScreen();
            else HideOffscreenKeepAlive();
        };

        _pollTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _pollTimer.Tick += async (_, _) => { CheckPendingOperatorAttempt(); CheckPendingTaskWake(); await RefreshStatusAsync(); };

        _cursorTimer = new System.Windows.Forms.Timer { Interval = 75 };
        _cursorTimer.Tick += async (_, _) => await PollAiCursorAsync();

        LocationChanged += (_, _) => SyncCursorOverlay();
        SizeChanged += (_, _) => SyncCursorOverlay();
        _viewerContainer.SizeChanged += (_, _) => SyncCursorOverlay();
        _viewerContainer.LocationChanged += (_, _) => SyncCursorOverlay();

        Shown += async (_, _) =>
        {
            _cursorOverlay = new CursorOverlayForm(this) { OverlayEnabled = _showAiCursor };
            if (!StartHttpServer() && _poolMode)
            {
                BeginInvoke(Close);
                return;
            }
            if (_startHidden)
            {
                HideOffscreenKeepAlive();
            }
            else
            {
                SyncCursorOverlay();
            }
            _pollTimer.Start();
            _cursorTimer.Start();
            await RefreshStatusAsync();
            if (_autoConnect)
            {
                if (operatorStart && _poolMode)
                    PresentNativeLogin("请在 Windows 登录提示中输入凭据。连接完成后，可回到 AgentDesk 使用工位。");
                if (_taskWake!=null)
                {
                    if (!CheckPendingTaskWake()) { Close(); return; }
                    PresentNativeLogin("请在 Windows 窗口中登录。AgentDesk 核实桌面后会自动继续等待中的任务。");
                }
                await ConnectFromUiAsync();
            }
        };

        FormClosing += (_, closing) =>
        {
            if (!_exitFromTray && closing.CloseReason == CloseReason.UserClosing &&
                (_nativeLoginActive || (_poolMode && (_isConnecting || _agentClient.HasPin || _awaitingProof && _isRdpConnected))))
            {
                closing.Cancel = true;
                HideOffscreenKeepAlive();
                return;
            }
            _cursorTimer.Stop();
            _pollTimer.Stop();
            try { _cursorOverlay?.Close(); _cursorOverlay?.Dispose(); } catch { }
            BootstrapHelper.DisarmAgentBootstrap();
            _operatorAttempt?.Dispose();
            _httpServer?.Dispose();
            try { if (_ocx != null && _isRdpConnected) _rdpCom.Disconnect(_ocx); } catch { }
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        };
    }

    protected override bool ShowWithoutActivation => _startHidden;

    private bool CheckPendingTaskWake()
    {
        if (_taskWake==null || _agentClient.HasPin) return true;
        if (_taskWakeRetired) return false;
        try { _taskWake.Verify(); return true; }
        catch
        {
            _taskWakeRetired=true;
            SetViewOnly(true);
            HideOffscreenKeepAlive();
            SetStatus("任务启动请求已撤销。");
            return false;
        }
    }

    private async Task ConnectFromUiAsync()
    {
        try { await EnsureConnectedAsync(recreateIfNoAgent: false); }
        catch (Exception ex)
        {
            if (_nativeLoginActive && !_humanSession.HasValue) SetViewOnly(true);
            if(_awaitingProof && !_humanSession.HasValue) _verificationMask.Text=ex.Message;
            SetStatus("Connection failed: " + ex.Message);
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "host-error-" + SeatConstants.SeatId + ".log"), $"{DateTimeOffset.Now:o} {ex}\n"); } catch { }
            if ((_operatorStart || _taskWake!=null) && CanReleaseFailedSetup())
            {
                // Give the provisioner time to read the terminal reason. Recheck on the UI thread before exit.
                await Task.Delay(900);
                if (!IsDisposed && CanReleaseFailedSetup()) Close();
            }
        }
    }

    private bool CanReleaseFailedSetup()
    {
        if (_isConnecting || _isRdpConnected || _agentClient.HasPin || _childSessionId.HasValue ||
            _beforeSetup == null || _loginTcs?.Task.IsCompletedSuccessfully == true && _loginTcs.Task.Result) return false;
        try
        {
            if (_ocx != null && (int)((dynamic)_ocx).Connected != 0) return false;
            return !_agentClient.PipeExists() && _beforeSetup.SetEquals(NativeWts.EnumerateSessionIds());
        }
        catch { return false; }
    }

    internal void PresentPendingSetup(string? hostInstance)
    {
        if (InvokeRequired) { Invoke(() => PresentPendingSetup(hostInstance)); return; }
        if(hostInstance==_controllerInstance && _operatorStart && _awaitingProof && _isRdpConnected && !_agentClient.HasPin)
        {
            SetStatus("正在原连接中重新核对工位程序响应。");
            ShowWindowOnScreen();
            if(_humanSession.HasValue) SetViewOnly(false);
            return;
        }
        if (hostInstance != _controllerInstance || !_operatorStart || !_isConnecting || _agentClient.HasPin ||
            _childSessionId.HasValue || _loginTcs?.Task.IsCompleted != false)
            throw new InvalidOperationException("existing_session_needs_reconnect: 当前没有可安全重新显示的本地登录提示。");
        if (_rdpHost != null) SetViewOnly(false);
        ShowWindowOnScreen();
    }

    private static Button MakeButton(string text, Color back, Color fore, int width) => new()
    {
        Text = text,
        Width = width,
        Height = 31,
        BackColor = back,
        ForeColor = fore,
        FlatStyle = FlatStyle.Flat,
        Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
        Margin = new Padding(0, 0, 8, 0),
        Cursor = Cursors.Hand
    };

    private void ApplySelectedResolution()
    {
        var parts = (_cmbRes.SelectedItem?.ToString() ?? "1280x800").Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
        {
            _desktopWidth = w;
            _desktopHeight = h;
        }
    }

    private bool StartHttpServer()
    {
        try
        {
            _httpServer = new HttpApiServer(this, _agentClient, _httpPort, _poolMode);
            _httpServer.Start();
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"警告：本地 HTTP 服务启动失败（端口 {_httpPort}）：{ex.Message}");
            return false;
        }
    }

    private void SetStatus(string message)
    {
        _lastStateMessage = message;
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => SetStatus(message));
            return;
        }
        int mySid = Process.GetCurrentProcess().SessionId;
        string childStr = _childSessionId.HasValue ? _childSessionId.Value.ToString() : "无";
        string agentStr = _lastAgentHello != null ? $"在线(PID {_lastAgentHello.ProcessId}, {_lastAgentHello.ScreenWidth}x{_lastAgentHello.ScreenHeight})" : "未连接";
        string visStr = _isHiddenOffscreen ? "后台运行" : "前台可见";
        _statusLabel.Text = $"主会话:{mySid} | AI子会话:{childStr} | 代理:{agentStr} | 窗口:{visStr} | API: http://127.0.0.1:{_httpPort} | {message}";
    }

    internal void SetViewOnly(bool viewOnly)
    {
        if (InvokeRequired) { Invoke(() => SetViewOnly(viewOnly)); return; }
        if (_awaitingProof && !(_operatorStart && _humanSession.HasValue && _isRdpConnected)) viewOnly = true;
        _viewOnly = viewOnly;
        if (_nativeLoginActive && viewOnly)
        {
            _nativeLoginActive = false;
            _operatorDesktop = false;
            _loginBanner.Visible = false;
            _commands.Visible = true;
            _statusStrip.Visible = true;
            Text = _normalTitle;
            SyncCursorOverlay();
        }
        if (_rdpHost != null && !_rdpHost.IsDisposed)
        {
            _rdpHost.Enabled = !_viewOnly;
        }
        _btnToggleControl.Text = _viewOnly ? "当前: 只看防误触 (点此接管)" : "当前: 可亲自操作 (点此防误触)";
        _btnToggleControl.BackColor = _viewOnly ? Color.FromArgb(95, 108, 128) : Color.FromArgb(218, 130, 20);
        SetStatus(_viewOnly ? "已切换为只看防误触模式" : "已切换为可亲自操作模式，可直接点击小桌面");
    }

    internal void HideOffscreenKeepAlive()
    {
        if (InvokeRequired) { Invoke(HideOffscreenKeepAlive); return; }
        if (_nativeLoginActive && _rdpHost != null)
        {
            // The user may close the login window before returning to the pool monitor.
            // Keep the seat reserved and captures blocked until the broker confirms return.
            _viewOnly = true;
            _rdpHost.Enabled = false;
        }
        if (!_isHiddenOffscreen)
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            _savedVisibleBounds = Bounds;
        }
        // 核心技巧：不最小化、不 Hide，而是移到所有显示器可视区外并取消任务栏占用，保持 RDP 渲染管线持续刷新不断帧！
        var vs = SystemInformation.VirtualScreen;
        WindowState = FormWindowState.Normal;
        ShowInTaskbar = false;
        Bounds = new Rectangle(vs.Left - Math.Max(Width, _desktopWidth + 40) - 200, vs.Top, Math.Max(Width, _desktopWidth + 30), Math.Max(Height, _desktopHeight + 90));
        _isHiddenOffscreen = true;
        _btnToggleHide.Text = "显示 AI 桌面窗口";
        SyncCursorOverlay();
        SetStatus("已隐藏到屏幕外后台继续运行（双击右下角托盘图标可随时查看）");
    }

    internal void ShowWindowOnScreen()
    {
        if (InvokeRequired) { Invoke(ShowWindowOnScreen); return; }
        WindowState = FormWindowState.Normal;
        ShowInTaskbar = true;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1440, 900);
        var b = _savedVisibleBounds;
        if (b.Width < 600 || b.Height < 400 || !Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(b)))
        {
            b = new Rectangle(
                Math.Max(wa.Left, wa.Left + (wa.Width - 1310) / 2),
                Math.Max(wa.Top, wa.Top + (wa.Height - 890) / 2),
                Math.Min(1310, wa.Width - 40),
                Math.Min(890, wa.Height - 40));
        }
        Bounds = b;
        _isHiddenOffscreen = false;
        _btnToggleHide.Text = "隐藏到后台(不断帧)";
        Activate();
        SyncCursorOverlay();
        SetStatus("已显示 AI 独立桌面窗口");
    }

    internal bool NativeLoginActive => _nativeLoginActive;
    internal bool OperatorDesktop => _operatorDesktop;
    internal string ControllerInstance => _controllerInstance;

    internal bool CanLockForMonitor()
    {
        if(InvokeRequired) return (bool)Invoke(CanLockForMonitor);
        return !_operatorDesktop || _isHiddenOffscreen && _viewOnly;
    }

    internal void HideOperatorDesktop(int session, DateTimeOffset started, bool onlyIfClosed)
    {
        if (InvokeRequired) { Invoke(() => HideOperatorDesktop(session,started,onlyIfClosed)); return; }
        if (!_operatorDesktop || !MatchesIdentity(session,started) || onlyIfClosed && (!_isHiddenOffscreen || !_viewOnly))
            throw new InvalidOperationException("原生桌面已变化。");
        HideOffscreenKeepAlive();
    }

    internal void OpenNativeLogin(int session, DateTimeOffset started, bool operatorDesktop=false)
    {
        if (InvokeRequired) { Invoke(() => OpenNativeLogin(session, started,operatorDesktop)); return; }
        if (!_poolMode || !MatchesIdentity(session, started) || _rdpHost == null)
            throw new InvalidOperationException("The verified RDP workstation is unavailable.");
        _operatorDesktop=operatorDesktop;
        PresentNativeLogin(operatorDesktop
            ? "已接管此工位，可直接使用键盘和鼠标。关闭窗口即可返回监控。"
            : "请在此 Windows 窗口中登录或解锁。");
        SetViewOnly(false);
        ShowWindowOnScreen();
        _rdpHost.Focus();
    }

    private void PresentNativeLogin(string message)
    {
        _nativeLoginActive = true;
        string number = SeatConstants.SeatId.StartsWith("seat-", StringComparison.Ordinal) ? SeatConstants.SeatId[5..] : SeatConstants.SeatId;
        Text = _operatorDesktop ? $"AgentDesk · 工位 {number} · 独立桌面" : $"AgentDesk · 工位 {number} · Windows 登录";
        _commands.Visible = false;
        _statusStrip.Visible = false;
        _loginBanner.Text = message;
        _loginBanner.Visible = true;
        _loginBanner.BringToFront();
    }

    internal void SetShowAiCursor(bool show)
    {
        if (InvokeRequired) { Invoke(() => SetShowAiCursor(show)); return; }
        _showAiCursor = show;
        _btnToggleCursor.Text = _showAiCursor ? "AI光标: 开" : "AI光标: 关";
        _btnToggleCursor.BackColor = _showAiCursor ? Color.FromArgb(0, 152, 195) : Color.FromArgb(120, 126, 136);
        if (_cursorOverlay != null && !_cursorOverlay.IsDisposed)
        {
            _cursorOverlay.OverlayEnabled = _showAiCursor;
        }
        SyncCursorOverlay();
    }

    private void SyncCursorOverlay()
    {
        if (_cursorOverlay == null || _cursorOverlay.IsDisposed || !IsHandleCreated) return;
        bool visibleOnScreen = !_nativeLoginActive && Visible && !_isHiddenOffscreen && WindowState != FormWindowState.Minimized;
        if (!visibleOnScreen)
        {
            _cursorOverlay.SyncBounds(Rectangle.Empty, false);
            return;
        }
        var screenTopLeft = _viewerContainer.PointToScreen(Point.Empty);
        var rect = new Rectangle(screenTopLeft, _viewerContainer.ClientSize);
        _cursorOverlay.SyncBounds(rect, true);
    }

    private async Task PollAiCursorAsync()
    {
        if (_nativeLoginActive || !_showAiCursor || _isHiddenOffscreen || !Visible || WindowState == FormWindowState.Minimized) return;
        if (!_isRdpConnected || _lastAgentHello == null) return;
        if (Interlocked.CompareExchange(ref _cursorPolling, 1, 0) != 0) return;
        try
        {
            var data = await _agentClient.CallAsync("mouse_pos", null, 450);
            if (data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("x", out var xEl) && data.TryGetProperty("y", out var yEl))
            {
                int rw = _lastAgentHello?.ScreenWidth > 0 ? _lastAgentHello.ScreenWidth : _desktopWidth;
                int rh = _lastAgentHello?.ScreenHeight > 0 ? _lastAgentHello.ScreenHeight : _desktopHeight;
                _cursorOverlay?.UpdateCursor(xEl.GetInt32(), yEl.GetInt32(), rw, rh);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _cursorPolling, 0);
        }
    }

    internal void NotifyAiMouseMove(int x, int y)
    {
        int rw = _lastAgentHello?.ScreenWidth > 0 ? _lastAgentHello.ScreenWidth : _desktopWidth;
        int rh = _lastAgentHello?.ScreenHeight > 0 ? _lastAgentHello.ScreenHeight : _desktopHeight;
        _cursorOverlay?.UpdateCursor(x, y, rw, rh);
    }

    internal void NotifyAiMouseClick(int x, int y, string button, string action)
    {
        int rw = _lastAgentHello?.ScreenWidth > 0 ? _lastAgentHello.ScreenWidth : _desktopWidth;
        int rh = _lastAgentHello?.ScreenHeight > 0 ? _lastAgentHello.ScreenHeight : _desktopHeight;
        _cursorOverlay?.UpdateCursor(x, y, rw, rh);
        _cursorOverlay?.TriggerClickEffect(x, y, button, action);
    }

    internal void NotifyAiMouseDrag(int x1, int y1, int x2, int y2)
    {
        int rw = _lastAgentHello?.ScreenWidth > 0 ? _lastAgentHello.ScreenWidth : _desktopWidth;
        int rh = _lastAgentHello?.ScreenHeight > 0 ? _lastAgentHello.ScreenHeight : _desktopHeight;
        _cursorOverlay?.UpdateCursor(x2, y2, rw, rh);
        _cursorOverlay?.TriggerDragEffect(x1, y1, x2, y2);
    }

    private void CreateFreshRdpControl()
    {
        _connectionProof?.Invalidate();
        _connectionProof=null;
        _agentConnectionProof?.Invalidate(); _agentConnectionProof=null;
        _agentBootstrapAttempted=false; _reattachedSession=null;
        _humanSession=null;
        if (_rdpHost != null)
        {
            try { if (_ocx != null && _isRdpConnected) _rdpCom.Disconnect(_ocx); } catch { }
            _viewerContainer.Controls.Remove(_rdpHost);
            _rdpHost.Dispose();
            _rdpHost = null;
            _ocx = null;
            _isRdpConnected = false;
        }

        Exception? lastEx = null;
        foreach (string clsid in RdpComHelper.CandidateClsids)
        {
            RdpAxHost? host = null;
            try
            {
                host = new RdpAxHost(clsid)
                {
                    Dock = DockStyle.Fill,
                    TabStop = false,
                    Enabled = !_viewOnly
                };
                ((ISupportInitialize)host).BeginInit();
                _viewerContainer.Controls.Add(host);
                ((ISupportInitialize)host).EndInit();
                _ = Handle;
                _ = host.Handle;
                object ocx = host.Client;

                var ext = (IExtendedSettings)ocx;
                object vTrue = true;
                object scale100 = 100u;
                object vFalse = false;
                ext.Put("ConnectToChildSession", ref vFalse);
                ext.Put("DesktopScaleFactor", ref scale100);
                ext.Put("DeviceScaleFactor", ref scale100);

                dynamic client = ocx;
                if(_poolMode)
                {
                    var proof=new RdpSessionProof();
                    var agentProof=new InteractiveAgentConnectionProof();
                    try
                    {
                        client.CreateVirtualChannels(proof.Channel+","+agentProof.Channel);
                        _rdpCom.Subscribe(ocx,"OnChannelReceivedData",(Action<string,string>)proof.Receive);
                        _connectionProof=proof;
                        _agentConnectionProof=agentProof;
                        _rdpCom.Subscribe(ocx,"OnChannelReceivedData",(Action<string,string>)agentProof.Receive);
                    }
                    catch(Exception error) when(error is COMException or ArgumentException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
                    {
                        _connectionProof=null;
                        RecordRdpEvent("operator-channel-unavailable");
                    }
                }
                _connectionOptions=ConnectionOptions.Load();
                // Load validates a numeric loopback RDP destination before any connection can be opened.
                _frameBufferRedirectionReadBack = null;
                _frameBufferRedirectionReadBack = RdpComHelper.ConfigureFrameBufferRedirection(ocx, _frameBufferRedirectionRequested);
                client.Server = _connectionOptions.Server;
                client.UserName = Environment.UserName;
                client.Domain = Environment.MachineName;
                client.DesktopWidth = _desktopWidth;
                client.DesktopHeight = _desktopHeight;

                dynamic adv6 = client.AdvancedSettings6;
                adv6.RedirectClipboard = false;
                adv6.RedirectDrives = false;
                adv6.SmartSizing = true;
                adv6.EnableAutoReconnect = false;
                adv6.GrabFocusOnConnect = false;
                adv6.RDPPort = _connectionOptions.Port;

                dynamic adv7 = client.AdvancedSettings7;
                adv7.ConnectToAdministerServer = false;
                adv7.EnableCredSspSupport = _connectionOptions.EnableCredSsp;

                // 实测验证：允许凭据提示在重启后的会话中同样免密秒连，避免意外触发 2055 误杀
                _rdpCom.SetAllowPromptingForCredentials(ocx, true);
                _rdpCom.SetCredentialMode(ocx,_connectionOptions.EnableCredSsp);
                RecordRdpEvent("configured",ocx:ocx);
                var attempt = _loginTcs;
                bool IsCurrentAttempt() => ReferenceEquals(_ocx, ocx) && ReferenceEquals(_loginTcs, attempt);

                _rdpCom.Subscribe(ocx, "OnConnected", (Action)(() =>
                {
                    if (!IsCurrentAttempt()) return;
                    RecordRdpEvent("connected",ocx:ocx);
                    _isRdpConnected = true;
                    SetStatus("已建立子桌面连接，等待登录完成…");
                }));
                _rdpCom.Subscribe(ocx, "OnLoginComplete", (Action)(() =>
                {
                    if (!IsCurrentAttempt()) return;
                    if (_poolMode && !_agentClient.HasPin)
                    {
                        _awaitingProof = true;
                        SetViewOnly(true);
                        _verificationMask.Visible = true;
                        _verificationMask.BringToFront();
                    }
                    RecordRdpEvent("login-complete",ocx:ocx);
                    _isRdpConnected = true;

                    attempt?.TrySetResult(true);
                    SetStatus($"AI 独立桌面登录完成（子会话 {_childSessionId}）");
                }));
                _rdpCom.Subscribe(ocx, "OnDisconnected", (Action<int>)(code =>
                {
                    if (!IsCurrentAttempt()) return;
                    RecordRdpEvent("disconnected",code,ocx);
                    _lateAgentSession=null;
                    _humanSession=null; _connectionProof?.Invalidate(); _connectionProof=null;
                    _agentConnectionProof?.Invalidate(); _agentConnectionProof=null;
                    if(_awaitingProof) { SetViewOnly(true); _verificationMask.Visible=true; _verificationMask.BringToFront(); }
                    _isRdpConnected = false;
                    attempt?.TrySetResult(false);
                    SetStatus($"子桌面连接已断开（代码 {code}）");
                }));
                _rdpCom.Subscribe(ocx, "OnFatalError", (Action<int>)(code =>
                {
                    if (!IsCurrentAttempt()) return;
                    RecordRdpEvent("fatal-error",code,ocx);
                    _lateAgentSession=null;
                    _humanSession=null; _connectionProof?.Invalidate(); _connectionProof=null;
                    _agentConnectionProof?.Invalidate(); _agentConnectionProof=null;
                    if(_awaitingProof) { SetViewOnly(true); _verificationMask.Visible=true; _verificationMask.BringToFront(); }
                    _isRdpConnected = false;
                    attempt?.TrySetResult(false);
                    SetStatus($"子桌面发生严重错误（代码 {code}）");
                }));

                _rdpHost = host;
                _ocx = ocx;
                _supportsDisplayUpdate = _rdpCom.SupportsDisplayUpdate(ocx);
                return;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                if (host != null)
                {
                    _viewerContainer.Controls.Remove(host);
                    host.Dispose();
                }
                if (ex is NotSupportedException) throw;
            }
        }
        throw new InvalidOperationException("无法创建系统 RDP ActiveX 控件", lastEx);
    }

    internal async Task<object> EnsureConnectedAsync(bool recreateIfNoAgent = false, int? width = null, int? height = null)
    {
        if (_operatorStart && _operatorAttempt == null)
            _operatorAttempt=OperatorAttemptLease.Open(SeatConstants.SeatId,_operatorClaim ?? throw new InvalidOperationException("operator_attempt_expired"));
        await _connectLock.WaitAsync();
        try {
            _isConnecting=true;
            if (_awaitingProof && !_agentClient.HasPin)
                throw new InvalidOperationException("已有 Windows 登录等待核对，已停止输入。请先核对原会话。");
            if(_childSessionId.HasValue && _isRdpConnected) {
                _lastAgentHello=await _agentClient.TryVerifyHelloAsync(_childSessionId,1200);
                if(_lastAgentHello!=null) return GetStatusObject();
                throw new InvalidOperationException("Pinned session agent unavailable; desktop preserved, no automatic rebuild.");
            }
            if (_agentClient.HasPin) throw new InvalidOperationException("This controller belongs to an earlier desktop. Start a fresh controller for a new session.");
            using var lease=await BootstrapLease.AcquireAsync();
            if (!CheckPendingOperatorAttempt()) throw new InvalidOperationException("operator_attempt_expired: 工位接管预约已失效。");
            var priorAgent=await _agentClient.TryVerifyHelloAsync(null,800);
            if(priorAgent!=null && !(_operatorStart && _previousOperatorSession==priorAgent.SessionId && _previousOperatorLogon.HasValue &&
                NativeWts.SessionLogonTime(priorAgent.SessionId)==_previousOperatorLogon.Value)) throw new InvalidOperationException("This seat already has an agent in another connection. Existing desktop preserved; reconnect recovery requires inspection.");
            var existing=NativeWts.EnumerateSessionIds();
            if (_operatorStart || _taskWake!=null) _beforeSetup = existing;
            if (_taskWake!=null)
            {
                _taskWake.Verify();
                if (_agentClient.PipeExists()) throw new InvalidOperationException("existing_session_needs_reconnect: 目标工位已有代理。");
                TaskWake.RequireKnownSessions(NativeWts.TaskDesktopSessions(Process.GetCurrentProcess().SessionId),_taskWake.Claim.VerifiedPeerSessions);
            }
            if(width.HasValue && height.HasValue) { _desktopWidth=Math.Clamp(width.Value,800,3840);_desktopHeight=Math.Clamp(height.Value,600,2160); }
            if (!_poolMode) BootstrapHelper.ArmAgentBootstrap(Environment.ProcessPath!);
            try {
                _loginTcs=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _lastDisconnectCode=null;_lastExtendedReason=null;_lastDisconnectDescription=null;
                Invoke(()=>{
                    SetViewOnly(false);
                    SetStatus("Connecting same-account session. Enter the password in the Windows RDP login screen if shown.");
                    CreateFreshRdpControl();
                    _taskWake?.Verify();
                    Marshal.ThrowExceptionForHR(_rdpCom.Connect(_ocx!));
                });
                var completed=await Task.WhenAny(_loginTcs.Task,Task.Delay(120000));
                if(completed!=_loginTcs.Task) throw new TimeoutException("RDP login did not finish within 120 seconds. Existing sessions preserved.");
                if(!_loginTcs.Task.Result) throw new InvalidOperationException($"RDP disconnected before login: code={_lastDisconnectCode}, extended={_lastExtendedReason}, {_lastDisconnectDescription}. Existing sessions preserved.");
                var deadline=DateTime.UtcNow.AddSeconds(60);
                var loginAge=Stopwatch.StartNew();
                while(DateTime.UtcNow<deadline) {
                    var hello=await _agentClient.TryVerifyHelloAsync(null,1200);
                    if(hello!=null) {
                        await VerifyAgentTargetAsync(hello.SessionId,existing,existing.Contains(hello.SessionId));
                        AcceptChild(hello,existing);
                        return GetStatusObject();
                    }
                    if(_poolMode && loginAge.Elapsed>=TimeSpan.FromSeconds(8) && _bootstrapStatus==null)
                    {
                        _newSessions=NativeWts.EnumerateSessionIds().Except(existing).Order().ToArray();
                        (_bootstrapStatus,_lateAgentSession)=AgentStartup.InspectNewSession(Process.GetCurrentProcess().SessionId,
                            _newSessions,NativeWts.IsCurrentAccountRdpSession);
                        if(_lateAgentSession==null)
                        {
                            if(_newSessions.Length==0 && _operatorStart && _connectionProof!=null && _previousOperatorSession is int previous &&
                               existing.Contains(previous) && NativeWts.IsCurrentAccountRdpSession(previous))
                            {
                                await VerifyHumanWindowAsync(previous,existing,_connectionProof,true);
                                await StartProvenAgentAsync(previous,existing,true);
                                if(IsVerifiedReconnection(previous,existing))
                                {
                                    _lateAgentSession=previous;
                                    _bootstrapStatus="restoring-agent";
                                    continue;
                                }
                            }
                            RecordRdpEvent("session-proof-unavailable");
                            throw new InvalidOperationException(_newSessions.Length==0
                                ?"Windows 已登录，但没有新增的独立会话，可能重连了已有桌面。已保留该连接，请核对原会话。"
                                :"登录后无法核实唯一新增且属于当前账户的 RDP 会话。已保留连接和原有桌面。");
                        }
                        RecordRdpEvent("waiting-for-agent");
                        if(_operatorStart && _connectionProof!=null)
                            await VerifyHumanWindowAsync(_lateAgentSession.Value,existing,_connectionProof);
                        await StartProvenAgentAsync(_lateAgentSession.Value,existing,false);
                    }
                    await Task.Delay(400);
                }
                _bootstrapStatus="agent-not-ready";
                RecordRdpEvent("agent-not-ready");
                throw new TimeoutException("Windows 登录已完成，但尚未收到已验证的工位程序响应。请查看 agent-start-"+SeatConstants.SeatId+
                    ".jsonl；原连接会继续核对相同会话，所有输入保持锁定。");
            } finally { if (!_poolMode) BootstrapHelper.DisarmAgentBootstrap(); }
        } finally { _isConnecting=false;_connectLock.Release(); }
    }

    private async Task VerifyHumanWindowAsync(int session,HashSet<int> before,RdpSessionProof proof,bool existing=false)
    {
        try
        {
            await proof.VerifyAsync(session);
            var after=NativeWts.EnumerateSessionIds();
            bool candidate=existing ? IsReconnectCandidate(session,before) : _lateAgentSession==session &&
                NativeWts.IsOnlyNewIndependentSession(session,Process.GetCurrentProcess().SessionId,before,after);
            if(!ReferenceEquals(proof,_connectionProof) || !_operatorStart || !_isRdpConnected || !_awaitingProof ||
                _agentClient.HasPin || !candidate || !BootstrapScopeCurrent(session,before,existing) || !NativeWts.IsCurrentAccountRdpSession(session) ||
                NativeWts.WTSGetActiveConsoleSessionId()==(uint)session) return;
            _humanSession=session;
            _humanLogon=NativeWts.SessionLogonTime(session);
            _operatorDesktop=true;
            PresentNativeLogin(existing?"已核实原有独立桌面，可使用键鼠。此连接仅供人工操作。":
                "已核实独立桌面，可使用键鼠。Agent 尚未就绪，点击此处查看工位程序启动说明。");
            _verificationMask.Visible=false;
            if(!_isHiddenOffscreen) { SetViewOnly(false); _rdpHost?.Focus(); }
            RecordRdpEvent("human-desktop-verified");
        }
        catch(Exception error) when(error is TimeoutException or Win32Exception or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            RecordRdpEvent("human-channel-unverified");
        }
    }

    private void AcceptChild(AgentHelloInfo hello,HashSet<int> before)
    {
        if(InvokeRequired) { Invoke(()=>AcceptChild(hello,before)); return; }
        var after=NativeWts.EnumerateSessionIds();
        _newSessions=after.Except(before).Order().ToArray();
        if(!_isRdpConnected || (_poolMode && !_awaitingProof) ||
            _poolMode && _agentConnectionProof?.VerifiedSessionId!=hello.SessionId ||
            _poolMode && !BootstrapScopeCurrent(hello.SessionId,before,before.Contains(hello.SessionId)) ||
            !CheckPendingOperatorAttempt() ||
            !(NativeWts.IsOnlyNewIndependentSession(hello.SessionId,Process.GetCurrentProcess().SessionId,before,after) ||
                IsVerifiedReconnection(hello.SessionId,before)) ||
            _lateAgentSession is int candidate && candidate!=hello.SessionId ||
            !hello.IsRemoteSession || !NativeWts.IsCurrentAccountRdpSession(hello.SessionId))
            throw new InvalidOperationException("无法确认原连接指向唯一新增且属于当前账户的独立会话。工位保持只读。");
        if(!CheckPendingTaskWake()) throw new InvalidOperationException("task_wake_expired: 登录期间任务预留已撤销。");
        _reattachedSession=before.Contains(hello.SessionId)?hello.SessionId:null;
        _agentClient.PinSession(hello);
        _childSessionId=(uint)hello.SessionId;
        _lastAgentHello=hello;
        _bootstrapStatus="verified";
        RecordRdpEvent(_taskWake!=null?"task-session-pinned":"session-pinned");
        _awaitingProof=false;
        _nativeLoginActive=false; _operatorDesktop=false; _loginBanner.Visible=false;
        _humanSession=null;
        _connectionProof?.Invalidate();
        _connectionProof=null;
        _agentConnectionProof?.Invalidate(); _agentConnectionProof=null;
        _lateAgentSession=null;
        _verificationMask.Visible=false;
        SetViewOnly(true);
        if(_operatorStart || _taskWake!=null) HideOffscreenKeepAlive();
        SetStatus($"READY: seat {SeatConstants.SeatId}, ordinary session {hello.SessionId}, same Windows account.");
    }

    internal async Task<object> LogoffChildAsync(bool confirm)
    {
        if (confirm)
        {
            var r = MessageBox.Show(
                "确定要注销并关闭当前的 AI 独立桌面吗？\n\n这会关闭独立桌面里正在运行的所有程序（不会影响你现在的主桌面）。",
                "注销 AI 独立桌面", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return GetStatusObject();
        }

        await _connectLock.WaitAsync();
        try
        {
            if (!_childSessionId.HasValue || !_isRdpConnected ||
                await _agentClient.TryVerifyHelloAsync(_childSessionId) == null)
                throw new InvalidOperationException("The original session identity is unavailable; logoff refused.");
            try { await _agentClient.CallAsync("shutdown", null, 1000); } catch { }
            Invoke(() =>
            {
                try { if (_ocx != null && _isRdpConnected) _rdpCom.Disconnect(_ocx); } catch { }
                _isRdpConnected = false;
            });
            if(_childSessionId.HasValue && _childSessionId.Value>0 && _childSessionId.Value!=Process.GetCurrentProcess().SessionId) {
                var result=NativeWts.LogoffSession((int)_childSessionId.Value,wait:true);
                if(!result.Ok) throw new System.ComponentModel.Win32Exception(result.LastError);
            }
            _childSessionId = null;
            _lastAgentHello = null;
            SetStatus("已注销并清理 AI 独立桌面");
            return GetStatusObject();
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task RefreshStatusAsync()
    {
        if(_isConnecting) return;
        if(_operatorStart && _awaitingProof && _isRdpConnected && _beforeSetup!=null && _lateAgentSession is int candidate)
        {
            if(_lateProbe) return;
            _lateProbe=true;
            try
            {
                var hello=await _agentClient.TryVerifyHelloAsync((uint)candidate,850);
                if(hello!=null && !IsDisposed && _lateAgentSession==candidate) AcceptChild(hello,_beforeSetup);
            }
            catch(Exception error)
            {
                _lateAgentSession=null;
                _bootstrapStatus="identity-rejected";
                RecordRdpEvent("late-session-rejected");
                SetStatus(error.Message);
            }
            finally { _lateProbe=false; }
            return;
        }
        try {
            if(_childSessionId.HasValue) _lastAgentHello=await _agentClient.TryVerifyHelloAsync(_childSessionId,800);
            else _lastAgentHello=null;
            SetStatus(_lastStateMessage);
        } catch { _lastAgentHello=null; }
    }

    internal bool IsRdpConnected => _isRdpConnected;
    internal bool IsAgentOnline => _lastAgentHello != null;

    internal async Task<DesktopReadiness> ReadDesktopReadinessAsync(int session, DateTimeOffset started, CancellationToken ct)
    {
        if (!_poolMode || _lastAgentHello?.PoolProtocolVersion is not >= 2 || !MatchesIdentity(session, started))
            throw new InvalidOperationException("The pinned child cannot attest desktop readiness.");
        var data = await _agentClient.CallAsync("desktop_readiness", null, 2500, ct);
        if (!MatchesIdentity(session, started))
            throw new InvalidOperationException("The pinned desktop identity changed during the probe.");
        return data.Deserialize<DesktopReadiness>(SeatConstants.JsonOptions)
            ?? throw new InvalidOperationException("Empty readiness response.");
    }

    internal bool MatchesIdentity(int session, DateTimeOffset started)
    {
        var hello = _lastAgentHello;
        return _isRdpConnected && hello != null && hello.PoolProtocolVersion >= 1 &&
            hello.SessionId == session && _childSessionId == session && hello.StartedAtUtc == started;
    }

    internal async Task<object> ResizeAsync(int width, int height, CancellationToken ct)
    {
        if (width is < 800 or > 3840 || height is < 600 or > 2160)
            throw new ArgumentException("Resolution must be within 800x600 and 3840x2160.");
        await _connectLock.WaitAsync(ct);
        try
        {
            var before = _lastAgentHello ?? throw new InvalidOperationException("Seat is offline.");
            if (!_isRdpConnected || !_supportsDisplayUpdate) throw new InvalidOperationException("Dynamic display update unavailable.");
            if (before.ScreenWidth != width || before.ScreenHeight != height)
            {
                // Fence the old coordinate space, including when verification times out after a successful RDP update.
                Interlocked.Increment(ref _displayGeneration);
                Invoke(() => _rdpCom.UpdateDisplaySettings(_ocx!, width, height));
            }
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(12))
            {
                ct.ThrowIfCancellationRequested();
                var observed = await _agentClient.TryVerifyHelloAsync(_childSessionId);
                if (observed != null && observed.ScreenWidth == width && observed.ScreenHeight == height)
                {
                    var frame = await _agentClient.CallAsync("frame_probe", null, 4000, ct);
                    if (frame.GetProperty("width").GetInt32() == width && frame.GetProperty("height").GetInt32() == height)
                    {
                        _lastAgentHello = observed;
                        _desktopWidth = width;
                        _desktopHeight = height;
                        return new { width, height, displayGeneration = Volatile.Read(ref _displayGeneration), frameVerified = true };
                    }
                }
                await Task.Delay(150, ct);
            }
            throw new TimeoutException("RDP update did not produce a captured frame at the requested resolution.");
        }
        finally { _connectLock.Release(); }
    }

    internal object GetStatusObject()
    {
        return new
        {
            build = "agentdesk-pool-v1",
            launchProtocolVersion = 6,
            controllerPid = Environment.ProcessId,
            taskWakeAttemptId = _taskWake?.Claim.AttemptId,
            controllerInstance = _controllerInstance,
            setupLoginPending = _operatorStart && !_agentClient.HasPin &&
                (_isConnecting && _loginTcs?.Task.IsCompleted == false || _awaitingProof && _isRdpConnected && (_lateAgentSession.HasValue || _humanSession.HasValue)),
            bootstrapStatus=_bootstrapStatus,helloResult=_agentClient.LastHelloResult,bootstrapCandidate=_lateAgentSession,
            bootstrapPriorSessions=_bootstrapStatus==null?null:_beforeSetup?.Order().ToArray(),bootstrapNewSessions=_newSessions,
            localHumanSession=_isRdpConnected?_humanSession:null,
            operatorReattachedSession=_reattachedSession,
            operatorReattachedLogonUtcTicks=_reattachedSession.HasValue?_previousOperatorLogon?.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture):null,
            capabilities = new {
                guardedRequests = _poolMode, localToken = _poolMode, guardedShutdown = _poolMode && _lastAgentHello?.PoolProtocolVersion >= 3,
                releaseInput = _poolMode && _lastAgentHello?.PoolProtocolVersion >= 1,
                desktopReadiness = _poolMode && _lastAgentHello?.PoolProtocolVersion >= 2,
                taskProcesses = _poolMode && _lastAgentHello?.PoolProtocolVersion >= 1,
                dynamicResolution = _poolMode && _supportsDisplayUpdate && _lastAgentHello?.PoolProtocolVersion >= 1,
                cursorOverlay = _poolMode, nativeLogin = _poolMode, operatorControls = _poolMode
            },
            cursorOverlay = _showAiCursor,
            nativeLoginWindowOpen = _nativeLoginActive && !_isHiddenOffscreen,
            nativeLoginReserved = _nativeLoginActive,
            displayGeneration = Volatile.Read(ref _displayGeneration),
            seatId = SeatConstants.SeatId,
            backend = "ordinary-wts",
            clientSettings = _connectionOptions,
            lastDisconnectCode = _lastDisconnectCode,
            lastExtendedReason = _lastExtendedReason,
            lastDisconnectDescription = _lastDisconnectDescription,
            hostUserSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value,
            sameAccountDifferentSessions = _lastAgentHello != null &&
                _lastAgentHello.SessionId != Process.GetCurrentProcess().SessionId &&
                string.Equals(_lastAgentHello.UserSid, System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value, StringComparison.OrdinalIgnoreCase),
            hostSessionId = Process.GetCurrentProcess().SessionId,
            childSessionsEnabled = false,
            childSessionId = _childSessionId,
            rdpConnected = _isRdpConnected,
            windowVisibleOnScreen = !_isHiddenOffscreen,
            viewOnly = _viewOnly,
            requestedWidth = _desktopWidth,
            requestedHeight = _desktopHeight,
            frameBufferRedirectionRequested = _frameBufferRedirectionRequested,
            frameBufferRedirectionReadBack = _frameBufferRedirectionReadBack,
            httpUrl = $"http://127.0.0.1:{_httpPort}",
            agentOnline = _isRdpConnected && _lastAgentHello != null,
            agent = _lastAgentHello,
            message = _lastStateMessage
        };
    }
}
