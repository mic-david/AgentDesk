using System.Globalization;
using System.Text.Json;
using AiDesktopSeat;

internal static class SeatShutdownChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        const string instance="0123456789abcdef0123456789abcdef",operation="123456789abcdef0123456789abcdef0";
        var started=DateTimeOffset.UtcNow;
        string ticks=started.UtcTicks.ToString(CultureInfo.InvariantCulture);
        var obj=JsonSerializer.SerializeToElement(new {confirm=true,controllerPid=101,controllerInstance=instance,agentPid=103,
            agentStartUtcTicks=ticks,sessionId=5,operationId=operation});
        var target=SeatShutdown.Parse(obj);
        target.RequireController(101,instance,true,false);
        target.RequireWorker(103,5,started);
        var receipt=JsonSerializer.SerializeToElement(target.Receipt(400),AiDesktopSeat.Core.SeatConstants.JsonOptions);
        check(receipt.GetProperty("operationId").GetString()==operation && receipt.GetProperty("loggedOff").GetBoolean() &&
            receipt.GetProperty("agentStartUtcTicks").GetString()==ticks && receipt.GetProperty("loginUtcTicks").GetString()=="400",
            "native shutdown receipt preserves the exact operation, child and logon instance");
        foreach(var body in new[]{obj.GetRawText().Replace("true","false"),obj.GetRawText().Replace("\"confirm\":true,",""),
            obj.GetRawText().Replace(ticks,"0"+ticks),obj.GetRawText().Replace(instance,instance.ToUpperInvariant()),
            obj.GetRawText().Replace(operation,"invalid"),obj.GetRawText().Replace("\"confirm\":true","\"confirm\":true,\"confirm\":true"),
            obj.GetRawText().Replace("\"sessionId\":5","\"sessionId\":0"),obj.GetRawText().Replace("\"agentPid\":103","\"agentPid\":101")})
        {
            bool refused=false;
            using var invalid=JsonDocument.Parse(body);
            try { SeatShutdown.Parse(invalid.RootElement); } catch(ArgumentException) { refused=true; }
            check(refused,"native shutdown rejects malformed, ambiguous or unconfirmed authority");
        }
        foreach(var invalid in new Action[]{()=>target.RequireController(102,instance,true,false),
            ()=>target.RequireController(101,operation,true,false),()=>target.RequireController(101,instance,false,false),
            ()=>target.RequireController(101,instance,true,true),()=>target.RequireWorker(103,6,started),
            ()=>target.RequireWorker(104,5,started),()=>target.RequireWorker(103,5,started.AddTicks(1))})
        {
            bool refused=false;
            try { invalid(); } catch(InvalidOperationException) { refused=true; }
            check(refused,"changed controller, child or human owner cannot authorize native sign-out");
        }
        foreach(Func<long?> state in new Func<long?>[]{()=>400,()=>0,()=>throw new UnauthorizedAccessException(),
            ()=>throw new System.ComponentModel.Win32Exception(5)})
        {
            bool held=false;
            try { await SeatShutdown.WaitForExitAsync(400,state,TimeSpan.Zero,default); }
            catch(TimeoutException) { held=true; }
            check(held,"a retained, unknown or unreadable logon cannot produce a success receipt");
        }
        foreach(long? state in new long?[]{null,500})
        {
            await SeatShutdown.WaitForExitAsync(400,()=>state,TimeSpan.Zero,default);
            check(true,"successful WTS enumeration or a proven different logon confirms the old instance is gone");
        }
        var trace=new List<string>();
        await SeatShutdown.AcknowledgeThenLogoffAsync(()=>trace.Add("verify"),()=>{trace.Add("ack");return Task.CompletedTask;},
            ()=>trace.Add("self-logoff"));
        check(trace.SequenceEqual(["verify","ack","verify","self-logoff"]),"the confirmed child rechecks its own logon after flushing acceptance");
        foreach(bool droppedReply in new[]{false,true})
        {
            int proofs=0,calls=0;
            try {
                await SeatShutdown.AcknowledgeThenLogoffAsync(()=>{if(++proofs==2) throw new IOException("logon changed");},
                    ()=>droppedReply?Task.FromException(new IOException("reply lost")):Task.CompletedTask,()=>calls++);
            } catch(IOException) { }
            check(calls==0,"a lost acceptance or a replaced logon after acceptance prevents the self-logoff call");
        }
    }
}
