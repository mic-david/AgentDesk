using System.Text.Json;
using System.Text.Json.Nodes;
using AiDesktopSeat;
using AiDesktopSeat.Core;

internal static class OrphanRecoveryChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        const string sid="S-1-5-21-1-2-3-1001";
        long start=DateTimeOffset.UnixEpoch.UtcTicks;
        var row=new JsonObject {
            ["id"]="seat-01", ["lastSessionId"]=2, ["lastIdentity"]=$"seat-01/{sid}/1/2/99/{start}",
            ["manualOwner"]=null, ["taskId"]=null, ["reservedTaskId"]=null, ["nativeLogin"]=null, ["nativeLoginOwner"]=null
        };
        JsonElement Snapshot() => JsonSerializer.SerializeToElement(row);
        var r=OrphanRecovery.ReadReceipt("seat-01",Snapshot(),sid,1)!;
        check(r!=null && r.Session==2,"exact idle session enrollment is accepted");
        foreach (string seat in new[] { "seat-10", "seat-16", "seat-17", "seat-010" })
        {
            var sample = (JsonObject)row.DeepClone();
            sample["id"] = seat;
            sample["lastIdentity"] = $"{seat}/{sid}/1/2/99/{start}";
            var receipt = OrphanRecovery.ReadReceipt(seat, JsonSerializer.SerializeToElement(sample), sid, 1);
            bool expected = seat is "seat-10" or "seat-16";
            check(expected ? receipt?.Seat == seat : receipt == null, $"bounded orphan receipt validation for {seat}");
        }
        foreach (string key in new[]{"manualOwner","taskId","reservedTaskId","nativeLogin","nativeLoginOwner"})
        {
            row[key]=42;
            check(OrphanRecovery.ReadReceipt("seat-01",Snapshot(),sid,1)==null,"malformed or occupied "+key+" preserves the session");
            row[key]=null;
        }
        row.Remove("manualOwner");
        check(OrphanRecovery.ReadReceipt("seat-01",Snapshot(),sid,1)==null,"missing ownership field preserves the session");
        row["manualOwner"]=null;
        check(OrphanRecovery.ReadReceipt("seat-01",Snapshot(),"another SID",1)==null &&
            OrphanRecovery.ReadReceipt("seat-01",Snapshot(),sid,2)==null,"other account and parent sessions rejected");
        row["operatorSetup"]=true; row["setupStatus"]="waiting_setup"; row["setupOwner"]="owner-A";
        check(OrphanRecovery.AvailablePeer(Snapshot(),"owner-A") && !OrphanRecovery.AvailablePeer(Snapshot(),"owner-B"),
            "batch recovery requires the same operator's waiting reservation");
        row["setupStatus"]="starting";
        check(!OrphanRecovery.AvailablePeer(Snapshot(),"owner-A"),"other provisioning attempt is excluded");
        var hello=new AgentHelloInfo { SessionId=2, ProcessId=99, UserSid=sid, IsRemoteSession=true, StartedAtUtc=DateTimeOffset.UnixEpoch };
        check(OrphanRecovery.Matches(r!,hello),"exact remote agent handshake matches");
        hello.StartedAtUtc=hello.StartedAtUtc.AddTicks(1);
        check(!OrphanRecovery.Matches(r!,hello),"same PID with different agent epoch rejected");
        var second=r! with {Seat="seat-02",Session=3,Pid=100};
        OrphanRecovery.Receipt[] batch=[r!,second];
        int checks=0, applied=0;
        try { await OrphanRecovery.ConfirmAndApply(batch,()=>Task.FromResult(false),_=>{checks++;return Task.CompletedTask;},_=>{applied++;return Task.CompletedTask;}); }
        catch(InvalidOperationException) { }
        check(checks==0 && applied==0,"cancel performs no simulated logoff");
        try { await OrphanRecovery.ConfirmAndApply(batch,()=>Task.FromResult(true),s=>s==second?throw new InvalidOperationException():Task.CompletedTask,
            _=>{applied++;return Task.CompletedTask;}); } catch(InvalidOperationException) { }
        check(applied==0,"batch preflight mismatch preserves all sessions");
        int revisits=0;
        try { await OrphanRecovery.ConfirmAndApply(batch,()=>Task.FromResult(true),s=>
            {if(s==second && ++revisits==2)throw new InvalidOperationException();return Task.CompletedTask;},_=>{applied++;return Task.CompletedTask;}); }
        catch(InvalidOperationException) { }
        check(applied==1,"changed second enrollment prevents second simulated logoff");
    }
}
