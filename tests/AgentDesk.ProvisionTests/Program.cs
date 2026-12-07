using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDesk.Broker;
using AgentDesk.Core;

static class ProvisionTests
{
    const string OutMarker="inherited stdout from grandchild";
    const string ErrMarker="inherited stderr from grandchild";
    const string Diagnostic="deployment_not_ready: 尚未准备好";
    const string StdoutDiagnostic="seat_identity_mismatch: 原工位身份已变化";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding=new UTF8Encoding(false);
        if (args.Length>0) return await RunFixture(args);
        await WakeCommandContract();
        await ExperimentalGateContract();
        await InheritedPipes(0);
        await InheritedPipes(29);
        await CancelWithoutKilling();
        return 0;
    }

    static async Task WakeCommandContract()
    {
        var root=Path.Combine(Path.GetTempPath(),"AgentDesk-command-layout");
        var executable=Path.Combine(root,"backend","release-v06","MultiSessionSeatHost.exe");
        var directory=Path.Combine(root,"runtime","pool");
        var taskId=Guid.NewGuid().ToString("N");
        var attempt=Guid.NewGuid().ToString("N");
        var work=new ProvisionContext(false,4,"old-operator-identity",1280,800,false)
            { WakeTaskId=taskId, WakeAttemptId=attempt };
        Check(TaskWakeCommand.Unavailable(6,executable,directory)==null,"Installed v06 pair rejected.");
        Check(TaskWakeCommand.Unavailable(6,executable,root)!=null,"Custom state directory authorized.");
        Check(TaskWakeCommand.Unavailable(5,executable,directory)!=null,"Old native helper admitted task wake.");
        Check(TaskWakeCommand.Unavailable(6,Path.Combine(root,"other.exe"),directory)!=null,"Arbitrary helper admitted task wake.");
        var command=new ProcessStartInfo(executable);
        TaskWakeCommand.AddArguments(command,work,6);
        Check(command.ArgumentList.SequenceEqual(new[]{"--task-wake","--wake-task-id",taskId,"--wake-attempt-id",attempt}),
            "Cold wake leaked operator recovery arguments or lost task ownership.");
        foreach (var rejected in new[] { work with { OperatorRequested=true },work with { VerifyOnly=true },
            work with { UnlockOnly=true },work with { WakeTaskId=null },work with { WakeAttemptId="stale" } })
        {
            var invalid=new ProcessStartInfo(executable);
            bool denied=false;
            try { TaskWakeCommand.AddArguments(invalid,rejected,6); } catch(InvalidOperationException) { denied=true; }
            Check(denied && invalid.ArgumentList.Count==0,"Invalid task wake reached the launcher.");
        }
        Console.WriteLine("PASS scoped v06 task startup arguments, exact installation state and non-launch modes");
        int attempted=0;
        var receipt=CheckWakeReceipt(attempt);
        List<(string? Error,WakeReceipt? Receipt)> completions=[];
        Task<WakeReceipt?> Launch(CancellationToken _) { attempted++; return Task.FromResult<WakeReceipt?>(receipt); }
        Task Finish(string? error,WakeReceipt? confirmed,CancellationToken _) { completions.Add((error,confirmed)); return Task.CompletedTask; }
        await TaskWakeCommand.ExecuteAsync(work with { VerifyOnly=true },default,()=>"disabled",Launch,Finish);
        await TaskWakeCommand.ExecuteAsync(work with { UnlockOnly=true },default,()=>null,Launch,Finish);
        await TaskWakeCommand.ExecuteAsync(work,default,()=>"disabled",Launch,Finish);
        await TaskWakeCommand.ExecuteAsync(work,default,()=>null,Launch,Finish);
        Check(attempted==1 && completions.SequenceEqual(new (string?,WakeReceipt?)[]{(null,null),(null,null),("disabled",null),(null,receipt)}),
            "A verify/unlock/disabled task launched a helper or lost its correct completion result.");
        using var cancel=new CancellationTokenSource();
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late=new TaskCompletionSource<WakeReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run=TaskWakeCommand.ExecuteAsync(work,cancel.Token,()=>null,_=>{started.SetResult(); return late.Task;},Finish);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancel.Cancel();
        late.SetResult(receipt);
        await run.WaitAsync(TimeSpan.FromSeconds(2));
        Check(completions.Count==4,"Cancelled task published a late startup callback.");
        await TaskWakeCommand.ExecuteAsync(work,default,()=>null,_=>Task.FromResult<WakeReceipt?>(null),Finish);
        Check(completions[4].Error!=null && completions[4].Receipt==null,"Cold launch accepted missing native receipt.");
        var delayed=new TaskCompletionSource<WakeReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken helperToken=default;
        await TaskWakeCommand.ExecuteAsync(work,default,()=>null,ct=>{helperToken=ct;return delayed.Task;},Finish,
            TimeSpan.FromMilliseconds(40)).WaitAsync(TimeSpan.FromSeconds(3));
        Check(helperToken.IsCancellationRequested && completions.Count==6 && completions[5].Error!=null &&
            completions[5].Receipt==null,"Cold timeout did not release the worker with an explicit error.");
        delayed.SetResult(receipt);
        Check(completions.Count==6,"A late receipt was published after the deadline.");
        Console.WriteLine("PASS read-only, unlock-only and disabled branches; cancelled late helper result discarded");
    }

    sealed class SelfTestFakeBackend : ISeatBackend
    {
        public Dictionary<string, BackendInfo> Infos { get; } = [];
        public bool FailFrame { get; set; }
        public Task<BackendInfo> ProbeAsync(SeatConfig seat) =>
            Infos.TryGetValue(seat.Id, out var info) ? Task.FromResult(info) : throw new IOException("offline");
        public Action? DuringVerification { get; set; }
        public Task<BackendInfo> VerifyReadyAsync(SeatConfig seat, string expectedIdentity)
        {
            if (FailFrame) throw new DeskException(409, "capture_failed", "FIXTURE-PRIVATE-PATH");
            DuringVerification?.Invoke();
            var info = Infos[seat.Id];
            if (info.Identity != expectedIdentity) throw new IOException("changed identity");
            return Task.FromResult(info);
        }
        public Task<JsonElement> CallAsync(SeatConfig seat, string expectedIdentity, string action, JsonElement args) =>
            throw new Exception("The host self-test must use native read-only readiness verification.");
        public Task ReleaseAsync(SeatConfig seat, string expectedIdentity) =>
            throw new Exception("The host self-test must not release another task's input.");
        public Task CleanupAsync(SeatConfig seat, string expectedIdentity, string taskId, IReadOnlyList<OwnedApp> apps) => Task.CompletedTask;
    }

    static async Task ExperimentalGateContract()
    {
        var root = Directory.CreateTempSubdirectory("AgentDesk-expgate-");
        try
        {
            string backendDir = Path.Combine(root.FullName, "backend");
            string poolDir = Path.Combine(root.FullName, "pool");
            string receiptPath = Path.Combine(root.FullName, "receipt", "experimental-verification.json");
            Directory.CreateDirectory(backendDir);
            string wrapper = Path.Combine(backendDir, "TermWrap.dll");
            string termsrvPath = Path.Combine(root.FullName, "termsrv.dll");
            string hashA = new('A', 64), hashB = new('B', 64);
            string liveTermsrvHash = hashA;
            string preparedAt = DateTimeOffset.UtcNow.AddDays(-2).AddMinutes(5).ToString("O");
            string installBoot = DateTimeOffset.UtcNow.AddDays(-2).ToString("O");
            string revalidatedAt = DateTimeOffset.UtcNow.AddDays(-1).ToString("O");

            string statePath = Path.Combine(backendDir, "state.json");
            string? service = wrapper;
            bool trusted = true, settingsMatch = true;
            var firstInspection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool initialInspection = true;
            File.WriteAllText(statePath, JsonSerializer.Serialize(new
            {
                version = 1,
                status = "InstalledPendingReboot",
                installMode = "experimental",
                userOptedExperimental = true,
                acceptanceStatus = "pending_local_selftest",
                preparedAt,
                boot = installBoot,
                termsrvHash = hashA,
                actualTermsrvHash = hashA,
                osBuild = "10.0.26200.7840 FIXTURE-PRIVATE-REGISTRY",
                termsrvFileVersion = "10.0.26100.9949",
                componentVersion = "FIXTURE-PRIVATE-COMPONENT",
                wrapper
            }));

            var gate = new ExperimentalGate(
                enabled: true,
                backendDir: backendDir,
                systemTermsrvPath: termsrvPath,
                receiptPath: receiptPath,
                setupExecutable: null,
                readServiceDll: () => service,
                readFileHash: p =>
                {
                    if (p.EndsWith("TermWrap.dll", StringComparison.OrdinalIgnoreCase)) return ExperimentalGate.TermWrapHash;
                    if (p.EndsWith("Zydis.dll", StringComparison.OrdinalIgnoreCase)) return ExperimentalGate.ZydisHash;
                    return liveTermsrvHash;
                },
                readFileVersion: _ => "10.0.26100.9949 FIXTURE-PRIVATE-METADATA",
                inspectDeployment: (mode, hash) => initialInspection ? firstInspection.Task
                    : Task.FromResult(trusted && mode == "experimental" && hash == hashA),
                liveSettingsMatch: () => settingsMatch);

            Check(gate.AllocationGateReason(2) != null && JsonSerializer.Serialize(gate.Snapshot(2)).Contains("configuration_blocked"),
                "While full inspection is pending the broker must still serve its state and block task use.");
            initialInspection = false;
            firstInspection.SetResult(true);
            // InspectSafelyAsync resumes asynchronously after the test helper is released.
            Check(SpinWait.SpinUntil(() => JsonSerializer.Serialize(gate.ExportDetails(2)).Contains("\"selfTestStatus\":\"pending\""), 3000),
                "Completing the matching host inspection must activate the experimental self-test path.");
            var initialReport = JsonSerializer.Serialize(gate.ExportDetails(2));
            Check(initialReport.Contains("10.0.26200.7840") && initialReport.Contains("TermWrap v0.7") &&
                !initialReport.Contains("FIXTURE-PRIVATE"), "Version metadata leaked unapproved text into the report or prompt.");
            Check(gate.AllocationGateReason(2) != null, "Experimental gate must pause task allocation before local self-test.");
            var fake = new SelfTestFakeBackend();
            var configs = new[] { new SeatConfig("seat-01", "http://127.0.0.1:18001"), new SeatConfig("seat-02", "http://127.0.0.1:18002") };
            using var pool = new Pool(poolDir, configs, fake, capacityAllocationGate: gate.AllocationGateReason, capacityHostCompatibility: gate.Snapshot);
            string sid = "S-1-5-21-1-2-3-1001";
            int parent = 1;
            string[] caps = ["screenshot", "mouse_click", "keyboard_type"];

            BackendInfo Seat(string id, int session, int pid, long ticks) =>
                new($"{id}/{sid}/{parent}/{session}/{pid}/{ticks}", session, 1280, 800, caps, ControllerPid: pid + 100,
                    AgentPid: pid, AgentStartUtcTicks: ticks, ControllerInstance: "stable-" + pid);
            fake.Infos["seat-01"] = Seat("seat-01", 2, 2101, 638712864000000001);
            await pool.RefreshAsync();
            await gate.RunSelfTestAsync(pool, fake.VerifyReadyAsync, parent, sid, "single");
            Check(gate.AllocationGateReason(2) != null, "An explicit single-seat probe cannot open a two-seat pool.");
            await pool.SettingsAsync(1, null, null);
            await gate.RunSelfTestAsync(pool, fake.VerifyReadyAsync, parent, sid);
            Check(gate.AllocationGateReason(1) == null, "A one-seat pool can be accepted after proving its own capacity.");
            await pool.SettingsAsync(2, null, null);
            Check(gate.AllocationGateReason(2) != null && JsonSerializer.Serialize(gate.Snapshot(2)).Contains("capacity_pending"),
                "Expanding the pool must re-lock a smaller verified capacity.");
            var queuedTask = pool.Acquire(new("c", "agent", "Waiting task"));
            Check(queuedTask.GetProperty("status").GetString() == "queued", "Task must stay queued while capacity is unverified.");

            async Task Reject(string reason)
            {
                try { await gate.RunSelfTestAsync(pool, fake.VerifyReadyAsync, parent, sid); }
                catch (DeskException ex) when (ex.Code == "selftest_failed")
                {
                    Check(gate.AllocationGateReason(2) != null, reason);
                    return;
                }
                throw new Exception(reason);
            }

            fake.FailFrame = true;
            await Reject("A native readiness failure must revoke earlier successful evidence.");
            Check(!JsonSerializer.Serialize(gate.ExportDetails(2)).Contains("FIXTURE-PRIVATE-PATH"), "Raw errors leaked in exported diagnostics.");
            fake.FailFrame = false;

            fake.Infos["seat-02"] = Seat("seat-02", parent, 2102, 638712864000000002);
            await pool.RefreshAsync();
            await Reject("The main session must never be accepted.");
            // 2. Duplicate WTS session fails self-test and records failure
            fake.Infos["seat-02"] = Seat("seat-02", 2, 2102, 638712864000000002);
            await pool.RefreshAsync();
            bool duplicateRejected = false;
            try { await gate.RunSelfTestAsync(pool, fake.VerifyReadyAsync, parent, sid); }
            catch (DeskException ex) when (ex.Code == "selftest_failed") { duplicateRejected = true; }
            Check(duplicateRejected && gate.AllocationGateReason(2) != null, "Duplicate WTS session must fail experimental self-test.");

            // 3. Two distinct WTS sessions pass self-test -> unlocks allocation while keeping experimental badge!
            fake.Infos["seat-02"] = Seat("seat-02", 3, 2102, 638712864000000002);
            await pool.RefreshAsync();
            string savedState = File.ReadAllText(statePath);
            void RewriteState(string key, string value)
            {
                var state = JsonNode.Parse(savedState)!.AsObject();
                state[key] = value;
                File.WriteAllText(statePath, state.ToJsonString());
            }
            fake.DuringVerification = () => RewriteState("revalidatedAt", revalidatedAt);
            await Reject("A self-test must not write a passing receipt for a different registration.");
            fake.DuringVerification = null;
            Check(gate.AllocationGateReason(2) != null, "Changed registration must remain pending.");
            File.WriteAllText(statePath, savedState);
            await gate.RunSelfTestAsync(pool, fake.VerifyReadyAsync, parent, sid);
            Check(gate.AllocationGateReason(2) == null, "Two distinct verified sessions must unlock experimental allocation gate.");
            Check(pool.Status(queuedTask.GetProperty("taskId").GetString()!, queuedTask.GetProperty("leaseToken").GetString()!)
                .GetProperty("status").GetString() == "running", "Queued task must start immediately after self-test passes.");
            var snapJson = JsonSerializer.Serialize(gate.Snapshot(2));
            Check(snapJson.Contains("\"mode\":\"experimental\"") && snapJson.Contains("\"selfTestStatus\":\"passed\""),
                "Passed experimental host must preserve experimental badge.");

            // 4. Sanitized export excludes personal SID
            var exportJson = JsonSerializer.Serialize(gate.ExportDetails(2));
            Check(!exportJson.Contains(sid), "Sanitized compatibility export leaked user SID.");

            // 5. Windows Update changes termsrv.dll hash -> immediately re-gates with drift_detected!
            liveTermsrvHash = hashB;
            // Force refresh through ExportDetails (calls Refresh(force: true))
            var driftExport = JsonSerializer.Serialize(gate.ExportDetails(2));
            Check(driftExport.Contains("\"driftDetected\":true") && gate.AllocationGateReason(2) != null,
                "Windows Update termsrv.dll drift must invalidate experimental self-test and re-gate allocation.");

            liveTermsrvHash = hashA;
            string receiptJson = File.ReadAllText(receiptPath);
            var broken = JsonNode.Parse(receiptJson)!.AsObject();
            broken["singleSeatVerified"] = false;
            File.WriteAllText(receiptPath, broken.ToJsonString());
            gate.ExportDetails(2);
            Check(gate.AllocationGateReason(2) != null, "A contradictory passed receipt must stay locked.");
            File.WriteAllText(receiptPath, receiptJson);
            RewriteState("revalidatedAt", revalidatedAt);
            gate.ExportDetails(2);
            Check(gate.AllocationGateReason(2) != null, "An earlier registration's locally passed receipt must not replay.");

            void MustBlock(string message)
            {
                gate.ExportDetails(2);
                Check(gate.AllocationGateReason(2) != null, message);
            }
            File.WriteAllText(statePath, savedState);
            settingsMatch = false;
            MustBlock("Changed registry settings must close an existing experimental gate.");
            settingsMatch = true;
            trusted = false;
            MustBlock("A declined install inspection must block task allocation.");
            trusted = true;
            File.WriteAllText(statePath, "{");
            MustBlock("Malformed install state was allowed.");
            File.Delete(statePath);
            MustBlock("Missing wrapped install state was allowed.");
            service = termsrvPath;
            MustBlock("A provider switch must not turn an active wrapped installation into a clean native host.");
            service = null;
            MustBlock("An unreadable provider was treated as a clean host.");
            Console.WriteLine("PASS experimental gate: capacity, parent/duplicate session, failed readiness, receipt binding, changed provider/state and update drift");
        }
        finally { root.Delete(true); }
    }

    static WakeReceipt CheckWakeReceipt(string attempt)
    {
        const string seat="seat-01";
        const string date="2026-12-06T19:21:37.1112223+03:00";
        var doc=JsonSerializer.SerializeToNode(new{ready=true,reused=false,seatId=seat,sessionId=9,
            controllerPid=101,agentPid=202,agentStartedAtUtc=date,taskWakeAttemptId=attempt})!.AsObject();
        var receipt=TaskWakeCommand.ReadReceipt(doc.ToJsonString(),false,seat,attempt);
        var ticks=new DateTimeOffset(2026,12,6,16,21,37,TimeSpan.Zero).AddTicks(1112223).UtcTicks;
        Check(receipt==new WakeReceipt(seat,attempt,9,101,202,ticks),"Native receipt time or identity changed in transit.");
        void Rejected(string data,bool truncated=false)
        {
            try { TaskWakeCommand.ReadReceipt(data,truncated,seat,attempt); }
            catch(InvalidDataException ex) {
                Check(!ex.Message.Contains("FIXTURE-CONFIDENTIAL"),"Native stdout leaked into an error.");
                return;
            }
            throw new Exception("Invalid or mismatched native cold-start receipt was accepted.");
        }
        foreach(var pair in new (string,JsonNode?)[] {("ready",false),("reused",true),("seatId","seat-02"),
            ("sessionId",0),("controllerPid",-1),("agentPid",101),("agentPid","202"),("taskWakeAttemptId",Guid.NewGuid().ToString("N")),
            ("agentStartedAtUtc","2026-12-06T16:21:37"),("agentStartedAtUtc","FIXTURE-CONFIDENTIAL")})
        {
            var changed=doc.DeepClone().AsObject(); changed[pair.Item1]=pair.Item2; Rejected(changed.ToJsonString());
        }
        var json=doc.ToJsonString();
        Rejected(json,true);
        Rejected("FIXTURE-CONFIDENTIAL\n"+json);
        Rejected(json+"\n{}");
        Rejected(json.Replace("\"ready\":true","\"ready\":false,\"ready\":true",StringComparison.Ordinal));
        var missing=doc.DeepClone().AsObject(); missing.Remove("controllerPid"); Rejected(missing.ToJsonString());
        Console.WriteLine("PASS native receipt identity, timezone-normalized ticks, incomplete/truncated/ambiguous output denied");
        return receipt;
    }

    static ProcessStartInfo Self(bool redirect,params string[] args)
    {
        var info=new ProcessStartInfo(Environment.ProcessPath!) {
            UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
            RedirectStandardOutput=redirect,RedirectStandardError=redirect
        };
        if (redirect) {
            info.StandardOutputEncoding=Encoding.UTF8;
            info.StandardErrorEncoding=Encoding.UTF8;
        }
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    static async Task<int> RunFixture(string[] args)
    {
        string dir=args[1];
        if (args[0]=="--descendant") {
            // These markers must travel through the parent's original stdout and stderr pipes.
            Console.Out.WriteLine(OutMarker);
            Console.Error.WriteLine(ErrMarker);
            Signal(dir,"child-ready",Environment.ProcessId.ToString());
            await WaitFile(Path.Combine(dir,"stop"),TimeSpan.FromSeconds(20));
            Signal(dir,"child-done","done");
            return 0;
        }
        if (args[0]=="--wait-helper") {
            Signal(dir,"helper-ready","ready");
            await WaitFile(Path.Combine(dir,"stop"),TimeSpan.FromSeconds(20));
            return 0;
        }
        if (args[0]!="--launcher") throw new ArgumentException("Unknown test mode.");
        // More than the kernel buffer on each pipe. A reader waiting for EOF before starting the
        // other stream will deadlock here. Final Unicode diagnostics must survive truncation.
        Console.Out.WriteLine(new string('o',192*1024));
        Console.Error.WriteLine(new string('e',192*1024));
        var start=Self(false,"--descendant",dir);
        // Selecting STARTF_USESTDHANDLES supplies the inherited stdout/stderr on Windows even
        // when the test runs from a windowless host. Only the unused stdin gets a new pipe.
        start.RedirectStandardInput=true;
        using var child=Process.Start(start) ?? throw new IOException("Cannot start test descendant.");
        await WaitFile(Path.Combine(dir,"child-ready"),TimeSpan.FromSeconds(8));
        Console.Out.WriteLine(StdoutDiagnostic);
        Console.Error.WriteLine(Diagnostic);
        return int.Parse(args[2]);
    }

    static async Task InheritedPipes(int code)
    {
        var directory=Directory.CreateTempSubdirectory("AgentDesk-pipe-test-");
        string dir=directory.FullName;
        using var helper=Process.Start(Self(true,"--launcher",dir,code.ToString())) ?? throw new IOException("Cannot start test helper.");
        using var watchdog=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var collected=ProvisionOutput.CollectAsync(helper,watchdog.Token);
            await helper.WaitForExitAsync(watchdog.Token);
            var result=await collected.WaitAsync(TimeSpan.FromSeconds(2));
            Check(result.ExitCode==code,"Lost the exit code of the original launcher.");
            Check(result.StandardOutput.Contains(OutMarker) && result.StandardError.Contains(ErrMarker),
                "The grandchild did not inherit both original output handles.");
            Check(result.StandardError.Contains(Diagnostic) && result.StandardOutput.Contains(StdoutDiagnostic),"Lost final Unicode diagnostic.");
            Check(result.StandardOutput.Length<40*1024 && result.StandardError.Length<40*1024,"Unbounded diagnostics.");
            Check(result.StandardOutputTruncated,"Overflowed stdout was reported as a complete document.");
            int pid=int.Parse(await File.ReadAllTextAsync(Path.Combine(dir,"child-ready")));
            using var child=Process.GetProcessById(pid);
            Check(!child.HasExited,"Collection killed or waited for the test descendant.");
            Console.WriteLine($"PASS helper exit {code}, both inherited pipes stayed open, bounded diagnostics retained");
        }
        finally
        {
            File.WriteAllText(Path.Combine(dir,"stop"),"stop");
            if (File.Exists(Path.Combine(dir,"child-ready"))) await WaitFile(Path.Combine(dir,"child-done"),TimeSpan.FromSeconds(4));
            if (!helper.HasExited) await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            RemoveTestFiles(directory);
        }
    }

    static async Task CancelWithoutKilling()
    {
        var directory=Directory.CreateTempSubdirectory("AgentDesk-cancel-test-");
        string dir=directory.FullName;
        using var helper=Process.Start(Self(true,"--wait-helper",dir)) ?? throw new IOException("Cannot start cancellation fixture.");
        using var cancel=new CancellationTokenSource();
        try
        {
            var collected=ProvisionOutput.CollectAsync(helper,cancel.Token);
            await WaitFile(Path.Combine(dir,"helper-ready"),TimeSpan.FromSeconds(6));
            cancel.Cancel();
            try {
                await collected.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("Collection ignored cancellation.");
            } catch(OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(!helper.HasExited,"Cancelling collection killed the original helper.");
            Console.WriteLine("PASS cancelled observation left the helper running");
        }
        finally
        {
            File.WriteAllText(Path.Combine(dir,"stop"),"stop");
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            RemoveTestFiles(directory);
        }
    }

    static async Task WaitFile(string path,TimeSpan timeout)
    {
        var clock=Stopwatch.StartNew();
        while (!File.Exists(path)) {
            if (clock.Elapsed>timeout) throw new TimeoutException("Timed out waiting for "+Path.GetFileName(path));
            await Task.Delay(20);
        }
    }

    static void Signal(string directory,string name,string content)
    {
        string path=Path.Combine(directory,name);
        File.WriteAllText(path+".tmp",content);
        File.Move(path+".tmp",path);
    }

    static void RemoveTestFiles(DirectoryInfo directory)
    {
        foreach (string name in new[]{"stop","child-ready","child-done","helper-ready"})
            File.Delete(Path.Combine(directory.FullName,name));
        directory.Delete();
    }

    static void Check(bool condition,string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
