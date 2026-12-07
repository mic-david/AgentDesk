using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace AiDesktopSeat;

internal sealed record SeatShutdown(int ControllerPid,string ControllerInstance,int AgentPid,string AgentStartUtcTicks,
    int SessionId,string OperationId,bool Confirm)
{
    internal static SeatShutdown Parse(JsonElement? body)
    {
        if(body is not {ValueKind:JsonValueKind.Object} obj) throw new ArgumentException("Missing shutdown confirmation.");
        var fields=new HashSet<string>(StringComparer.Ordinal)
            {"confirm","controllerPid","controllerInstance","agentPid","agentStartUtcTicks","sessionId","operationId"};
        foreach(var property in obj.EnumerateObject())
            if(!fields.Remove(property.Name)) throw new ArgumentException("Unexpected or duplicate shutdown field.");
        if(fields.Count!=0 || obj.GetProperty("confirm").ValueKind!=JsonValueKind.True)
            throw new ArgumentException("Explicit shutdown confirmation is required.");
        int Number(string name) {
            var value=obj.GetProperty(name);
            return value.ValueKind==JsonValueKind.Number && value.TryGetInt32(out var n) && n>0 ? n
                : throw new ArgumentException("Invalid "+name+".");
        }
        string Id(string name) {
            var value=obj.GetProperty(name);
            var id=value.ValueKind==JsonValueKind.String?value.GetString():null;
            return Guid.TryParseExact(id,"N",out var guid) && guid.ToString("N")==id ? id!
                : throw new ArgumentException("Invalid "+name+".");
        }
        var born=obj.GetProperty("agentStartUtcTicks");
        string? ticks=born.ValueKind==JsonValueKind.String?born.GetString():null;
        if(!long.TryParse(ticks,NumberStyles.None,CultureInfo.InvariantCulture,out long birth) ||
            birth<=0 || birth>DateTimeOffset.MaxValue.UtcTicks || birth.ToString(CultureInfo.InvariantCulture)!=ticks)
            throw new ArgumentException("Invalid agent birth.");
        int controller=Number("controllerPid"),agent=Number("agentPid");
        if(controller==agent) throw new ArgumentException("The controller cannot be its own child agent.");
        return new(controller,Id("controllerInstance"),agent,ticks!,Number("sessionId"),Id("operationId"),true);
    }

    internal void RequireWorker(int pid,int session,DateTimeOffset started)
    {
        if(pid!=AgentPid || session!=SessionId || started.UtcTicks.ToString(CultureInfo.InvariantCulture)!=AgentStartUtcTicks)
            throw new InvalidOperationException("The pinned child process changed.");
    }

    internal void RequireController(int pid,string instance,bool hiddenReadOnly,bool reserved)
    {
        if(pid!=ControllerPid || instance!=ControllerInstance || !hiddenReadOnly || reserved)
            throw new InvalidOperationException("The original hidden read-only controller is required.");
    }

    internal object Receipt(long loginUtcTicks)=>new {loggedOff=true,ControllerPid,ControllerInstance,AgentPid,AgentStartUtcTicks,
        SessionId,OperationId,loginUtcTicks=loginUtcTicks.ToString(CultureInfo.InvariantCulture)};

    internal static async Task AcknowledgeThenLogoffAsync(Action verify,Func<Task> sendAccepted,Action logoffOwnSession)
    {
        verify();
        await sendAccepted();
        verify();
        logoffOwnSession();
    }

    internal static async Task WaitForExitAsync(long expected,Func<long?> read,TimeSpan limit,CancellationToken ct)
    {
        var elapsed=Stopwatch.StartNew();
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Null means a successful WTS enumeration proved the number is absent.
                // A recycled number is also conclusive, but it must have a valid, different logon time.
                var current=read();
                if(current==null || current>0 && current!=expected) return;
            }
            catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidDataException or UnauthorizedAccessException) { }
            if(elapsed.Elapsed>=limit) throw new TimeoutException("Windows has not confirmed that the original logon ended.");
            await Task.Delay(180,ct);
        }
    }
}
