using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiDesktopSeat;

internal static class TaskWakeChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const string seat="seat-11", task="abc12345abc12345abc12345abc12345", attempt="deaf1234deaf1234deaf1234deaf1234";
        string[] args=["--ensure-seat","11","--controller-port","18011","--peer-seats","1,11","--task-wake",
            "--wake-task-id",task,"--wake-attempt-id",attempt];
        var wake=TaskWake.Parse(seat,args)!;
        check(wake.TaskId==task && wake.AttemptId==attempt,"task wake binds canonical seat, queued task and exact reservation");
        static bool Reject(Action action)
        {
            try { action(); return false; } catch (ArgumentException) { return true; } catch (InvalidOperationException) { return true; }
        }
        foreach (string extra in new[]{"--interactive-recovery","--operator-start","--agent","--check-only","--task-login","--wake-state-dir","--task-wake"})
            check(Reject(()=>TaskWake.Parse(seat,[..args,extra])),"task wake refuses "+extra);
        check(Reject(()=>TaskWake.Parse("seat-02",args)) && Reject(()=>TaskWake.Parse(seat,[..args[..^1],"malformed"])) &&
            Reject(()=>TaskWake.Parse(seat,["--wake-task-id",task])),"misbound IDs or attempt credentials without task mode rejected");
        var info=new ProcessStartInfo();
        wake.AddControllerArguments(info,new HashSet<int>{4,5,6});
        string[] childArgs=["--pool","--autoconnect","--seat",seat,"--controller-port","18011",..info.ArgumentList];
        check(TaskWake.Parse(seat,childArgs,controller:true)!.VerifiedPeerSessions.SetEquals([4,5,6]),
            "only verified WTS IDs propagate to the controller preflight");
        check(Reject(()=>TaskWake.Parse(seat,childArgs)) && Reject(()=>TaskWake.Parse(seat,args,controller:true)),
            "controller and helper modes cannot substitute for each other");
        TaskWake.RequireKnownSessions(new HashSet<int>(),new HashSet<int>());
        TaskWake.RequireKnownSessions(new HashSet<int>{5},new HashSet<int>{4,5});
        int validated=0;
        Task ValidateReceipt() { validated++; return Task.CompletedTask; }
        Task CheckDeployment(int peers,int parent,uint console,bool standard) =>
            OperatorRecovery.VerifyDeploymentForNewLogin(peers,parent,console,()=>Task.FromResult(standard),ValidateReceipt);
        CheckDeployment(0,1,1,true).GetAwaiter().GetResult();
        check(validated==0,"verified standard RDS deployment admits a cold task from the primary console");
        CheckDeployment(0,1,1,false).GetAwaiter().GetResult();
        check(validated==1,"first task without online peers requires existing deployment acceptance");
        CheckDeployment(1,1,1,false).GetAwaiter().GetResult();
        check(validated==2 && Reject(()=>OperatorRecovery.VerifyDeploymentForNewLogin(1,1,1,()=>Task.FromResult(false),
            ()=>Task.FromException(new IOException("deployment no longer ready"))).GetAwaiter().GetResult()),
            "a verified peer cannot substitute for current deployment readiness on a subsequent login");
        check(Reject(()=>CheckDeployment(0,1,7,false).GetAwaiter().GetResult()) &&
            Reject(()=>OperatorRecovery.VerifyDeploymentForNewLogin(0,1,1,()=>Task.FromResult(false),
                ()=>Task.FromException(new IOException("no deployment proof"))).GetAwaiter().GetResult()),
            "zero-peer task denied on a different console or without valid deployment evidence");
        check(Reject(()=>TaskWake.RequireKnownSessions(new HashSet<int>{4,6},new HashSet<int>{4,5})),
            "an unknown prior desktop blocks task sign-in including a zero-peer cold start");
        var ledger=new JsonObject
        {
            ["settings"]=new JsonObject{["allocationPaused"]=false,["panic"]=false},
            ["queue"]=new JsonArray(task),
            ["tasks"]=new JsonObject{[task]=new JsonObject{["id"]=task,["status"]="queued",["disconnected"]=false}},
            ["seats"]=new JsonObject{[seat]=new JsonObject{
                ["id"]=seat,["taskId"]=null,["reservedTaskId"]=task,["taskWakeTaskId"]=task,["taskWakeAttemptId"]=attempt,
                ["taskWakePhase"]="starting",["setupStatus"]="starting",["operatorSetup"]=false,
                ["manualOwner"]=null,["nativeLogin"]=null,["nativeLoginOwner"]=null}}
        };
        bool Matches(JsonNode state)=>wake.Matches(JsonSerializer.SerializeToElement(state));
        check(Matches(ledger),"matching durable broker reservation permits cold task preflight");
        foreach (string field in new[]{"reservedTaskId","taskWakeTaskId","taskWakeAttemptId","taskWakePhase","setupStatus","manualOwner","nativeLogin","nativeLoginOwner"})
        {
            var changed=ledger.DeepClone();
            changed["seats"]![seat]![field]="different";
            check(!Matches(changed),"late worker blocked after changed "+field);
        }
        var disconnected=ledger.DeepClone();
        disconnected["tasks"]![task]!["disconnected"]=true;
        var cancelled=ledger.DeepClone();
        cancelled["queue"]=new JsonArray();
        var paused=ledger.DeepClone();
        paused["settings"]!["allocationPaused"]=true;
        check(!Matches(disconnected) && !Matches(cancelled) && !Matches(paused),"a disconnected, canceled or paused task cannot open or adopt a controller");
        var start=DateTimeOffset.UtcNow.AddSeconds(-3);
        var sampled=new JsonObject {
            ["build"]="agentdesk-pool-v1",["seatId"]=seat,["controllerPid"]=72,["controllerInstance"]=Guid.NewGuid().ToString("N"),
            ["taskWakeAttemptId"]=attempt,["childSessionId"]=8,["nativeLoginReserved"]=false,["windowVisibleOnScreen"]=false,["viewOnly"]=true,
            ["agent"]=new JsonObject{["sessionId"]=8,["processId"]=345,["startedAtUtc"]=start}
        };
        object Receipt(JsonNode final)=>wake.Receipt(JsonSerializer.SerializeToElement(sampled),JsonSerializer.SerializeToElement(final),72,8);
        var proof=JsonSerializer.SerializeToElement(Receipt(sampled));
        check(proof.GetProperty("ready").GetBoolean() && !proof.GetProperty("reused").GetBoolean() &&
            proof.GetProperty("agentPid").GetInt32()==345 && proof.GetProperty("controllerPid").GetInt32()==72 &&
            proof.GetProperty("agentStartedAtUtc").GetDateTimeOffset()==start && proof.GetProperty("taskWakeAttemptId").GetString()==attempt,
            "completed task receipt carries the actual verified child birth, PID, controller and attempt");
        foreach (var (field,value) in new (string,JsonNode)[] {
            ("seatId","seat-10"),("controllerPid",71),("controllerInstance",Guid.NewGuid().ToString("N")),("taskWakeAttemptId",task),
            ("windowVisibleOnScreen",true),("viewOnly",false),("nativeLoginReserved",true),("childSessionId",9)})
        {
            var changed=sampled.DeepClone(); changed[field]=value;
            check(Reject(()=>Receipt(changed)),"no task receipt for changed "+field);
        }
        var changedPid=sampled.DeepClone(); changedPid["agent"]!["processId"]=346;
        var changedBirth=sampled.DeepClone(); changedBirth["agent"]!["startedAtUtc"]=start.AddTicks(1);
        check(Reject(()=>Receipt(changedPid)) && Reject(()=>Receipt(changedBirth)),"no receipt for a substituted child process or birth");
    }
}
