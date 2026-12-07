using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentDesk.Core;

[assembly: InternalsVisibleTo("AgentDesk.ProvisionTests")]

namespace AgentDesk.Broker;

internal static class TaskWakeCommand
{
    internal static async Task ExecuteAsync(ProvisionContext context,CancellationToken token,
        Func<string?> unavailable,Func<CancellationToken,Task<WakeReceipt?>> launch,Func<string?,WakeReceipt?,CancellationToken,Task> finish,
        TimeSpan? helperTimeout=null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            string? error=null;
            WakeReceipt? receipt=null;
            if (!context.VerifyOnly)
            {
                error=unavailable();
                if (error==null && !context.UnlockOnly)
                {
                    try { receipt=await LaunchBounded(launch,token,helperTimeout ?? TimeSpan.FromMinutes(8)); }
                    catch(OperationCanceledException) when(token.IsCancellationRequested) { throw; }
                    catch(Exception ex) { error=ex.Message; }
                }
            }
            token.ThrowIfCancellationRequested();
            await finish(error,receipt,token);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
    }

    static async Task<WakeReceipt> LaunchBounded(Func<CancellationToken,Task<WakeReceipt?>> launch,
        CancellationToken token,TimeSpan timeout)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var operation=launch(deadline.Token);
        try { return await operation.WaitAsync(deadline.Token) ?? throw BadReceipt(); }
        catch(OperationCanceledException) when(deadline.IsCancellationRequested)
        {
            // The child can temporarily outlive our wait. Observe late faults without returning its
            // receipt or terminating a Windows controller. Core will persist the timeout as blocked.
            _=operation.ContinueWith(t=>{ _=t.Exception; },CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously|TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("原生工位启动超过等待时限，已停止本次任务准备。");
        }
    }

    internal static string? Unavailable(int version,string? program,string stateDirectory)
    {
        if (version<6 || program==null)
            return "任务启动需要随 AgentDesk v06 或更高版本安装的原生工位启动程序。";
        var executable = new FileInfo(program);
        var release = executable.Directory;
        var backend = release?.Parent;
        var installation = backend?.Parent;
        if (installation==null || !executable.Name.Equals("MultiSessionSeatHost.exe",StringComparison.OrdinalIgnoreCase) ||
            !backend!.Name.Equals("backend",StringComparison.OrdinalIgnoreCase) ||
            !(release!.Name.Equals($"release-v{version:D2}",StringComparison.OrdinalIgnoreCase) || release.Name.Equals("release",StringComparison.OrdinalIgnoreCase)) ||
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory)).Equals(
                Path.Combine(installation.FullName,"runtime","pool"),StringComparison.OrdinalIgnoreCase))
            return "此服务与原生工位启动程序未使用同一安装下的 runtime/pool 登记。请通过这套 AgentDesk 的启动器运行。";
        return null;
    }

    internal static void AddArguments(ProcessStartInfo start,ProvisionContext context,int version)
    {
        if (version<6 || context.OperatorRequested || context.UnlockOnly || context.VerifyOnly ||
            !IsCanonicalId(context.WakeTaskId) || !IsCanonicalId(context.WakeAttemptId))
            throw new InvalidOperationException("缺少有效的任务启动保留或原生启动程序版本不符。");
        start.ArgumentList.Add("--task-wake");
        start.ArgumentList.Add("--wake-task-id");
        start.ArgumentList.Add(context.WakeTaskId!);
        start.ArgumentList.Add("--wake-attempt-id");
        start.ArgumentList.Add(context.WakeAttemptId!);
    }

    static bool IsCanonicalId(string? value) => Guid.TryParseExact(value,"N",out Guid id) && id.ToString("N")==value;

    internal static WakeReceipt ReadReceipt(string stdout,bool truncated,string expectedSeat,string expectedAttempt)
    {
        if (truncated || !IsCanonicalId(expectedAttempt))
            throw BadReceipt();
        try
        {
            using var document=JsonDocument.Parse(stdout,new JsonDocumentOptions { MaxDepth=8 });
            var row=document.RootElement;
            if (row.ValueKind!=JsonValueKind.Object) throw BadReceipt();
            var unique=new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in row.EnumerateObject())
                if (!unique.Add(property.Name)) throw BadReceipt();
            if (!row.TryGetProperty("ready",out var ready) || ready.ValueKind!=JsonValueKind.True ||
                !row.TryGetProperty("reused",out var reused) || reused.ValueKind!=JsonValueKind.False ||
                !Matches("seatId",expectedSeat) || !Matches("taskWakeAttemptId",expectedAttempt) ||
                !row.TryGetProperty("agentStartedAtUtc",out var started) || started.ValueKind!=JsonValueKind.String ||
                !Regex.IsMatch(started.GetString()!,@"(?:Z|[+-][0-9]{2}:[0-9]{2})\z") ||
                !started.TryGetDateTimeOffset(out var time) || time.UtcTicks<=0)
                throw BadReceipt();
            int session=Positive("sessionId"), controller=Positive("controllerPid"), agent=Positive("agentPid");
            if (controller==agent) throw BadReceipt();
            return new(expectedSeat,expectedAttempt,session,controller,agent,time.UtcTicks);

            bool Matches(string name,string expected) => row.TryGetProperty(name,out var value) &&
                value.ValueKind==JsonValueKind.String && value.ValueEquals(expected);
            int Positive(string name) => row.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.Number &&
                value.TryGetInt32(out var number) && number>0 ? number : throw BadReceipt();
        }
        catch(JsonException) { throw BadReceipt(); }
    }

    private static InvalidDataException BadReceipt() => new("原生程序未返回与本次工位启动匹配的完整回执。");
}
