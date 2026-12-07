using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using AgentDesk.Launcher;

JsonObject TaskRow() => new() { ["id"]="demo-1", ["seatId"]="seat-01", ["status"]="needs_attention",
    ["pendingOutcome"]="ended",["disconnected"]=true,["remediating"]=false };
JsonObject Seat() => new() { ["id"]="seat-01", ["status"]="needs_attention", ["taskId"]="demo-1",
    ["reservedTaskId"]=null,["taskWakeTaskId"]=null,["taskWakePhase"]=null,["nativeLogin"]=null,
    ["transitionPending"]=false,["manualOwner"]=false,["remediating"]=false,["inputReleasePending"]=false,["operatorSetup"]=false };
JsonObject Fixture() => new() { ["settings"]=new JsonObject { ["allocationPaused"]=false }, ["queue"]=new JsonArray(),
    ["tasks"]=new JsonArray(TaskRow()),["seats"]=new JsonArray(Seat()) };
JsonElement Elem(JsonNode n) => JsonSerializer.SerializeToElement(n);
static void Check(bool test,string label) { if(!test) throw new Exception(label); }
int cases=0;
void Expect(bool expected,Action<JsonObject> change,string label,int version=6)
{
    var snapshot=Fixture();
    change(snapshot);
    Check(UpgradeGuard.CanStopForUpdate(Elem(snapshot),version)==expected,label);
    cases++;
}
JsonObject TaskIn(JsonObject s)=>s["tasks"]![0]!.AsObject();
JsonObject SeatIn(JsonObject s)=>s["seats"]![0]!.AsObject();
void Idle(JsonObject s)
{
    TaskIn(s)["status"]="ended"; TaskIn(s)["seatId"]=null;
    SeatIn(s)["status"]="idle"; SeatIn(s)["taskId"]=null;
}

Expect(true,_=>{},"disconnected, released, retained ended task");
Expect(true,Idle,"completed work and idle workstation");
Expect(true,s=>{Idle(s);SeatIn(s)["status"]="offline";SeatIn(s)["taskWakePhase"]="quarantined";},"detached quarantine");
Expect(true,s=>{Idle(s);SeatIn(s).Remove("taskWakePhase");SeatIn(s).Remove("inputReleasePending");},"legacy idle",4);
Expect(false,_=>{},"legacy retained task",5);
foreach(string status in new[]{"queued","running","paused","waiting","manual","cleaning","unknown","completed","ended"})
    Expect(false,s=>TaskIn(s)["status"]=status,"reject retained "+status);
foreach(string outcome in new[]{"completed","queued","unknown"})
    Expect(false,s=>TaskIn(s)["pendingOutcome"]=outcome,"wrong pending "+outcome);
Expect(false,s=>TaskIn(s).Remove("pendingOutcome"),"unset outcome");
Expect(false,s=>TaskIn(s)["disconnected"]=false,"connected agent");
Expect(false,s=>TaskIn(s).Remove("disconnected"),"unknown agent");
Expect(false,s=>TaskIn(s)["remediating"]=true,"task manual remediation");
Expect(false,s=>TaskIn(s)["seatId"]="seat-02","unmatched task seat");
Expect(false,s=>SeatIn(s)["taskId"]="other","unmatched occupant");
Expect(false,s=>SeatIn(s)["status"]="idle","wrong seat status");
Expect(false,s=>s["seats"]!.AsArray().Add(Seat()),"duplicate seat rows");
Expect(false,s=>s["tasks"]!.AsArray().Add(TaskRow()),"duplicate task rows");
Expect(false,s=>s["seats"]!.AsArray().Clear(),"missing owner seat");
Expect(false,s=>s["queue"]!.AsArray().Add("unlisted"),"pending queue");
foreach(string guard in new[]{"reservedTaskId","nativeLogin","taskWakePhase","taskWakeTaskId","manualOwner","remediating",
    "transitionPending","inputReleasePending","operatorSetup"})
{
    Expect(false,s=>SeatIn(s)[guard]=true,"active "+guard);
    Expect(false,s=>SeatIn(s).Remove(guard),"missing "+guard);
}
Expect(false,s=>SeatIn(s)["inputReleasePending"]=null,"null proof of release");
Expect(false,s=>SeatIn(s)["inputReleasePending"]="false","string proof of release");
Expect(false,s=>SeatIn(s)["taskWakePhase"]="quarantined","retained occupied wake");
Expect(false,s=>SeatIn(s)["setupStatus"]="starting","starting seat");
Expect(false,s=>SeatIn(s)["setupStatus"]="requested","requested seat startup");

void WaitingForOperator(JsonObject snapshot)
{
    Idle(snapshot);
    var seat=SeatIn(snapshot);
    seat["status"]="offline";
    seat["retiring"]=true;
    seat["operatorSetup"]=true;
    seat["setupStatus"]="waiting_setup";
    seat["wakeCancellationPending"]=false;
}
void Waiting(bool expected,Action<JsonObject> change,string label,int version=9) =>
    Expect(expected,s=>{ WaitingForOperator(s);change(SeatIn(s)); },label,version);

Waiting(true,_=>{},"v9 retired offline registration with no shutdown field");
Waiting(true,seat=>{ seat["shutdownStatus"]=null;seat["status"]="idle"; },"v9 idle waiting registration with explicit null shutdown");
Waiting(true,seat=>seat["retiring"]=false,"v9 in-capacity parked operator registration");
foreach(int older in new[]{4,6,8}) Waiting(false,_=>{},"older broker cannot prove a parked operator setup",older);
foreach(string phase in new[]{"requested","starting","unknown"})
    Waiting(false,seat=>seat["setupStatus"]=phase,"operator setup is "+phase);
Waiting(false,seat=>seat.Remove("setupStatus"),"unknown setup phase");
foreach(string fence in new[]{"manualOwner","remediating","transitionPending","inputReleasePending","wakeCancellationPending"})
{
    Waiting(false,seat=>seat[fence]=true,"operator setup plus "+fence);
    Waiting(false,seat=>seat.Remove(fence),"operator setup missing "+fence);
}
Waiting(false,seat=>seat["wakeCancellationPending"]=null,"unknown worker cancellation");
Waiting(false,seat=>seat["wakeCancellationPending"]="false","mistyped worker cancellation");
foreach(string reservation in new[]{"nativeLogin","reservedTaskId","taskWakeTaskId","taskId"})
    Waiting(false,seat=>seat[reservation]="busy","operator setup plus "+reservation);
foreach(string phase in new[]{"quarantined","starting","blocked"})
    Waiting(false,seat=>seat["taskWakePhase"]=phase,"operator setup plus wake "+phase);
foreach(var shutdown in new JsonNode[]{JsonValue.Create("closing")!,JsonValue.Create("needs_attention")!,JsonValue.Create("")!,
    JsonValue.Create(false)!,JsonValue.Create(0)!,new JsonObject(),new JsonArray()})
{
    Waiting(false,seat=>seat["shutdownStatus"]=shutdown.DeepClone(),"operator setup plus shutdown "+shutdown.ToJsonString());
    Expect(false,s=>{Idle(s);SeatIn(s)["shutdownStatus"]=shutdown.DeepClone();},"idle plus shutdown "+shutdown.ToJsonString(),9);
}
Expect(false,s=>{Idle(s);SeatIn(s)["taskWakePhase"]="quarantined";SeatIn(s)["wakeCancellationPending"]=true;},
    "detached quarantine with a live cancellation",9);
Expect(false,s=>{WaitingForOperator(s);s["queue"]!.AsArray().Add("incoming-task");},"parked setup plus queued work",9);
Expect(false,s=>{WaitingForOperator(s);TaskIn(s)["status"]="running";TaskIn(s)["seatId"]="seat-02";
    var other=Seat();other["id"]="seat-02";other["status"]="running";s["seats"]!.AsArray().Add(other);},
    "parked setup alongside an active task",9);
Expect(false,s=>{WaitingForOperator(s);var t=TaskIn(s);t["status"]="needs_attention";t["seatId"]="seat-01";
    var seat=SeatIn(s);seat["status"]="needs_attention";seat["taskId"]=t["id"]!.GetValue<string>();},
    "retained cleanup cannot also be a parked operator setup",9);

foreach(string change in new[]{"safe","active","pause-lost","read-failed","already-paused"})
{
    var writes=new List<bool>(); int reads=0;
    bool prior=change=="already-paused", failed=false;
    Task<JsonElement> Read()
    {
        var state=Fixture(); reads++;
        state["settings"]!["allocationPaused"]=reads==1?prior:change!="pause-lost";
        if(reads==2 && change=="active") SeatIn(state)["transitionPending"]=true;
        if(reads==2 && change=="read-failed") throw new IOException("isolated read interrupted");
        return Task.FromResult(Elem(state));
    }
    try
    {
        bool original=await UpgradeGuard.PauseAndCheckAsync(6,Read,b=>{writes.Add(b);return Task.CompletedTask;});
        Check(original==prior,"lost prior allocation setting");
    }
    catch(IOException) {failed=true;}
    bool unsafeSecond=change is "active" or "pause-lost" or "read-failed";
    Check(failed==unsafeSecond && reads==2,"second read "+change);
    Check(writes.SequenceEqual(unsafeSecond ? new[]{true,prior}:new[]{true}),"rollback "+change);
    cases++;
}
foreach(string changed in new[]{"shutdownStatus","wakeCancellationPending","setupStatus"})
{
    var writes=new List<bool>();int reads=0;
    Task<JsonElement> Read()
    {
        var state=Fixture();WaitingForOperator(state);
        bool paused=++reads==2;
        state["settings"]!["allocationPaused"]=paused;
        if(paused) SeatIn(state)[changed]=changed switch {
            "shutdownStatus"=>JsonValue.Create("closing"), "setupStatus"=>JsonValue.Create("requested"), _=>JsonValue.Create(true)
        };
        return Task.FromResult(Elem(state));
    }
    bool rejected=false;
    try { await UpgradeGuard.PauseAndCheckAsync(9,Read,b=>{writes.Add(b);return Task.CompletedTask;}); }
    catch(IOException) {rejected=true;}
    Check(rejected && reads==2 && writes.SequenceEqual(new[]{true,false}),"parked operator setup changed after pause: "+changed);
    cases++;
}
Console.WriteLine($"PASS {cases} launcher upgrade guard cases including post-pause rejection/rollback");
await TestFirstRunDecisions();
if (OperatingSystem.IsWindows()) TestNativeUpdate();

static async Task TestFirstRunDecisions()
{
    static void Assert(bool ok, string label) { if (!ok) throw new Exception(label); }
    Assert(FirstRun.IsReadyStatus("legacyConfigured"), "legacyConfigured is ready");
    Assert(FirstRun.IsReadyStatus("nativeHostDetected"), "nativeHostDetected is ready");
    Assert(FirstRun.IsReadyStatus("experimentalConfigured"), "experimentalConfigured is ready");
    foreach (string s in new[] { "unverifiedBuild", "restartPending", "recoveryReview", "configurationRequired", "unsupported", "unknown", null! })
        Assert(!FirstRun.IsReadyStatus(s), $"{s ?? "null"} is not ready");

    var root = Directory.CreateTempSubdirectory("agentdesk-missing-preflight-");
    try
    {
        Assert(await FirstRun.CheckAsync(root.FullName, false) == 0, "development fixture without portable helpers");
        Directory.CreateDirectory(Path.Combine(root.FullName, ".runtime"));
        bool refused = false;
        try { await FirstRun.CheckAsync(root.FullName, false); } catch (IOException) { refused = true; }
        Assert(refused, "missing preflight in portable layout must stop startup");
    }
    finally { root.Delete(true); }

    var unverifiedPlan = JsonSerializer.SerializeToElement(new { canInstall = false, canExperimentalInstall = true, canRestore = false });
    Assert(FirstRun.ShouldOpenBackendSetup("unverifiedBuild", unverifiedPlan, false), "unverifiedBuild opens BackendSetup for experimental opt-in");
    var restoreOnlyPlan = JsonSerializer.SerializeToElement(new { canInstall = false, canExperimentalInstall = false, canRestore = true });
    Assert(FirstRun.ShouldOpenBackendSetup("recoveryReview", restoreOnlyPlan, false), "recoveryReview opens BackendSetup for restore");
    Assert(!FirstRun.ShouldOpenBackendSetup("restartPending", restoreOnlyPlan, false), "restartPending never skips to BackendSetup on normal launch");
    Assert(FirstRun.ShouldOpenBackendSetup("restartPending", restoreOnlyPlan, true), "restartPending with --show-onboarding allows opening restore/diagnostics window");
    Console.WriteLine("PASS FirstRun compatibility routing: ready states, unverifiedBuild experimental window, restartPending guard, restore access");
}

static void TestNativeUpdate()
{
    const string host="MultiSessionSeatHost.exe", profile="rdp-connect.json";
    const string oldHost="synthetic original controller", newHost="synthetic updated controller";
    const string oldProfile="{\"Server\":\"127.0.0.2\",\"Port\":3389,\"EnableCredSsp\":true}";
    const string newProfile="{ \"EnableCredSsp\": true, \"Port\": 3389, \"Server\": \"127.0.0.2\" }";
    static string Hash(string data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
    var manifest=new {version=1,hostSha256=Hash(newHost),profileSha256=Hash(newProfile)};
    var workspace=Directory.CreateTempSubdirectory("agentdesk-update-test-");
    string Stage(string root)=>Path.Combine(root,"backend/update-v09");
    string Target(string root)=>Path.Combine(root,"backend/release-v09");
    string Marker(string root)=>Path.Combine(Stage(root),"applied.json");
    void WritePair(string directory,string image,string settings)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory,host),image);
        File.WriteAllText(Path.Combine(directory,profile),settings);
    }
    void VerifyPair(string root,string image,string settings)
    {
        Check(File.ReadAllText(Path.Combine(Target(root),host))==image && File.ReadAllText(Path.Combine(Target(root),profile))==settings,
            "Unexpected controller/profile contents in "+Path.GetFileName(root));
    }
    string Fixture(string label,bool staged=true)
    {
        var root=Path.Combine(workspace.FullName,label);
        WritePair(Target(root),oldHost,oldProfile);
        if(staged) {
            WritePair(Stage(root),newHost,newProfile);
            File.WriteAllText(Path.Combine(Stage(root),"manifest.json"),JsonSerializer.Serialize(manifest));
        }
        return root;
    }
    void Reject(string root)
    {
        try { NativeUpdate.Apply(root); }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException) {return;}
        throw new Exception("Unsafe update was accepted by "+Path.GetFileName(root));
    }
    void VerifyReceipt(string root)
    {
        using var receipt=JsonDocument.Parse(File.ReadAllBytes(Marker(root)));
        var r=receipt.RootElement;
        Check(string.Equals(r.GetProperty("hostSha256").GetString(),manifest.hostSha256,StringComparison.OrdinalIgnoreCase) &&
              string.Equals(r.GetProperty("profileSha256").GetString(),manifest.profileSha256,StringComparison.OrdinalIgnoreCase),
              "Receipt does not identify both installed files.");
    }
    string[] Backups(string root) => Directory.EnumerateFiles(Path.Combine(root,"runtime/updates"),"*",SearchOption.AllDirectories).Order().ToArray();
    void VerifyOriginalBackup(string root)
    {
        var files=Backups(root);
        Check(files.Any(p=>File.ReadAllText(p)==oldHost) && files.Any(p=>File.ReadAllText(p)==oldProfile),
            "Successful update did not retain both original files.");
    }
    try {
        var none=Fixture("unstaged",staged:false);
        NativeUpdate.Apply(none);
        VerifyPair(none,oldHost,oldProfile);
        Check(!File.Exists(Marker(none)),"Missing stage created a success receipt.");

        foreach(var bad in new[]{"wrong-digest","tampered-host","tampered-profile","extra-path"}) {
            var root=Fixture(bad);
            if(bad=="tampered-host") File.AppendAllText(Path.Combine(Stage(root),host),"changed");
            else if(bad=="tampered-profile") File.AppendAllText(Path.Combine(Stage(root),profile),"changed");
            else {
                var json=JsonSerializer.SerializeToNode(manifest)!.AsObject();
                if(bad=="wrong-digest") json["hostSha256"]=Hash("different controller");
                else json["destination"]="../unlisted";
                File.WriteAllText(Path.Combine(Stage(root),"manifest.json"),json.ToJsonString());
            }
            Reject(root);
            VerifyPair(root,oldHost,oldProfile);
            Check(!File.Exists(Marker(root)),"Rejected stage created a success receipt.");
        }

        foreach(var name in new[]{host,profile}) {
            var root=Fixture("locked-"+name);
            using(var readLock=new FileStream(Path.Combine(Target(root),name),FileMode.Open,FileAccess.Read,FileShare.Read)) {
                Reject(root);
                VerifyPair(root,oldHost,oldProfile);
                Check(!File.Exists(Marker(root)),"Locked file left a success receipt.");
            }
            NativeUpdate.Apply(root);
            VerifyPair(root,newHost,newProfile);
            VerifyReceipt(root);
            VerifyOriginalBackup(root);
            var saved=Backups(root);
            using(var readLock=new FileStream(Path.Combine(Target(root),host),FileMode.Open,FileAccess.Read,FileShare.Read)) {
                NativeUpdate.Apply(root);
                File.Delete(Marker(root));
                NativeUpdate.Apply(root);
            }
            VerifyReceipt(root);
            Check(Backups(root).SequenceEqual(saved),"Identical installed files generated new backups.");
            VerifyOriginalBackup(root);
        }

        foreach(var remaining in new[]{host,profile}) {
            var partial=Fixture("partially-installed-"+remaining);
            NativeUpdate.Apply(partial);
            // Reconstruct the on-disk state after one replacement, before the other file and the receipt.
            File.Delete(Marker(partial));
            File.WriteAllText(Path.Combine(Target(partial),remaining),remaining==host?oldHost:oldProfile);
            NativeUpdate.Apply(partial);
            VerifyPair(partial,newHost,newProfile);
            VerifyOriginalBackup(partial);
            VerifyReceipt(partial);
        }

        var blocked=Fixture("receipt-blocked");
        File.WriteAllText(Marker(blocked),"previous fixture receipt");
        using(var heldReceipt=new FileStream(Marker(blocked),FileMode.Open,FileAccess.Read,FileShare.Read)) {
            Reject(blocked);
            bool installed=File.ReadAllText(Path.Combine(Target(blocked),host))==newHost;
            VerifyPair(blocked,installed?newHost:oldHost,installed?newProfile:oldProfile);
            Check(File.ReadAllText(Marker(blocked))=="previous fixture receipt","Rejected receipt replacement forged success.");
        }
        NativeUpdate.Apply(blocked);
        VerifyPair(blocked,newHost,newProfile);
        VerifyOriginalBackup(blocked);
        VerifyReceipt(blocked);

        var linked=Fixture("linked-stage");
        var outsider=Path.Combine(workspace.FullName,"outside-the-installation");
        WritePair(outsider,newHost,newProfile);
        File.WriteAllText(Path.Combine(outsider,"manifest.json"),JsonSerializer.Serialize(manifest));
        Directory.Delete(Stage(linked),true);
        bool created=false;
        try {
            try { Directory.CreateSymbolicLink(Stage(linked),outsider);created=true; }
            catch(Exception ex) when(ex is UnauthorizedAccessException or IOException && (ex.HResult&0xffff) is 1 or 5 or 50 or 1314) {
                Console.WriteLine("SKIP update reparse fixture: creating a symbolic link is unavailable.");
            }
            if(created) {
                Reject(linked);
                VerifyPair(linked,oldHost,oldProfile);
                Check(!File.Exists(Path.Combine(outsider,"applied.json")) && File.ReadAllText(Path.Combine(outsider,host))==newHost,
                    "Update wrote through the staging-directory link.");
            }
        } finally { if(created) Directory.Delete(Stage(linked)); }
        Console.WriteLine("PASS native update files: absent stage, manifest confinement, payload integrity, locked pair, backups, repeat, partial recovery");
    } finally { workspace.Delete(true); }
}


// Cross-directory reopening uses a live process witness and its original ledger.
{
    var work = Directory.CreateTempSubdirectory("agentdesk-running-instance-");
    try
    {
        string root = Path.Combine(work.FullName, "original install");
        string image = Path.Combine(root, "release", "broker-v09", "AgentDesk.Broker.exe");
        string launcher = Path.Combine(root, "release", "launcher", "AgentDesk.Launcher.exe");
        string key = Path.Combine(root, "runtime", "pool", "bootstrap.token");
        string record = Path.Combine(root, "runtime", "launcher.json");
        foreach (string file in new[] { image, launcher, Path.ChangeExtension(launcher, ".dll"),
            Path.Combine(root, "release", "launcher", "AgentDesk.Launcher.runtimeconfig.json"), key })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, file == key ? new string('A', 64) : "fixture");
        }
        var born = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var valid = new JsonObject { ["pid"] = 7823, ["startedUtc"] = born,
            ["executable"] = image, ["url"] = "http://127.0.0.1:18231" };
        void Store(JsonObject value) => File.WriteAllText(record, value.ToJsonString());
        Store(valid);
        var result = RunningInstanceDiscovery.Resolve(image, 7823, born, "http://127.0.0.1:18231");
        Check(result.Root == root && result.Launcher == launcher, "Existing instance must retain its original root and launcher.");
        string originalKey = File.ReadAllText(key);
        foreach (var change in new Action<JsonObject>[] {
            o => o["pid"] = 7824,
            o => o["startedUtc"] = born.AddSeconds(1),
            o => o["executable"] = launcher,
            o => o["url"] = "http://127.0.0.1:18232"
        })
        {
            var modified = valid.DeepClone().AsObject(); change(modified); Store(modified);
            bool rejected = false;
            try { RunningInstanceDiscovery.Resolve(image, 7823, born, "http://127.0.0.1:18231"); }
            catch (IOException) { rejected = true; }
            Check(rejected && File.ReadAllText(record) == modified.ToJsonString(), "Unmatched instance registration must be preserved and rejected.");
            Check(File.ReadAllText(key) == originalKey, "Reopening must never rewrite credentials.");
        }
        Store(valid);
        File.Delete(launcher);
        bool missingRejected = false;
        try { RunningInstanceDiscovery.Resolve(image, 7823, born, "http://127.0.0.1:18231"); }
        catch (IOException) { missingRejected = true; }
        Check(missingRejected, "A missing original launcher must not create a new pool.");
        Console.WriteLine("PASS existing-instance original directory, PID, birth, binary, origin, credential preservation and missing launcher");
    }
    finally { work.Delete(true); }
}

// An authenticated legacy instance receives public UI files without a restart.
{
    var work = Directory.CreateTempSubdirectory("agentdesk-monitor-update-");
    try
    {
        string package = Path.Combine(work.FullName, "new"), old = Path.Combine(work.FullName, "original");
        string source = Path.Combine(package, "release", "broker-v09", "wwwroot");
        string image = Path.Combine(old, "release", "broker-v09", "AgentDesk.Broker.exe");
        string target = Path.Combine(Path.GetDirectoryName(image)!, "wwwroot");
        Directory.CreateDirectory(source); Directory.CreateDirectory(target); Directory.CreateDirectory(Path.Combine(old, "runtime", "pool"));
        File.WriteAllText(Path.Combine(old, "VERSION"), "0.10.0-rc.2");
        File.WriteAllText(Path.Combine(old, "runtime", "pool", "bootstrap.token"), "private-fixture-key");
        File.WriteAllText(Path.Combine(old, "runtime", "pool", "pool.json"), "retained-pool");
        File.WriteAllText(image, "retained-broker");
        string index = Path.Combine(target, "index.html");
        File.WriteAllText(index, "old-monitor");
        foreach (string name in MonitorUpdate.Assets)
            File.WriteAllText(Path.Combine(source, name), name == "index.html"
                ? "<head><link href=\"/monitor.css\"><script src=\"/monitor.js\"></script></head><img src=\"/agentdesk-symbol.png\">"
                : "public-new-" + name);
        void Manifest(string version) => File.WriteAllText(Path.Combine(package, "release-manifest.json"), JsonSerializer.Serialize(new {
            version, files = MonitorUpdate.Assets.Select(name => new { path = "release/broker-v09/wwwroot/" + name,
                size = new FileInfo(Path.Combine(source,name)).Length,
                sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(source,name)))) })
        }));
        void Reject(Func<bool> witness)
        {
            bool rejected = false;
            try { MonitorUpdate.Apply(package, old, image, witness); } catch (IOException) { rejected = true; }
            Check(rejected && File.ReadAllText(index) == "old-monitor", "Failed refresh changed the active monitor.");
        }
        Manifest("0.10.0-rc.3");
        File.AppendAllText(Path.Combine(source,"monitor.js"), "tampered");
        Reject(() => true);
        Manifest("0.10.0-rc.3");
        Reject(() => false);
        int checks = 0;
        Reject(() => ++checks == 1);
        using (var locked = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.Read)) Reject(() => true);
        Check(MonitorUpdate.Apply(package, old, image, () => true), "Monitor refresh was not applied.");
        string current = File.ReadAllText(index);
        Check(current.Contains("agentdesk-ui-release\" content=\"0.10.0-rc.3"), "Active UI release was not stamped.");
        Check(current.Contains("/ui-") && !current.Contains("src=\"/monitor.js\""), "Assets must have new URLs before the index switches.");
        var backups = Directory.GetFiles(Path.Combine(old,"runtime"), "monitor-backup-*.html");
        Check(backups.Length == 1 && File.ReadAllText(backups[0]) == "old-monitor", "Original monitor backup is missing.");
        Check(!MonitorUpdate.Apply(package, old, image, () => true) && File.ReadAllText(index) == current, "Repeated update must be idempotent.");
        Manifest("0.10.0-rc.2");
        Check(!MonitorUpdate.Apply(package, old, image, () => true), "An older package must not downgrade the active UI.");
        Check(File.ReadAllText(image) == "retained-broker" &&
              File.ReadAllText(Path.Combine(old,"runtime","pool","bootstrap.token")) == "private-fixture-key" &&
              File.ReadAllText(Path.Combine(old,"runtime","pool","pool.json")) == "retained-pool", "Public UI refresh changed application state.");
        Console.WriteLine("PASS monitor refresh: manifest tampering, lost binding, locked index, staged URLs, atomic activation, original backup, repeat, no downgrade, retained state");
    }
    finally { work.Delete(true); }
}
