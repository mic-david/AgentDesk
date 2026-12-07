using System.Text.Json;

namespace AgentDesk.Launcher;

internal static class UpgradeGuard
{
    private static bool Has(JsonElement value,string name,out JsonElement field)
    {
        field=default;
        return value.ValueKind==JsonValueKind.Object && value.TryGetProperty(name,out field);
    }
    private static bool Is(JsonElement value,string name,JsonValueKind kind) =>
        Has(value,name,out var field) && field.ValueKind==kind;
    private static string? Text(JsonElement value,string name) =>
        Has(value,name,out var field) && field.ValueKind==JsonValueKind.String ? field.GetString() : null;
    private static bool IsOrMissing(JsonElement value,string name,JsonValueKind kind) =>
        !Has(value,name,out var field) || field.ValueKind==kind;

    internal static bool CanStopForUpdate(JsonElement snapshot,int version)
    {
        if(!Has(snapshot,"tasks",out var tasks) || tasks.ValueKind!=JsonValueKind.Array ||
           !Has(snapshot,"seats",out var seats) || seats.ValueKind!=JsonValueKind.Array ||
           !Has(snapshot,"queue",out var queue) || queue.ValueKind!=JsonValueKind.Array || queue.GetArrayLength()!=0)
            return false;

        var retained=new Dictionary<string,string>(StringComparer.Ordinal);
        var taskIds=new HashSet<string>(StringComparer.Ordinal);
        foreach(var task in tasks.EnumerateArray())
        {
            string? id=Text(task,"id"), seat=Text(task,"seatId");
            if(string.IsNullOrWhiteSpace(id) || !taskIds.Add(id)) return false;
            if(Text(task,"status") is "completed" or "ended")
            {
                if(!Is(task,"seatId",JsonValueKind.Null)) return false;
                continue;
            }
            if(version<6 || Text(task,"status")!="needs_attention" || Text(task,"pendingOutcome")!="ended" ||
               !Is(task,"disconnected",JsonValueKind.True) || !Is(task,"remediating",JsonValueKind.False) ||
               string.IsNullOrWhiteSpace(seat) || !retained.TryAdd(seat,id)) return false;
        }

        var seatIds=new HashSet<string>(StringComparer.Ordinal);
        foreach(var seat in seats.EnumerateArray())
        {
            string? id=Text(seat,"id");
            if(string.IsNullOrWhiteSpace(id) || !seatIds.Add(id)) return false;
            // Older idle brokers predate several switches. Retained seats require the full v06 schema.
            bool Guard(string key,JsonValueKind kind) => version>=6 ? Is(seat,key,kind) : IsOrMissing(seat,key,kind);
            bool waitingOperator=version>=9 && Is(seat,"operatorSetup",JsonValueKind.True) &&
                Text(seat,"setupStatus")=="waiting_setup" && Is(seat,"taskId",JsonValueKind.Null) &&
                Is(seat,"taskWakePhase",JsonValueKind.Null) && Is(seat,"wakeCancellationPending",JsonValueKind.False);
            if(!Guard("reservedTaskId",JsonValueKind.Null) || !Guard("taskWakeTaskId",JsonValueKind.Null) ||
               !Guard("nativeLogin",JsonValueKind.Null) || !Guard("manualOwner",JsonValueKind.False) ||
               !Guard("remediating",JsonValueKind.False) || !Guard("transitionPending",JsonValueKind.False) ||
               !Guard("inputReleasePending",JsonValueKind.False) ||
               (!Guard("operatorSetup",JsonValueKind.False) && !waitingOperator) ||
               !IsOrMissing(seat,"shutdownStatus",JsonValueKind.Null) ||
               !IsOrMissing(seat,"wakeCancellationPending",JsonValueKind.False))
                return false;
            // A detached quarantine has no task, worker or pending input and survives service replacement.
            if(!Guard("taskWakePhase",JsonValueKind.Null) && Text(seat,"taskWakePhase")!="quarantined") return false;
            if(Text(seat,"setupStatus") is "starting" or "requested") return false;
            if(retained.Remove(id,out var expected))
            {
                if(Text(seat,"status")!="needs_attention" || Text(seat,"taskId")!=expected ||
                   !Is(seat,"taskWakePhase",JsonValueKind.Null)) return false;
            }
            else if(!Is(seat,"taskId",JsonValueKind.Null) || Text(seat,"status") is not ("offline" or "idle"))
                return false;
        }
        return retained.Count==0;
    }

    internal static async Task<bool> PauseAndCheckAsync(int version,Func<Task<JsonElement>> snapshot,
        Func<bool,Task> setAllocation)
    {
        var first=await snapshot();
        if(!CanStopForUpdate(first,version))
            throw new IOException("当前有运行中的任务、未确认的输入或工位操作，已保留服务。");
        bool wasPaused=first.GetProperty("settings").GetProperty("allocationPaused").GetBoolean();
        await setAllocation(true);
        try
        {
            var second=await snapshot();
            if(!CanStopForUpdate(second,version) ||
               !Has(second,"settings",out var settings) || !Is(settings,"allocationPaused",JsonValueKind.True))
                throw new IOException("暂停后复核发现任务或工位状态已变化，已保留原服务。");
        }
        catch
        {
            await setAllocation(wasPaused);
            throw;
        }
        return wasPaused;
    }
}
