using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiDesktopSeat.Core;

namespace AiDesktopSeatCli;

internal static class Program
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(65) };
    private static string _baseUrl = SeatConstants.DefaultHostUrl;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        string? urlEnv = Environment.GetEnvironmentVariable("AI_SEAT_URL");
        if (!string.IsNullOrWhiteSpace(urlEnv)) _baseUrl = urlEnv.TrimEnd('/');

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        if (string.Equals(args[0], "--mcp", StringComparison.OrdinalIgnoreCase))
        {
            return await RunMcpServerAsync();
        }

        try
        {
            return await RunCliCommandAsync(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return 1;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
AiDesktopSeatCli — AI 独立桌面命令行与 MCP 接入工具

用法：
  AiDesktopSeatCli --mcp                                  启动标准 MCP Server (stdio)
  AiDesktopSeatCli status                                 查看主控端与子桌面状态
  AiDesktopSeatCli connect [width] [height]               连接/启动 AI 独立桌面
  AiDesktopSeatCli show | hide | logoff                   显示窗口 / 隐藏到后台 / 注销子桌面
  AiDesktopSeatCli gpu                                    查看子桌面显卡与 DXGI 状态
  AiDesktopSeatCli screenshot <out.png> [auto|gdi|dxgi]   截取子桌面画面到文件
  AiDesktopSeatCli move <x> <y>                           移动子桌面鼠标
  AiDesktopSeatCli click <x> <y> [left|right] [click|double]
  AiDesktopSeatCli drag <x1> <y1> <x2> <y2>               拖拽
  AiDesktopSeatCli scroll <deltaY> [x] [y]                滚轮（正上负下，如 -360）
  AiDesktopSeatCli type <文本> [--clipboard]              输入中英文文本
  AiDesktopSeatCli press <按键名>                         按下单个按键（如 enter, esc, f5）
  AiDesktopSeatCli hotkey <ctrl+l>                        按下组合快捷键
  AiDesktopSeatCli launch <程序路径或网址> [参数]           在子桌面打开程序
  AiDesktopSeatCli windows                                列出子桌面可见窗口
  AiDesktopSeatCli focus <窗口标题关键字>                   激活子桌面指定窗口
  AiDesktopSeatCli selftest                               全自动真机验证（截图+隔离+后台不断帧+GPU）
""");
    }

    private static async Task EnsureHostRunningAsync(bool autoConnect)
    {
        try { using var response=await Http.GetAsync($"{_baseUrl}/status"); if(response.IsSuccessStatusCode) return; } catch { }
        throw new InvalidOperationException("Start the matching seat host using Start-Multiple.cmd; AI_SEAT_URL selects its loopback port.");
    }

    private static async Task<JsonElement> GetApiAsync(string path)
    {
        using var resp = await Http.GetAsync(_baseUrl + path);
        string text = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (!resp.IsSuccessStatusCode || !(root.TryGetProperty("ok", out var ok) && ok.GetBoolean()))
        {
            string err = root.TryGetProperty("error", out var e) ? (e.GetString() ?? text) : text;
            throw new InvalidOperationException(err);
        }
        return root.TryGetProperty("data", out var data) ? data.Clone() : default;
    }

    private static async Task<JsonElement> PostApiAsync(string path, object? payload = null)
    {
        string json = payload == null ? "{}" : JsonSerializer.Serialize(payload, SeatConstants.JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(_baseUrl + path, content);
        string text = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (!resp.IsSuccessStatusCode || !(root.TryGetProperty("ok", out var ok) && ok.GetBoolean()))
        {
            string err = root.TryGetProperty("error", out var e) ? (e.GetString() ?? text) : text;
            throw new InvalidOperationException(err);
        }
        return root.TryGetProperty("data", out var data) ? data.Clone() : default;
    }

    private static async Task<int> RunCliCommandAsync(string[] args)
    {
        string cmd = args[0].ToLowerInvariant();
        if (cmd == "selftest" && NativeWts.IsAppContainer())
            throw new InvalidOperationException("Run Start.cmd in your normal Windows desktop. Parent input isolation cannot be measured in AppContainer.");
        if (cmd != "status" && cmd != "probe") await EnsureHostRunningAsync(autoConnect: false);

        switch (cmd)
        {
            case "probe":
            {
                var enabled = NativeWts.IsChildSessionsEnabled();
                var child = NativeWts.GetChildSessionId();
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                Console.WriteLine(JsonSerializer.Serialize(new {
                    appContainer = NativeWts.IsAppContainer(), sessionId = Process.GetCurrentProcess().SessionId,
                    userSid = identity.User?.Value, enabledQueryOk = enabled.Ok, childEnabled = enabled.Enabled,
                    enabledQueryError = enabled.LastError, childQueryOk = child.Ok, childSessionId = child.SessionId,
                    childQueryError = child.LastError, nativeAdditionalSessionCapacity = 1
                }));
                return 0;
            }
            case "status":
                Console.WriteLine(JsonSerializer.Serialize(await GetApiAsync("/status"), new JsonSerializerOptions { WriteIndented = true }));
                return 0;

            case "connect":
            {
                int? w = args.Length >= 3 && int.TryParse(args[1], out int pw) ? pw : null;
                int? h = args.Length >= 3 && int.TryParse(args[2], out int ph) ? ph : null;
                var data = await PostApiAsync("/seat/connect", new { recreateIfNoAgent = true, width = w, height = h });
                Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "show":
                Console.WriteLine(await PostApiAsync("/seat/show"));
                return 0;

            case "hide":
                Console.WriteLine(await PostApiAsync("/seat/hide"));
                return 0;

            case "logoff":
                Console.WriteLine(await PostApiAsync("/seat/logoff"));
                return 0;

            case "gpu":
                Console.WriteLine(JsonSerializer.Serialize(await GetApiAsync("/gpu"), new JsonSerializerOptions { WriteIndented = true }));
                return 0;

            case "screenshot":
            {
                string outFile = args.Length >= 2 ? args[1] : "seat_screenshot.png";
                string engine = args.Length >= 3 ? args[2] : "auto";
                string format = outFile.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || outFile.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? "jpeg" : "png";
                var data = await GetApiAsync($"/screenshot?engine={Uri.EscapeDataString(engine)}&format={format}");
                var shot = data.Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
                string full = Path.GetFullPath(outFile);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllBytesAsync(full, Convert.FromBase64String(shot.ImageBase64));
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    saved = full,
                    shot.Engine,
                    shot.Width,
                    shot.Height,
                    shot.Dpi,
                    shot.CaptureMs,
                    shot.EncodeMs,
                    shot.IsAllBlack,
                    shot.FallbackNote
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "move":
                Console.WriteLine(await PostApiAsync("/mouse/move", new { x = int.Parse(args[1]), y = int.Parse(args[2]) }));
                return 0;

            case "click":
            {
                int x = int.Parse(args[1]);
                int y = int.Parse(args[2]);
                string button = args.Length >= 4 ? args[3] : "left";
                string action = args.Length >= 5 ? args[4] : "click";
                Console.WriteLine(await PostApiAsync("/mouse/click", new { x, y, button, action }));
                return 0;
            }

            case "drag":
                Console.WriteLine(await PostApiAsync("/mouse/drag", new
                {
                    x1 = int.Parse(args[1]),
                    y1 = int.Parse(args[2]),
                    x2 = int.Parse(args[3]),
                    y2 = int.Parse(args[4])
                }));
                return 0;

            case "scroll":
            {
                int dy = int.Parse(args[1]);
                int? x = args.Length >= 4 ? int.Parse(args[2]) : null;
                int? y = args.Length >= 4 ? int.Parse(args[3]) : null;
                Console.WriteLine(await PostApiAsync("/mouse/scroll", new { x, y, deltaY = dy }));
                return 0;
            }

            case "type":
            {
                bool useClip = args.Any(a => a == "--clipboard");
                string text = args[1];
                Console.WriteLine(await PostApiAsync("/keyboard/type", new { text, useClipboard = useClip }));
                return 0;
            }

            case "press":
                Console.WriteLine(await PostApiAsync("/keyboard/press", new { key = args[1] }));
                return 0;

            case "hotkey":
            {
                var keys = args[1].Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                Console.WriteLine(await PostApiAsync("/keyboard/hotkey", new { keys }));
                return 0;
            }

            case "launch":
            {
                string target = args[1];
                string? launchArgs = args.Length >= 3 ? string.Join(" ", args.Skip(2)) : null;
                Console.WriteLine(await PostApiAsync("/app/launch", new { target, args = launchArgs }));
                return 0;
            }

            case "windows":
                Console.WriteLine(JsonSerializer.Serialize(await GetApiAsync("/windows"), new JsonSerializerOptions { WriteIndented = true }));
                return 0;

            case "focus":
                Console.WriteLine(await PostApiAsync("/windows/focus", new { title = args[1] }));
                return 0;

            case "selftest":
                return await RunFullSelfTestAsync();

            default:
                throw new ArgumentException($"未知命令: {cmd}");
        }
    }

    private static async Task<int> RunFullSelfTestAsync()
    {
        Console.WriteLine("=== [1/5] 连接并核验子会话代理 ===");
        var st = await PostApiAsync("/seat/connect", new { recreateIfNoAgent = true });
        Console.WriteLine(JsonSerializer.Serialize(st, new JsonSerializerOptions { WriteIndented = true }));
        if (!st.TryGetProperty("agentOnline", out var online) || !online.GetBoolean())
            throw new InvalidOperationException("子会话代理未能上线");
        using var parentIdentity = System.Security.Principal.WindowsIdentity.GetCurrent();
        int parentSession = Process.GetCurrentProcess().SessionId;
        var agent = st.GetProperty("agent");
        bool sameAccount = agent.GetProperty("userSid").GetString() == parentIdentity.User?.Value;
        bool differentSessions = agent.GetProperty("sessionId").GetInt32() != parentSession &&
            st.GetProperty("hostSessionId").GetInt32() == parentSession;
        if (!sameAccount || !differentSessions) throw new InvalidOperationException("Same-account/different-session identity check failed.");

        Console.WriteLine("\n=== [2/5] 检测子桌面 GPU 与 DXGI 渲染能力 ===");
        var gpu = await GetApiAsync("/gpu");
        Console.WriteLine(JsonSerializer.Serialize(gpu, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine("\n=== [3/5] 切换后台隐藏模式 + 打开动态自检窗，校验截图不断帧 ===");
        await PostApiAsync("/seat/hide");
        var testWin = await PostApiAsync("/selftest/open");
        int btnX = testWin.GetProperty("buttonX").GetInt32();
        int btnY = testWin.GetProperty("buttonY").GetInt32();
        int inputX = testWin.GetProperty("inputX").GetInt32();
        int inputY = testWin.GetProperty("inputY").GetInt32();

        await Task.Delay(600);
        var shot1Data = await GetApiAsync("/screenshot?engine=auto&format=png");
        var shot1 = shot1Data.Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
        string hash1 = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(shot1.ImageBase64)));

        await Task.Delay(2500);
        var shot2Data = await GetApiAsync("/screenshot?engine=auto&format=png");
        var shot2 = shot2Data.Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
        string hash2 = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(shot2.ImageBase64)));

        // 同时顺便测试 GDI 与 DXGI 各自结果
        object gdiResult;
        try
        {
            var g = (await GetApiAsync("/screenshot?engine=gdi&format=png")).Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
            gdiResult = new { ok = true, g.Width, g.Height, g.CaptureMs, g.EncodeMs, g.IsAllBlack };
        }
        catch (Exception ex) { gdiResult = new { ok = false, error = ex.Message }; }

        object dxgiResult;
        try
        {
            var d = (await GetApiAsync("/screenshot?engine=dxgi&format=png")).Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
            dxgiResult = new { ok = true, d.Width, d.Height, d.CaptureMs, d.EncodeMs, d.IsAllBlack };
        }
        catch (Exception ex) { dxgiResult = new { ok = false, error = ex.Message }; }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            backgroundOffscreenCapture = new
            {
                engine = shot1.Engine,
                width = shot1.Width,
                height = shot1.Height,
                frame1NotBlack = !shot1.IsAllBlack,
                frame2NotBlack = !shot2.IsAllBlack,
                framesUpdatedWhileHidden = hash1 != hash2,
                frame1CaptureMs = shot1.CaptureMs,
                frame2CaptureMs = shot2.CaptureMs,
                shot1.FallbackNote
            },
            gdiResult,
            dxgiResult
        }, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine("\n=== [4/5] 鼠标点击与中英文打字隔离实测（同时监测主桌面） ===");
        bool parentCursorBeforeReadable = NativeInput.GetCursorPos(out var parentCursorBefore);
        IntPtr parentFgBefore = NativeInput.GetForegroundWindow();

        await PostApiAsync("/mouse/click", new { x = btnX, y = btnY, button = "left", action = "click" });
        await Task.Delay(120);
        await PostApiAsync("/mouse/click", new { x = btnX, y = btnY, button = "left", action = "click" });
        await Task.Delay(120);
        await PostApiAsync("/mouse/click", new { x = inputX, y = inputY, button = "left", action = "click" });
        await Task.Delay(120);
        const string expectedText = "AI独立桌面测试 OK 123";
        await PostApiAsync("/keyboard/type", new { text = expectedText });
        await Task.Delay(250);

        bool parentCursorAfterReadable = NativeInput.GetCursorPos(out var parentCursorAfter);
        IntPtr parentFgAfter = NativeInput.GetForegroundWindow();

        var verify = await PostApiAsync("/selftest/read");
        // 保存最终带文字的截图留证
        var shotFinalData = await GetApiAsync("/screenshot?engine=auto&format=png");
        var shotFinal = shotFinalData.Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
        string proofPath = Path.Combine(AppContext.BaseDirectory, "selftest_" + new Uri(_baseUrl).Port + ".png");
        await File.WriteAllBytesAsync(proofPath, Convert.FromBase64String(shotFinal.ImageBase64));

        await PostApiAsync("/selftest/close");

        bool clicksOk = verify.GetProperty("clicks").GetInt32() == 2;
        bool textOk = verify.GetProperty("inputText").GetString() == expectedText;
        bool parentCursorUnchanged = parentCursorBefore.X == parentCursorAfter.X && parentCursorBefore.Y == parentCursorAfter.Y;
        bool parentFgUnchanged = parentFgBefore == parentFgAfter;

        Console.WriteLine("\n=== [5/5] 验收汇总 ===");
        bool parentObservationValid = parentCursorBeforeReadable && parentCursorAfterReadable && parentFgBefore != IntPtr.Zero && parentFgAfter != IntPtr.Zero;
        bool allPassed = !shot1.IsAllBlack && !shot2.IsAllBlack && !shotFinal.IsAllBlack && hash1 != hash2 &&
            clicksOk && textOk && parentObservationValid && parentCursorUnchanged && parentFgUnchanged && sameAccount && differentSessions;
        var report = new
        {
            allPassed,
            sameAccount,
            differentSessions,
            parentObservationValid,
            parentSession,
            hostSessionId = st.GetProperty("hostSessionId").GetInt32(),
            childSessionId = agent.GetProperty("sessionId").GetInt32(),
            hostUserSid = parentIdentity.User?.Value,
            childUserSid = agent.GetProperty("userSid").GetString(),
            clicksReceived = verify.GetProperty("clicks").GetInt32(),
            expectedClicks = 2,
            inputTextReceived = verify.GetProperty("inputText").GetString(),
            expectedText,
            parentCursorBefore = new { parentCursorBefore.X, parentCursorBefore.Y },
            parentCursorAfter = new { parentCursorAfter.X, parentCursorAfter.Y },
            parentCursorUnchanged,
            parentForegroundWindowUnchanged = parentFgUnchanged,
            proofScreenshot = proofPath
        };
        string reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "selftest_" + new Uri(_baseUrl).Port + ".json"), reportJson);
        Console.WriteLine(reportJson);

        return allPassed ? 0 : 1;
    }

    // ==================== 标准 MCP Server (JSON-RPC 2.0 over stdio) ====================

    private static async Task<int> RunMcpServerAsync()
    {
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? msg;
            try { msg = JsonNode.Parse(line); }
            catch { continue; }
            if (msg == null) continue;

            var idNode = msg["id"];
            string? method = msg["method"]?.GetValue<string>();
            if (method == null) continue;

            // Notification (no id) -> no response
            if (idNode == null) continue;

            JsonObject response;
            try
            {
                JsonNode result = method switch
                {
                    "initialize" => new JsonObject
                    {
                        ["protocolVersion"] = "2024-11-05",
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "ai-desktop-seat", ["version"] = "1.0.0" }
                    },
                    "ping" => new JsonObject(),
                    "tools/list" => BuildMcpToolsList(),
                    "tools/call" => await ExecuteMcpToolAsync(msg["params"]?.AsObject()),
                    _ => throw new InvalidOperationException($"Unsupported method: {method}")
                };

                response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = idNode.DeepClone(),
                    ["result"] = result
                };
            }
            catch (Exception ex)
            {
                response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = idNode.DeepClone(),
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32000,
                        ["message"] = ex.Message
                    }
                };
            }

            await writer.WriteLineAsync(response.ToJsonString());
        }
        return 0;
    }

    private static JsonObject BuildMcpToolsList()
    {
        var tools = new JsonArray
        {
            ToolDef("seat_status", "查看 AI 独立桌面状态（主会话 ID、子会话 ID、分辨率、代理是否在线）。", new JsonObject(), readOnly: true),
            ToolDef("seat_connect", "启动或连接 AI 独立桌面（若尚未打开会自动在后台拉起并完成免密登录）。", new JsonObject
            {
                ["width"] = Prop("integer", "可选：独立桌面宽度像素，默认 1280"),
                ["height"] = Prop("integer", "可选：独立桌面高度像素，默认 800")
            }, readOnly: false),
            ToolDef("seat_show_window", "将 AI 独立桌面画中画窗口显示到主屏幕上供用户查看或接管。", new JsonObject(), readOnly: false),
            ToolDef("seat_hide_window", "将 AI 独立桌面隐藏到屏幕外后台继续满帧运行，不占主屏幕也不抢焦点。", new JsonObject(), readOnly: false),
            ToolDef("seat_gpu_info", "查询独立桌面内可用的 GPU 硬件与 DXGI 渲染能力。", new JsonObject(), readOnly: true),
            ToolDef("seat_screenshot", "截取 AI 独立桌面当前画面，直接返回图片和精确像素尺寸（坐标与鼠标 1:1 对齐）。", new JsonObject
            {
                ["engine"] = Prop("string", "可选：auto（默认）、gdi、dxgi"),
                ["format"] = Prop("string", "可选：png（默认）或 jpeg")
            }, readOnly: true),
            ToolDef("seat_click", "在 AI 独立桌面指定像素坐标点击鼠标，完全不影响主桌面鼠标。", new JsonObject
            {
                ["x"] = Prop("integer", "横坐标（像素）"),
                ["y"] = Prop("integer", "纵坐标（像素）"),
                ["button"] = Prop("string", "left（默认）、right、middle"),
                ["action"] = Prop("string", "click（默认）、double、down、up")
            }, ["x", "y"], readOnly: false),
            ToolDef("seat_move", "移动 AI 独立桌面里的鼠标光标到指定坐标。", new JsonObject
            {
                ["x"] = Prop("integer", "横坐标（像素）"),
                ["y"] = Prop("integer", "纵坐标（像素）")
            }, ["x", "y"], readOnly: false),
            ToolDef("seat_drag", "在 AI 独立桌面内从起点拖拽鼠标到终点。", new JsonObject
            {
                ["x1"] = Prop("integer", "起点 X"),
                ["y1"] = Prop("integer", "起点 Y"),
                ["x2"] = Prop("integer", "终点 X"),
                ["y2"] = Prop("integer", "终点 Y"),
                ["button"] = Prop("string", "left（默认）或 right")
            }, ["x1", "y1", "x2", "y2"], readOnly: false),
            ToolDef("seat_scroll", "在 AI 独立桌面内滚动鼠标滚轮。", new JsonObject
            {
                ["deltaY"] = Prop("integer", "垂直滚动量（正数向上，负数向下，例如 -360）"),
                ["x"] = Prop("integer", "可选：滚动前移动到的 X 坐标"),
                ["y"] = Prop("integer", "可选：滚动前移动到的 Y 坐标")
            }, ["deltaY"], readOnly: false),
            ToolDef("seat_type", "在 AI 独立桌面当前输入框里输入中文或英文文本，不干扰主桌面键盘。", new JsonObject
            {
                ["text"] = Prop("string", "要输入的文本（支持中英文）"),
                ["useClipboard"] = Prop("boolean", "可选：true 表示通过子桌面独立剪贴板粘贴（适合超长文本）")
            }, ["text"], readOnly: false),
            ToolDef("seat_press_key", "在 AI 独立桌面按下单个功能键或字母键（如 enter、esc、tab、backspace、f5、up、down）。", new JsonObject
            {
                ["key"] = Prop("string", "按键名称")
            }, ["key"], readOnly: false),
            ToolDef("seat_hotkey", "在 AI 独立桌面按下组合快捷键（例如 [\"ctrl\", \"c\"]、[\"alt\", \"f4\"]）。", new JsonObject
            {
                ["keys"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "按键数组，例如 [\"ctrl\", \"l\"]"
                }
            }, ["keys"], readOnly: false),
            ToolDef("seat_sequence", "在 AI 独立桌面内连续执行一组通用操作（点击、移动、拖拽、滚轮、打字、按键、等待），并可选择在最后自动截一张图返回。", new JsonObject
            {
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "按顺序执行的动作数组，每项包含 type（click/move/drag/scroll/press/hotkey/type/wait）及对应参数",
                    ["items"] = new JsonObject { ["type"] = "object" }
                },
                ["screenshotAfter"] = Prop("boolean", "可选：true（默认）表示所有动作执行完后自动返回最新截图")
            }, ["steps"], readOnly: false),
            ToolDef("seat_launch_app", "在 AI 独立桌面内启动指定程序或打开网址。", new JsonObject
            {
                ["target"] = Prop("string", "可执行文件路径、程序名（如 notepad.exe、msedge.exe）或网址"),
                ["args"] = Prop("string", "可选：命令行参数")
            }, ["target"], readOnly: false),
            ToolDef("seat_list_windows", "列出 AI 独立桌面当前所有可见窗口及坐标大小。", new JsonObject(), readOnly: true),
            ToolDef("seat_focus_window", "将 AI 独立桌面内的指定窗口切到前台。", new JsonObject
            {
                ["title"] = Prop("string", "窗口标题或进程名关键字"),
                ["hwnd"] = Prop("integer", "可选：窗口句柄")
            }, readOnly: false)
        };
        return new JsonObject { ["tools"] = tools };
    }

    private static JsonObject ToolDef(string name, string desc, JsonObject props, string[]? required = null, bool readOnly = false)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props
        };
        if (required != null && required.Length > 0)
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add(r);
            schema["required"] = reqArr;
        }
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = desc,
            ["inputSchema"] = schema,
            ["annotations"] = new JsonObject
            {
                ["title"] = name,
                ["readOnlyHint"] = readOnly,
                ["destructiveHint"] = false,
                ["idempotentHint"] = readOnly,
                ["openWorldHint"] = false
            }
        };
    }

    private static JsonObject Prop(string type, string desc) => new()
    {
        ["type"] = type,
        ["description"] = desc
    };

    private static async Task<JsonNode> ExecuteMcpToolAsync(JsonObject? callParams)
    {
        string name = callParams?["name"]?.GetValue<string>() ?? throw new ArgumentException("Missing tool name");
        var args = callParams?["arguments"]?.AsObject() ?? new JsonObject();

        try
        {
            await EnsureHostRunningAsync(autoConnect: name != "seat_status");

            if (name == "seat_sequence")
            {
                var steps = args["steps"]?.AsArray() ?? throw new ArgumentException("Missing steps array");
                bool screenshotAfter = args["screenshotAfter"]?.GetValue<bool>() ?? true;
                int executed = 0;
                foreach (var node in steps)
                {
                    var step = node?.AsObject();
                    if (step == null) continue;
                    string type = (step["type"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                    var el = JsonSerializer.Deserialize<JsonElement>(step.ToJsonString());
                    switch (type)
                    {
                        case "click":
                            await PostApiAsync("/mouse/click", el);
                            break;
                        case "move":
                            await PostApiAsync("/mouse/move", el);
                            break;
                        case "drag":
                            await PostApiAsync("/mouse/drag", el);
                            break;
                        case "scroll":
                            await PostApiAsync("/mouse/scroll", el);
                            break;
                        case "type":
                            await PostApiAsync("/keyboard/type", el);
                            break;
                        case "press":
                            await PostApiAsync("/keyboard/press", el);
                            break;
                        case "hotkey":
                            await PostApiAsync("/keyboard/hotkey", el);
                            break;
                        case "wait":
                        case "sleep":
                        {
                            int ms = Math.Clamp(step["ms"]?.GetValue<int>() ?? 300, 10, 10000);
                            await Task.Delay(ms);
                            break;
                        }
                        default:
                            throw new ArgumentException($"Unsupported sequence step type: {type}");
                    }
                    executed++;
                }

                var contentArr = new JsonArray();
                if (screenshotAfter)
                {
                    await Task.Delay(120);
                    var data = await GetApiAsync("/screenshot?engine=auto&format=png");
                    var shot = data.Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["data"] = shot.ImageBase64,
                        ["mimeType"] = shot.MimeType
                    });
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = $"已连续执行 {executed} 个动作并更新截图（{shot.Width}x{shot.Height}，引擎={shot.Engine}）"
                    });
                }
                else
                {
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = $"已连续执行 {executed} 个动作"
                    });
                }
                return new JsonObject { ["content"] = contentArr };
            }

            if (name == "seat_screenshot")
            {
                string engine = args["engine"]?.GetValue<string>() ?? "auto";
                string format = args["format"]?.GetValue<string>() ?? "png";
                var data = await GetApiAsync($"/screenshot?engine={Uri.EscapeDataString(engine)}&format={Uri.EscapeDataString(format)}");
                var shot = data.Deserialize<ScreenshotResult>(SeatConstants.JsonOptions)!;
                return new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = shot.ImageBase64,
                            ["mimeType"] = shot.MimeType
                        },
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = $"独立桌面截图成功：{shot.Width}x{shot.Height}（DPI {shot.Dpi}），引擎={shot.Engine}，耗时={shot.CaptureMs}+{shot.EncodeMs}ms"
                                + (string.IsNullOrEmpty(shot.FallbackNote) ? "" : $"（{shot.FallbackNote}）")
                        }
                    }
                };
            }

            JsonElement result = name switch
            {
                "seat_status" => await GetApiAsync("/status"),
                "seat_connect" => await PostApiAsync("/seat/connect", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_show_window" => await PostApiAsync("/seat/show"),
                "seat_hide_window" => await PostApiAsync("/seat/hide"),
                "seat_gpu_info" => await GetApiAsync("/gpu"),
                "seat_click" => await PostApiAsync("/mouse/click", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_move" => await PostApiAsync("/mouse/move", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_drag" => await PostApiAsync("/mouse/drag", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_scroll" => await PostApiAsync("/mouse/scroll", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_type" => await PostApiAsync("/keyboard/type", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_press_key" => await PostApiAsync("/keyboard/press", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_hotkey" => await PostApiAsync("/keyboard/hotkey", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_launch_app" => await PostApiAsync("/app/launch", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                "seat_list_windows" => await GetApiAsync("/windows"),
                "seat_focus_window" => await PostApiAsync("/windows/focus", JsonSerializer.Deserialize<JsonElement>(args.ToJsonString())),
                _ => throw new ArgumentException($"Unknown tool: {name}")
            };

            return new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true })
                    }
                }
            };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["isError"] = true,
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = "执行失败：" + ex.Message
                    }
                }
            };
        }
    }
}
