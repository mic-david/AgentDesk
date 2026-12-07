using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentDesk.Broker;
using AgentDesk.Core;
using Microsoft.Extensions.FileProviders;

string? Option(string key,string env)
{
    var i=Array.IndexOf(args,key);
    if (i<0) return Environment.GetEnvironmentVariable(env);
    return i+1<args.Length ? args[i+1] : throw new ArgumentException($"Missing {key} value.");
}
var port=int.Parse(Option("--port","AGENTDESK_PORT") ?? "17900");
if (port is <=0 or >65535) throw new ArgumentOutOfRangeException(nameof(port));
var dir=Path.GetFullPath(Option("--state","AGENTDESK_STATE_DIR") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AgentDesk","broker"));
var seatsPath=Option("--seats","AGENTDESK_SEATS_FILE");
var configs=seatsPath==null ? Array.Empty<SeatConfig>() :
    JsonSerializer.Deserialize<SeatConfig[]>(File.ReadAllBytes(seatsPath),DeskJson.Options) ?? throw new InvalidDataException("Invalid seats file.");
if(configs.Length>SeatAddress.MaxSeats || configs.Any(s=>!Regex.IsMatch(s.Id,@"\A[a-zA-Z0-9-]{1,32}\z") ||
    !Uri.TryCreate(s.Url,UriKind.Absolute,out var u) || u.Scheme!="http" || u.Host!="127.0.0.1" ||
    u.AbsolutePath!="/" || u.UserInfo!="" || u.Fragment!="" || u.Query!="" || u.Port==port) ||
    configs.Select(c=>new Uri(c.Url).Port).Distinct().Count()!=configs.Length)
    throw new InvalidDataException("Configure up to 16 named loopback controllers.");
var webRoot=Path.GetFullPath(Option("--wwwroot","AGENTDESK_WWWROOT") ?? Path.Combine(AppContext.BaseDirectory,"wwwroot"));
var builder=WebApplication.CreateBuilder(new WebApplicationOptions {Args=[],ContentRootPath=AppContext.BaseDirectory});
if(Environment.GetEnvironmentVariable("AGENTDESK_LOG_FILE") is string backgroundLog && !string.IsNullOrWhiteSpace(backgroundLog))
{
    var log=new BackgroundLog(Path.GetFullPath(backgroundLog));
    builder.Logging.ClearProviders();builder.Logging.AddProvider(log);
    AppDomain.CurrentDomain.UnhandledException+=(_,e)=>log.Write("Unhandled startup/service error: "+e.ExceptionObject);
}
builder.WebHost.ConfigureKestrel(o=>{o.AddServerHeader=false; o.Limits.MaxRequestBodySize=96*1024; o.Listen(IPAddress.Loopback,port);});
var app=builder.Build();
var ttl=int.Parse(Option("--heartbeat-seconds","AGENTDESK_HEARTBEAT_SECONDS") ?? "45");
if (ttl is <15 or >3600) throw new ArgumentException("Heartbeat timeout must be 15–3600 seconds.");
ControllerClaims controllerClaims;
try { controllerClaims=new ControllerClaims(configs); }
catch (DeskException ex) when (ex.Code=="controller_in_use")
{
    // An overlapping broker is an expected startup refusal, not a process crash.
    Console.Error.WriteLine(ex.Message);
    await app.DisposeAsync();
    Environment.ExitCode=2;
    return;
}
using var controllerClaimsLifetime=controllerClaims;
var bootstrapFile=Path.GetFullPath(Option("--bootstrap-file","AGENTDESK_BOOTSTRAP_FILE") ?? Path.Combine(dir,"bootstrap.token"));
var bootstrap=new Bootstrap(bootstrapFile);
var agentIntegration=new AgentIntegration(Option("--mcp-executable","AGENTDESK_MCP_EXECUTABLE") ??
    Path.Combine(AppContext.BaseDirectory,"..","mcp-v06","AgentDesk.Mcp.exe"),bootstrapFile,port);
var script=Option("--provision-script","AGENTDESK_PROVISION_SCRIPT") ?? FindProvisioner();
int nativeVersion=script!=null && Path.GetExtension(script).Equals(".exe",StringComparison.OrdinalIgnoreCase) &&
    File.Exists(script) ? FileVersionInfo.GetVersionInfo(script).FileMajorPart : 0;
bool extendedNative=nativeVersion>=5;
bool allLegacyPeersAllowed=seatsPath==null || Enumerable.Range(1,4).All(i=>configs.Any(s=>Pool.IsCanonical(s,out int n) && n==i));
bool noProvision=args.Contains("--no-provision") || Environment.GetEnvironmentVariable("AGENTDESK_NO_PROVISION")=="1";
bool interactive=OperatingSystem.IsWindows() && Environment.UserInteractive && Process.GetCurrentProcess().SessionId!=0 && !IsAppContainer();
var controllerBackend=new ControllerBackend(Path.Combine(dir,"receipts"));
var experimentalGate=new ExperimentalGate();
using var pool=new Pool(dir,configs,controllerBackend,TimeSpan.FromSeconds(ttl),
    provisionUnavailable:s=>StartupUnavailable(s,true),managedCapacity:seatsPath==null,
    claimControllers:additions=>
    {
        if(additions.Any(s=>new Uri(s.Url).Port==port)) throw new DeskException(409,"port_conflict","新工位控制端口与监控服务端口冲突。");
        controllerClaims.Ensure(additions);
    },supportsInitialSize:s=>extendedNative && StartupUnavailable(s,true)==null,taskWakeUnavailable:TaskWakeUnavailable,
    capacityAllocationGate:experimentalGate.AllocationGateReason,capacityHostCompatibility:experimentalGate.Snapshot);
var uiSessions=new ConcurrentDictionary<string,byte>();
var ok=Results.Json(new{ok=true});
bool CanonicalHost(HostString host) => (host.Host=="127.0.0.1" || host.Host.Equals("localhost",StringComparison.OrdinalIgnoreCase)) && host.Port==port;
bool ValidUi(HttpContext c) => uiSessions.ContainsKey(c.Request.Headers["X-AgentDesk-UI"].ToString());
string Owner(HttpContext c) => c.Request.Headers["X-AgentDesk-UI"].ToString();
string Token(HttpContext c)
{
    var a=c.Request.Headers.Authorization.ToString();
    return a.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase) ? a[7..] : "";
}
app.Use(async (c,next)=>
{
    var req=c.Request;
    var path=req.Path;
    var headers=c.Response.Headers;
    headers["Cache-Control"]="no-store";
    headers["X-Content-Type-Options"]="nosniff";
    headers["X-Frame-Options"]="DENY";
    headers["Referrer-Policy"]="no-referrer";
    headers["Content-Security-Policy"]="default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' blob:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    try
    {
        if (!CanonicalHost(req.Host)) throw new DeskException(403,"host","Expected a loopback broker Host.");
        var origin=req.Headers.Origin.ToString();
        string fetchSite=req.Headers["Sec-Fetch-Site"].ToString();
        if ((origin.Length>0 && origin!=$"http://{req.Host}") || fetchSite is "cross-site" or "same-site")
            throw new DeskException(403,"origin","Cross-origin access is disabled.");
        if (path.StartsWithSegments("/api/tasks") && (origin.Length>0 || fetchSite.Length>0))
            throw new DeskException(403,"origin","Use an Agent client for this route.");
        if ((path.StartsWithSegments("/api/ui") || path=="/api/state") && path!="/api/ui/session" && path!="/api/ui/launch" && !ValidUi(c))
            throw new DeskException(403,"ui_token","请重新打开监控台以获得控制凭证。");
        if (req.Method=="POST" && !req.HasJsonContentType()) throw new DeskException(415,"content_type","Expected application/json.");
        await next();
    }
    catch(Exception ex) when (!c.Response.HasStarted)
    {
        var e=ex as DeskException;
        c.Response.StatusCode=e?.Status ?? (ex is JsonException or BadHttpRequestException or FormatException or ArgumentException ? 400 : 503);
        await c.Response.WriteAsJsonAsync(new {error=ex.Message,code=e?.Code ?? (c.Response.StatusCode==400?"invalid_request":"unavailable")});
    }
});
if (Directory.Exists(webRoot))
{
    var files=new PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions {FileProvider=files});
    app.UseStaticFiles(new StaticFileOptions {FileProvider=files});
}
app.MapPost("/api/ui/launch",(HttpContext c)=>{ bootstrap.Check(Token(c)); return Results.Json(new{ticket=bootstrap.Ticket()}); });
app.MapPost("/api/ui/session",(Delegate)(async(HttpContext c)=>
{
    bootstrap.Exchange(Text(await Body(c),"ticket"));
    var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    uiSessions[token]=0;
    return Results.Json(new{uiToken=token});
}));
app.MapGet("/api/state",(HttpContext c)=>pool.Snapshot(Owner(c)));
app.MapGet("/api/ui/agent-integration",()=>Results.Json(agentIntegration.Export()));
app.MapGet("/api/ui/compatibility",()=>Results.Json(experimentalGate.ExportDetails(pool.CurrentMaxSeats())));
app.MapPost("/api/ui/compatibility/selftest",async(HttpContext c)=>
{
    var b=await Body(c);
    string? scope=b.TryGetProperty("scope",out var sc) && sc.ValueKind==JsonValueKind.String ? sc.GetString() : null;
    if (!OperatingSystem.IsWindows()) throw new DeskException(409,"unsupported","仅支持在 Windows 主机运行本机自测。");
    using var identity=WindowsIdentity.GetCurrent();
    string sid=identity.User?.Value ?? throw new DeskException(500,"missing_sid","无法读取当前账号身份。");
    int parentSession=Process.GetCurrentProcess().SessionId;
    ISeatBackend adapter=controllerBackend;
    if (adapter is not IAgentWakeBackend readiness) throw new DeskException(409,"readiness_unavailable","当前控制器无法提供桌面就绪核验。");
    var result=await experimentalGate.RunSelfTestAsync(pool,readiness.VerifyReadyAsync,parentSession,sid,scope);
    return Results.Json(result);
});
app.MapPost("/api/ui/compatibility/open-setup",(HttpContext c)=>
{
    experimentalGate.OpenSetupWindow();
    return ok;
});
app.MapGet("/api/health",()=>Results.Json(new{ok=true,service="AgentDesk",version=9,capabilities=new[]{"nativeLogin","operatorStartup","dynamicCapacity","initialResolution","taskWake","cleanupReport","retainedSystemWindows","experimentalSelfTest"}}));
app.MapPost("/api/tasks/acquire",(Delegate)(async (HttpContext c)=>
{
    bootstrap.Check(Token(c));
    return pool.Acquire(await c.Request.ReadFromJsonAsync<AcquireRequest>() ?? throw new JsonException("Missing acquire body."));
}));
app.MapGet("/api/tasks/{id}",(HttpContext c,string id)=>pool.Status(id,Token(c)));
app.MapPost("/api/tasks/{id}/actions",async(HttpContext c,string id)=>
{
    var b=await Body(c);
    return await pool.AgentActionAsync(id,Token(c),Gen(b),Text(b,"action"),Args(b),Num(b,"displayGeneration"));
});
app.MapPost("/api/tasks/{id}/{verb}",async(HttpContext c,string id,string verb)=>
{
    var b=await Body(c); var token=Token(c);
    switch(verb)
    {
        case "complete": case "cancel": await pool.AgentFinishAsync(id,token,Gen(b),verb=="complete"); break;
        case "heartbeat":await pool.HeartbeatAsync(id,token,Gen(b)); break;
        case "retry-startup": return Results.Json(pool.RetryStartup(id,token,Gen(b),Flag(b,"requestUnlock") ?? false));
        case "disconnect":await pool.DisconnectAsync(id,token,Gen(b)); break;
        case "waiting": await pool.SetWaitingAsync(id,token,Gen(b),Flag(b,"waiting") ?? throw new JsonException("Missing waiting.")); break;
        case "checkpoint": await pool.ConfirmCheckpointAsync(id,token,Gen(b),Text(b,"requestId"),Text(b,"checkpointRef")); break;
        default:return Results.NotFound();
    }
    return Results.Json(pool.Status(id,token));
});
app.MapPost("/api/ui/tasks/{id}/{command}",async(HttpContext c,string id,string command)=>
{
    await pool.ControlTaskAsync(id,Gen(await Body(c)),command); return ok;
});
app.MapPost("/api/ui/queue/{id}/{command}",(string id,string command)=>{pool.MoveQueue(id,command); return ok;});
app.MapPost("/api/ui/preempt",(Delegate)(async(HttpContext c)=>
{
    var b=await Body(c);
    await pool.PreemptAsync(Text(b,"incomingTaskId"),Text(b,"seatId"),Expected(b),Gen(b),Text(b,"mode"));
    return ok;
}));
app.MapPost("/api/ui/settings",(Delegate)(async(HttpContext c)=>
{
    var b=await Body(c);
    await pool.SettingsAsync(b.TryGetProperty("maxSeats",out _)?Int(b,"maxSeats"):null,Flag(b,"allocationPaused"),Flag(b,"panic"));
    return ok;
}));
app.MapPost("/api/ui/seats/{id}/{command}",async(HttpContext c,string id,string command)=>
{
    var b=await Body(c); string? expected=Expected(b); var gen=Gen(b);
    switch(command)
    {
        case "takeover": case "return": await pool.TakeoverAsync(id,expected,gen,Owner(c),command=="takeover"); break;
        case "remediate": case "finish-remediation": await pool.RemediateAsync(id,expected,gen,Owner(c),command=="remediate"); break;
        case "resolution": await pool.ResizeAsync(id,expected,gen,Int(b,"width"),Int(b,"height")); break;
        case "settings": pool.SeatSettings(id,expected,gen,Flag(b,"showCursor"),Flag(b,"protectedPreview"),Owner(c),
            b.TryGetProperty("initialWidth",out _)?Int(b,"initialWidth"):null,b.TryGetProperty("initialHeight",out _)?Int(b,"initialHeight"):null,Flag(b,"enableFrameBufferRedirection")); break;
        case "input": return Results.Json(await pool.ManualInputAsync(id,expected,gen,Owner(c),Text(b,"action"),Args(b),Num(b,"displayGeneration")));
        case "retry-cleanup": await pool.RetryCleanAsync(id,expected,gen); break;
        case "shutdown":
            if(Flag(b,"confirm")!=true || !b.TryGetProperty("shutdownTarget",out var target) || target.ValueKind!=JsonValueKind.Object)
                throw new JsonException("Closing a workstation requires explicit confirmation and its current target.");
            await pool.ShutdownAsync(id,expected,gen,new ShutdownTarget(Text(target,"identityTag"),Text(target,"controllerInstance"),
                Int(target,"controllerPid"),Int(target,"sessionId"),Int(target,"agentPid"),Text(target,"agentStartUtcTicks")));
            break;
        case "cleanup-report":
            if (string.IsNullOrWhiteSpace(expected)) throw new JsonException("A task ID is required for a cleanup report.");
            return Results.Json(await pool.CleanupReportAsync(id,expected,gen));
        case "login": case "login-return": await pool.NativeLoginAsync(id,expected,gen,Owner(c),command=="login"); break;
        case "provision":case "start-login":await pool.RequestStartLoginAsync(id,expected,gen,Owner(c)); break;
        default:return Results.NotFound();
    }
    return ok;
});
app.MapGet("/api/ui/seats/{id}/frame",async(HttpContext c,string id)=>
{
    string? expected=c.Request.Query["expectedTaskId"].FirstOrDefault();
    if (string.IsNullOrEmpty(expected)) expected=null;
    long? gen=c.Request.Query.TryGetValue("leaseGeneration",out var value)?long.Parse(value.ToString()):null;
    var (data,g,x,y)=await pool.FrameAsync(id,expected,gen);
    c.Response.Headers["X-Display-Generation"]=g.ToString();
    c.Response.Headers["X-Capture-Width"]=data.GetProperty("width").GetInt32().ToString();
    c.Response.Headers["X-Capture-Height"]=data.GetProperty("height").GetInt32().ToString();
    if (x.HasValue && y.HasValue) { c.Response.Headers["X-Cursor-X"]=x.ToString(); c.Response.Headers["X-Cursor-Y"]=y.ToString(); }
    var mime=data.GetProperty("mimeType").GetString();
    if (mime is not ("image/png" or "image/jpeg")) throw new InvalidDataException("Invalid screenshot MIME type.");
    return Results.Bytes(Convert.FromBase64String(data.GetProperty("imageBase64").GetString()!),mime);
});
await pool.RefreshAsync();
await app.StartAsync();
var stopping=app.Lifetime.ApplicationStopping;
Task? provisioning=null;
try
{
    while(!stopping.IsCancellationRequested)
    {
        await Task.Delay(2000,stopping);
        await pool.ExpireHeartbeatsAsync();
        await pool.RefreshAsync();
        if (provisioning?.IsCompleted==true) { await provisioning; provisioning=null; }
        if (provisioning==null && pool.BeginProvisionWork() is { } work)
            provisioning=ProvisionAsync(pool.GetConfig(work.Id),work.Context);
    }
}
catch(OperationCanceledException) when(stopping.IsCancellationRequested) {}
finally { if(provisioning!=null) await provisioning; await app.StopAsync(); }

string? StartupUnavailable(SeatConfig seat,bool operatorRequested)
{
    if (noProvision) return "此服务已禁用工位启动。请从允许启动桌面的 AgentDesk 实例打开监控台。";
    if (!Pool.IsCanonical(seat,out int slot))
        return "此工位使用自定义控制器，请先启动该控制器。";
    if (!interactive) return "请从同一 Windows 帐户的交互桌面启动 AgentDesk，以打开原生登录窗口。";
    if (script==null || !File.Exists(script)) return "未找到 AgentDesk 工位启动程序，请检查安装目录。";
    if(slot>4 && !extendedNative) return "第 5–16 个工位需要 v05 或更高版本的原生启动程序。";
    if(!extendedNative && !allLegacyPeersAllowed) return "此白名单需要支持限定对端范围的 v05 原生启动程序。";
    if (operatorRequested && !Path.GetExtension(script).Equals(".exe",StringComparison.OrdinalIgnoreCase))
        return "手动恢复需要安装 AgentDesk 的原生工位启动程序。";
    return null;
}
string? TaskWakeUnavailable(SeatConfig seat) =>
    StartupUnavailable(seat,false) ?? TaskWakeCommand.Unavailable(nativeVersion,script,dir);

async Task ProvisionAsync(SeatConfig seat,ProvisionContext context)
{
    if (context.WakeAttemptId is string attempt)
    {
        try
        {
            using var active=CancellationTokenSource.CreateLinkedTokenSource(stopping,pool.GetWakeCancellation(seat.Id,attempt));
            await TaskWakeCommand.ExecuteAsync(context,active.Token,()=>TaskWakeUnavailable(seat),
                token=>RunHelperAsync(seat,context,token),
                (error,receipt,token)=>pool.FinishWakeAsync(seat.Id,context,error,token,receipt));
        }
        finally { pool.ReleaseWakeWorker(attempt); }
        return;
    }

    string? error=null;
    try
    {
        if(!context.OperatorRequested) throw new InvalidOperationException("Missing task or operator startup reservation.");
        if (StartupUnavailable(seat,true) is string blocked) throw new InvalidOperationException(blocked);
        await RunHelperAsync(seat,context,stopping);
    }
    catch(Exception ex) {error=ex.Message; experimentalGate.RecordStartupFailure(seat.Id,error);}
    if (stopping.IsCancellationRequested) return;
    await pool.VerifyProvisionedSeatAsync(seat.Id);
    await pool.FinishProvisionAsync(seat.Id,error);
}
async Task<WakeReceipt?> RunHelperAsync(SeatConfig seat,ProvisionContext context,CancellationToken cancellation)
{
    string file=script!;
    bool native=Path.GetExtension(file).Equals(".exe",StringComparison.OrdinalIgnoreCase);
    var start=new ProcessStartInfo(native?Path.GetFullPath(file):"pwsh.exe"){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
        RedirectStandardError=true,RedirectStandardOutput=true,StandardErrorEncoding=System.Text.Encoding.UTF8,StandardOutputEncoding=System.Text.Encoding.UTF8};
    if(!SeatAddress.TryNumber(seat.Id,out var slot)) throw new InvalidOperationException("无效的工位编号。");
    var number=slot.ToString(System.Globalization.CultureInfo.InvariantCulture);
    foreach (var arg in native?new[]{"--ensure-seat",number}:new[]{"-NoProfile","-File",Path.GetFullPath(file),"-SeatNumber",number}) start.ArgumentList.Add(arg);
    if(extendedNative)
    {
        start.ArgumentList.Add("--controller-port"); start.ArgumentList.Add(SeatAddress.Port(slot).ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--peer-seats"); start.ArgumentList.Add(string.Join(",",pool.PeerNumbers()));
        start.ArgumentList.Add("--initial-width"); start.ArgumentList.Add(context.InitialWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--initial-height"); start.ArgumentList.Add(context.InitialHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if(context.EnableFrameBufferRedirection) start.ArgumentList.Add("--enable-frame-buffer-redirection");
    }
    else if(context.InitialWidth!=1280 || context.InitialHeight!=800 || context.EnableFrameBufferRedirection)
        throw new InvalidOperationException("此控制器版本无法应用已保存的工位启动设置。");
    using var pinnedHelper=context.WakeAttemptId!=null
        ? new FileStream(start.FileName,FileMode.Open,FileAccess.Read,FileShare.Read) : null;
    if(context.WakeAttemptId!=null)
        TaskWakeCommand.AddArguments(start,context,FileVersionInfo.GetVersionInfo(start.FileName).FileMajorPart);
    else if(context.OperatorRequested)
    {
        start.ArgumentList.Add("--interactive-recovery");
        if(FileVersionInfo.GetVersionInfo(start.FileName).FileMajorPart>=9)
        {
            if(context.OperatorOwner is not {Length:64} owner || context.OperatorGeneration is not >0)
                throw new InvalidOperationException("operator_attempt_expired: 工位接管预约缺少代际凭据。");
            foreach(var value in new[]{"--operator-owner-hash",owner,"--operator-generation",context.OperatorGeneration.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--operator-previous-identity",context.PreviousIdentity??""}) start.ArgumentList.Add(value);
        }
        if(context.PreviousSession is int previous)
        {
            start.ArgumentList.Add("--previous-session");
            start.ArgumentList.Add(previous.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var parts=context.PreviousIdentity?.Split('/');
            if(parts is {Length:6} && parts[0]==seat.Id && int.TryParse(parts[3],out int session) && session==previous &&
                int.TryParse(parts[4],out int pid) && pid>0 && long.TryParse(parts[5],out long ticks) && ticks>0 && ticks<=DateTimeOffset.MaxValue.Ticks)
            {
                start.ArgumentList.Add("--previous-agent-pid");
                start.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
                start.ArgumentList.Add("--previous-agent-started");
                start.ArgumentList.Add(new DateTimeOffset(ticks,TimeSpan.Zero).ToString("O",System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }
    cancellation.ThrowIfCancellationRequested();
    using var proc=Process.Start(start) ?? throw new IOException("工位启动脚本未能运行。");
    var result=await ProvisionOutput.CollectAsync(proc,cancellation);
    if (result.ExitCode!=0) throw new InvalidOperationException(RecoveryError(context.WakeAttemptId!=null ? result.StandardError :
        result.StandardError+"\n"+result.StandardOutput,result.ExitCode));
    return context.WakeAttemptId is string attempt
        ? TaskWakeCommand.ReadReceipt(result.StandardOutput,result.StandardOutputTruncated,seat.Id,attempt) : null;
}
static string RecoveryError(string diagnostic,int exitCode)
{
    foreach(string line in diagnostic.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
    {
        int colon=line.IndexOf(':');
        if(colon<0) continue;
        string code=line[..colon];
        if(code is not ("existing_session_needs_reconnect" or "deployment_not_ready" or "interactive_desktop_required" or "seat_identity_mismatch" or "task_wake_expired"))
            continue;
        var detail=new string(line[(colon+1)..].Where(c=>!char.IsControl(c)).Take(384).ToArray()).Trim();
        if(detail.Length!=0) return $"{detail}（{code}）";
    }
    return $"Windows 工位启动未完成（退出码 {exitCode}）。现有桌面已保留，请查看工位的启动状态和日志后重试。";
}
static bool IsAppContainer()
{
    if (!OperatingSystem.IsWindows()) return false;
    using var identity=WindowsIdentity.GetCurrent();
    return !NativeToken.GetTokenInformation(identity.Token,29,out var flag,sizeof(int),out _) || flag!=0;
}
string? FindProvisioner()
{
    foreach (var root in new[]{AppContext.BaseDirectory,Environment.CurrentDirectory})
        for (DirectoryInfo? d=new(root);d!=null;d=d.Parent)
        {
            string newest=Path.Combine(d.FullName,"backend","release-v09","MultiSessionSeatHost.exe");
            if(File.Exists(newest))return newest;
            string latest=Path.Combine(d.FullName,"backend","release-v06","MultiSessionSeatHost.exe");
            if(File.Exists(latest)) return latest;
            string v5=Path.Combine(d.FullName,"backend","release-v05","MultiSessionSeatHost.exe");
            if(File.Exists(v5)) return v5;
            string versioned=Path.Combine(d.FullName,"backend","release-v04","MultiSessionSeatHost.exe");
            if(File.Exists(versioned)) return versioned;
            string exe=Path.Combine(d.FullName,"backend","release","MultiSessionSeatHost.exe");
            if (File.Exists(exe)) return exe;
            string file=Path.Combine(d.FullName,"scripts","backend-start-seat.ps1");
            if (File.Exists(file)) return file;
        }
    return null;
}
static async Task<JsonElement> Body(HttpContext c)
{
    var e=await c.Request.ReadFromJsonAsync<JsonElement>();
    return e.ValueKind==JsonValueKind.Object?e:throw new JsonException("Expected a JSON object.");
}
static string Text(JsonElement b,string key)=>b.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ?
    v.GetString()! : throw new JsonException($"Missing {key}.");
static long? Num(JsonElement b,string key)=>!b.TryGetProperty(key,out var v)?null:
    v.ValueKind==JsonValueKind.Number && v.TryGetInt64(out var n)?n:throw new JsonException($"Invalid {key}.");
static int Int(JsonElement b,string key)=>Num(b,key) is long n && n is >=int.MinValue and <=int.MaxValue ? (int)n : throw new JsonException($"Invalid {key}.");
static bool? Flag(JsonElement b,string key)=>!b.TryGetProperty(key,out var v)?null :
    v.ValueKind is JsonValueKind.True or JsonValueKind.False?v.GetBoolean():throw new JsonException($"Invalid {key}.");
static long Gen(JsonElement b)=>Num(b,"leaseGeneration") ?? throw new JsonException("Missing leaseGeneration.");
static string? Expected(JsonElement b)=>b.TryGetProperty("expectedTaskId",out var e) && e.ValueKind==JsonValueKind.Null?null:Text(b,"expectedTaskId");
static JsonElement Args(JsonElement b)=>b.TryGetProperty("args",out var a)?a:DeskJson.Element(new{});
internal static class NativeToken
{
    [System.Runtime.InteropServices.DllImport("advapi32",SetLastError=true)]
    internal static extern bool GetTokenInformation(IntPtr token,int kind,out int value,int length,out int written);
}
