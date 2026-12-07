using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AgentDesk.Broker;
using AgentDesk.Core;

// This standalone test deliberately has no reference to the native desktop adapter, Windows
// provisioning executable, or the production host. The worker and pool are production source.
var fault=args switch { []=>null, ["--replace-before-probe"]=>"before", ["--replace-at-verify"]=>"after",
    _=>throw new ArgumentException("Unknown synthetic test case.") };
if (!Console.IsInputRedirected) throw new ArgumentException("Run this fixture with redirected stdin.");
var directory=Directory.CreateTempSubdirectory("AgentDesk-WakeHttp-");
var bootstrapFile=Path.Combine(directory.FullName,"bootstrap.token");
var bootstrap=new Bootstrap(bootstrapFile);
var peers=Enumerable.Range(1,6).Select(i=>new SeatConfig($"seat-{i:D2}","test-only")).ToArray();
var backend=new FakeWorkstations(fault);
var unique=new ConcurrentDictionary<string,byte>();
var eightRequests=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var pool=new Pool(directory.FullName,peers,backend,TimeSpan.FromSeconds(120));
await pool.SettingsAsync(6,null,null);
var builder=WebApplication.CreateBuilder(new WebApplicationOptions { Args=[], ContentRootPath=AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(o=>{o.Listen(IPAddress.Loopback,0); o.Limits.MaxRequestBodySize=128*1024;});
await using var app=builder.Build();
app.Use(async (c,next)=>
{
    try
    {
        if (c.Request.Headers.ContainsKey("Origin") || c.Request.Headers.ContainsKey("Sec-Fetch-Site"))
            throw new DeskException(403,"origin","This test endpoint is only for the MCP subprocess.");
        await next();
    }
    catch(DeskException e)
    {
        c.Response.StatusCode=e.Status;
        await c.Response.WriteAsJsonAsync(new { error=e.Message, code=e.Code });
    }
});
static string Token(HttpContext c)
{
    var auth=c.Request.Headers.Authorization.ToString();
    return auth.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)?auth[7..]:"";
}
app.MapGet("/api/health",()=>new{service="AgentDesk-WakeHttpHarness",version=6,capabilities=new[]{"taskWake"}});
app.MapPost("/api/tasks/acquire",(HttpContext c,AcquireRequest request)=>
{
    bootstrap.Check(Token(c));
    var detail=pool.Acquire(request);
    unique.TryAdd(detail.GetProperty("taskId").GetString()!,0);
    if (unique.Count>=(fault==null?8:1)) eightRequests.TrySetResult();
    return Results.Json(detail);
});
app.MapGet("/api/tasks/{id}",(string id,HttpContext c)=>pool.Status(id,Token(c)));
app.MapPost("/api/tasks/{id}/{verb}",async (string id,string verb,HttpContext c,JsonElement body)=>
{
    var token=Token(c);
    var generation=body.GetProperty("leaseGeneration").GetInt64();
    switch (verb)
    {
        case "heartbeat": await pool.HeartbeatAsync(id,token,generation); break;
        case "disconnect": await pool.DisconnectAsync(id,token,generation); break;
        case "cancel": case "complete": await pool.AgentFinishAsync(id,token,generation,verb=="complete"); break;
        case "retry-startup": return Results.Json(pool.RetryStartup(id,token,generation,
            body.TryGetProperty("requestUnlock",out var unlock) && unlock.GetBoolean()));
        case "actions": return Results.Json(await pool.AgentActionAsync(id,token,generation,
            body.GetProperty("action").GetString()!,body.GetProperty("args"),
            body.TryGetProperty("displayGeneration",out var display) && display.ValueKind==JsonValueKind.Number?display.GetInt64():null));
        default: return Results.NotFound();
    }
    return Results.Json(pool.Status(id,token));
});
app.MapGet("/test/evidence",(HttpContext c)=>
{
    bootstrap.Check(Token(c));
    return Results.Json(new{launches=backend.Launches.ToArray(),verifications=backend.Verifications,
        unlocks=backend.Unlocks,inputs=backend.Inputs,acquires=unique.Count});
});
await app.StartAsync();
using var stop=CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
async Task Worker()
{
    while (true)
    {
        await Task.Delay(20,stop.Token);
        await pool.ExpireHeartbeatsAsync();
        await pool.RefreshAsync();
        if (pool.BeginProvisionWork() is not { } work) continue;
        var context=work.Context;
        var attempt=context.WakeAttemptId ?? throw new Exception("An operator route was reached in an agent-only test.");
        try
        {
            using var active=CancellationTokenSource.CreateLinkedTokenSource(stop.Token,pool.GetWakeCancellation(work.Id,attempt));
            await TaskWakeCommand.ExecuteAsync(context,active.Token,()=>null,async ct=>
            {
                await eightRequests.Task.WaitAsync(ct);
                return backend.Launch(work.Id,context);
            },(error,receipt,ct)=>pool.FinishWakeAsync(work.Id,context,error,ct,receipt));
        }
        finally { pool.ReleaseWakeWorker(attempt); }
    }
}
var worker=Worker();
Console.WriteLine(JsonSerializer.Serialize(new{endpoint=app.Urls.Single(),bootstrapFile}));
Console.Out.Flush();
try
{
    var finished=await Task.WhenAny(Console.In.ReadLineAsync(),worker);
    if (finished==worker) await worker;
}
finally
{
    stop.Cancel();
    try { await worker; } catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
    await app.StopAsync();
    pool.Dispose();
    foreach (var file in new[]{"pool.json","broker.lock","bootstrap.token"}) File.Delete(Path.Combine(directory.FullName,file));
    directory.Delete();
}

internal sealed class FakeWorkstations(string? fault) : ISeatBackend, IAgentWakeBackend
{
    internal record Start(string SeatId,string TaskId,string AttemptId);
    internal readonly ConcurrentQueue<Start> Launches=new();
    private readonly ConcurrentDictionary<string,BackendInfo> live=new();
    private int locked=1;
    internal int Verifications, Unlocks, Inputs;

    internal WakeReceipt Launch(string seat,ProvisionContext context)
    {
        if (context.OperatorRequested || context.UnlockOnly || context.VerifyOnly)
            throw new InvalidOperationException("A non-cold request reached the fake native launcher.");
        var session=int.Parse(seat[^2..])+100;
        var started=DateTimeOffset.UtcNow;
        var controller=session*10+1;
        var agent=session*10+2;
        var peer=new BackendInfo($"fixture/{seat}/{session}",session,800,600,["agent_wake","window_list"],
            context.WakeAttemptId,controller,agent,started.UtcTicks);
        if (!live.TryAdd(seat,peer))
            throw new InvalidOperationException("Cold start invoked twice for the same workstation.");
        Launches.Enqueue(new(seat,context.WakeTaskId!,context.WakeAttemptId!));
        var stdout=JsonSerializer.Serialize(new { ready=true,reused=false,seatId=seat,sessionId=session,taskWakeAttemptId=context.WakeAttemptId,
            controllerPid=controller,agentPid=agent,agentStartedAtUtc=started });
        var receipt=TaskWakeCommand.ReadReceipt(stdout,false,seat,context.WakeAttemptId!);
        if (fault=="before") live[seat]=peer with { ControllerPid=controller+2000 };
        return receipt;
    }
    public Task<BackendInfo> ProbeAsync(SeatConfig seat)=>live.TryGetValue(seat.Id,out var peer)
        ?Task.FromResult(peer):throw new IOException("Simulated offline workstation.");
    public async Task<BackendInfo> VerifyReadyAsync(SeatConfig seat,string identity)
    {
        Interlocked.Increment(ref Verifications);
        var peer=await ProbeAsync(seat);
        if (peer.Identity!=identity) throw new DeskException(409,"identity","Identity changed.");
        if (fault=="after") return live[seat.Id]=peer with { ControllerPid=peer.ControllerPid+2000 };
        if (seat.Id=="seat-01" && Volatile.Read(ref locked)==1) throw new DeskException(409,"desktop_locked","Simulated locked desktop.");
        return peer;
    }
    public Task<BackendInfo> AwaitUnlockAsync(SeatConfig seat,string identity,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (seat.Id!="seat-01" || !live.TryGetValue(seat.Id,out var peer) || peer.Identity!=identity ||
            Interlocked.Exchange(ref locked,0)!=1) throw new InvalidOperationException("Unexpected simulated unlock.");
        Interlocked.Increment(ref Unlocks);
        return VerifyReadyAsync(seat,identity);
    }
    public Task<JsonElement> CallAsync(SeatConfig seat,string identity,string action,JsonElement args)
    {
        if (live.TryGetValue(seat.Id,out var peer) && peer.Identity==identity && action=="window_list")
            return Task.FromResult(DeskJson.Element(Array.Empty<object>()));
        Interlocked.Increment(ref Inputs);
        throw new InvalidOperationException("Only window enumeration is available in this startup fixture.");
    }
    public Task ReleaseAsync(SeatConfig seat,string identity)=>Task.CompletedTask;
    public Task CleanupAsync(SeatConfig seat,string identity,string task,IReadOnlyList<OwnedApp> apps)=>Task.CompletedTask;
}
