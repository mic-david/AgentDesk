using AiDesktopSeat;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class OperatorAttemptChecks
{
    internal static void Run(Action<bool,string> check)
    {
        JsonObject Fixture() => JsonNode.Parse("""
        {"seats":{"seat-01":{"operatorSetup":true,"setupStatus":"starting","setupOwner":"operator-A","leaseGeneration":7,
        "previousSetupIdentity":null,"lastIdentity":null,"taskId":null,"reservedTaskId":null,"manualOwner":null,"nativeLogin":null,
        "nativeLoginOwner":null,"taskWakeTaskId":null,"lastSessionId":2},"seat-02":{"lastSessionId":null}},"tasks":{}}
        """)!.AsObject();
        JsonElement Element(JsonObject value) => JsonSerializer.SerializeToElement(value);
        OperatorAttemptClaim Read(JsonObject value) => OperatorAttemptClaim.Read(Element(value),"seat-01");
        bool Reject(JsonObject value) { try { Read(value); return false; } catch(InvalidOperationException) { return true; } }
        var fixture=Fixture(); var original=Read(fixture);
        var dispatched=OperatorAttemptClaim.Parse("seat-01",new[]{"--operator-owner-hash",new string('A',64),"--operator-generation","7","--operator-previous-identity",""});
        fixture["seats"]!["seat-01"]!["setupOwner"]=new string('A',64);
        check(Read(fixture)==dispatched,"broker dispatch claim matches the original owner and generation");
        fixture["seats"]!["seat-01"]!["leaseGeneration"]=8;
        check(Read(fixture)!=dispatched,"a delayed controller cannot adopt a newer dispatched reservation");
        bool malformed=false;
        try { OperatorAttemptClaim.Parse("seat-01",new[]{"--operator-generation","7"}); } catch(ArgumentException) {malformed=true;}
        check(malformed,"operator controller requires explicit dispatch credentials before waiting");
        fixture=Fixture();
        check(original.Owner=="operator-A" && original.Generation==7,"operator captures its exact reservation without a prior desktop");
        fixture["seats"]!["seat-01"]!["setupStatus"]="waiting_setup";
        check(Read(fixture)==original,"operator wait preserves its own captured generation");
        fixture["seats"]!["seat-01"]!["setupOwner"]="operator-B";
        check(Read(fixture)!=original,"operator owner replacement invalidates the old connection");
        fixture=Fixture();fixture["seats"]!["seat-01"]!["leaseGeneration"]=8;
        check(Read(fixture)!=original,"same owner next generation does not authorize an old control");
        foreach(var field in new[]{"taskId","reservedTaskId","manualOwner","nativeLogin","nativeLoginOwner","taskWakeTaskId"})
        { fixture=Fixture(); fixture["seats"]!["seat-01"]![field]="another-operation"; check(Reject(fixture),"operator refuses conflicting "+field); }
        fixture=Fixture(); fixture["seats"]!["seat-01"]!["lastIdentity"]="different-desktop";
        check(Reject(fixture),"changed desktop requires a fresh matching reservation");
        fixture=Fixture(); fixture["tasks"]!["running-task"]=JsonNode.Parse("""{"seatId":"seat-01","status":"running"}""");
        check(Reject(fixture),"operator startup cannot bypass an assigned task");
        fixture=Fixture();
        check(OperatorAttemptClaim.TargetUnclaimed(Element(fixture),"seat-01",2),"uninitialized peer does not break scope checks");
        foreach(var field in new[]{"taskId","reservedTaskId","nativeLogin","manualOwner","taskWakeTaskId","shutdownStatus"})
        { fixture=Fixture();var peer=fixture["seats"]!["seat-02"]!;peer["lastSessionId"]=2;peer[field]="busy";
          check(!OperatorAttemptClaim.TargetUnclaimed(Element(fixture),"seat-01",2),"target excludes peer "+field); }
        foreach(var field in new[]{"operatorSetup","inputReleasePending","wakeCancellationPending","remediating"})
        { fixture=Fixture();var peer=fixture["seats"]!["seat-02"]!;peer["lastSessionId"]=2;peer[field]=true;
          check(!OperatorAttemptClaim.TargetUnclaimed(Element(fixture),"seat-01",2),"target excludes active peer "+field); }
        var registered=DateTimeOffset.Parse("2026-01-02T00:00:00Z");
        check(OperatorRecovery.ReconnectTimeMatches(registered.AddMinutes(-1),registered,registered.AddMinutes(1)),"old login instance may reconnect without replacing its registration");
        check(!OperatorRecovery.ReconnectTimeMatches(registered.AddSeconds(1),registered,registered.AddMinutes(1)),"reused numeric Windows ID needs explicit local re-registration");
        check(!OperatorRecovery.ReconnectTimeMatches(registered.AddMinutes(-1),registered,registered.AddMinutes(-1)),"future registration is not silently trusted");
    }
}
