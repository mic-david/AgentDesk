using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AiDesktopSeat.Core;
using AgentDesk.Core;
using Microsoft.Win32.SafeHandles;

namespace AiDesktopSeat;

internal static class OrphanRecovery
{
    internal sealed record Receipt(string Seat, string Sid, int Parent, int Session, int Pid, long Started, string Identity);
    private sealed record Reservation(string Owner, long Generation, string Identity);

    // A reconnect preserves every desktop. Authorize it only from the current
    // broker reservation, never from a CLI session number alone.
    internal static void VerifyReconnectReservation(string selected, OperatorRecovery previous, int parent, string sid)
    {
        using var broker = PinBroker(parent, sid);
        CheckBrokerRegistration(broker);
        var (records, _) = Registrations(selected, sid, parent);
        if (!records.TryGetValue(selected, out var record) || previous.Session != record.Session ||
            previous.Pid != record.Pid || previous.Started?.UtcTicks != record.Started)
            throw Block("工位登记或接管预约已变化，已保留原会话，请刷新后重试。");
    }


    private static InvalidOperationException Block(string detail) =>
        new("existing_session_needs_reconnect: " + detail);

    private static string? String(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    private static bool IsNull(JsonElement obj, string key) =>
        obj.TryGetProperty(key,out var item) && item.ValueKind==JsonValueKind.Null;

    internal static Receipt? ReadReceipt(string key, JsonElement value, string sid, int parent)
    {
        if (!SeatAddress.TryNumber(key, out _) || String(value,"id") != key ||
            !IsNull(value,"taskId") || !IsNull(value,"reservedTaskId") || !IsNull(value,"manualOwner") ||
            !IsNull(value,"nativeLogin") || !IsNull(value,"nativeLoginOwner")) return null;
        string? identity = String(value,"lastIdentity");
        string[] fields = identity?.Split('/') ?? [];
        if (fields.Length != 6 || fields[0] != key || fields[1] != sid ||
            !int.TryParse(fields[2],out int registeredParent) || registeredParent != parent ||
            !int.TryParse(fields[3],out int session) || session <= 0 || session == parent ||
            !value.TryGetProperty("lastSessionId",out var child) || !child.TryGetInt32(out int last) || last != session ||
            !int.TryParse(fields[4],out int pid) || pid <= 0 ||
            !long.TryParse(fields[5],out long started) || started <= 0 || started > DateTimeOffset.UtcNow.UtcTicks) return null;
        return new(key, sid, parent, session, pid, started, identity!);
    }

    internal static bool Matches(Receipt r, AgentHelloInfo hello) =>
        hello.UserSid == r.Sid && hello.IsRemoteSession && hello.ProcessId == r.Pid &&
        hello.SessionId == r.Session && hello.StartedAtUtc.UtcTicks == r.Started;

    internal static bool AvailablePeer(JsonElement seat, string operatorOwner)
    {
        if (!seat.TryGetProperty("operatorSetup",out var reserved)) return false;
        return reserved.ValueKind==JsonValueKind.True && String(seat,"setupStatus")=="waiting_setup" &&
            String(seat,"setupOwner")==operatorOwner;
    }

    internal static string PoolPath()
    {
        // The shipped broker and controller share one application root. Never accept a caller-supplied ledger.
        var release = new DirectoryInfo(AppContext.BaseDirectory);
        var app = release.Parent?.Parent;
        if (!(release.Name.Equals("release",StringComparison.OrdinalIgnoreCase) || release.Name.Equals("release-v04",StringComparison.OrdinalIgnoreCase) ||
              release.Name.Equals("release-v05",StringComparison.OrdinalIgnoreCase) || release.Name.Equals("release-v06",StringComparison.OrdinalIgnoreCase) ||
              release.Name.Equals("release-v09",StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(release.Parent?.Name,"backend",StringComparison.OrdinalIgnoreCase) || app == null)
            throw Block("无法定位当前 AgentDesk 安装的工位登记，已保留旧会话。");
        return Path.Combine(app.FullName,"runtime","pool","pool.json");
    }

    private static (Dictionary<string,Receipt> Seats, Reservation Reservation) Registrations(string selected, string sid, int parent)
    {
        using var stream = new FileStream(PoolPath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = JsonDocument.Parse(stream);
        var seats = doc.RootElement.GetProperty("seats");
        var row = seats.GetProperty(selected);
        string? owner = String(row,"setupOwner"), expected = String(row,"previousSetupIdentity");
        if (!row.TryGetProperty("operatorSetup",out var manual) || manual.ValueKind != JsonValueKind.True ||
            String(row,"setupStatus") != "starting" || string.IsNullOrWhiteSpace(owner) ||
            expected == null || expected != String(row,"lastIdentity"))
            throw Block("原工位没有当前操作员发起的恢复请求。请回到 AgentDesk 重新选择。");
        var records = new Dictionary<string,Receipt>(StringComparer.Ordinal);
        var busy = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in doc.RootElement.GetProperty("tasks").EnumerateObject())
        {
            if (String(task.Value,"status") is "completed" or "ended") continue;
            if (IsNull(task.Value,"seatId")) continue;
            string? assigned=String(task.Value,"seatId");
            if (assigned==null) throw Block("任务登记中存在未知的工位归属。");
            busy.Add(assigned);
        }
        foreach (var prop in seats.EnumerateObject())
        {
            if (busy.Contains(prop.Name) || prop.Name != selected && !AvailablePeer(prop.Value,owner)) continue;
            if (ReadReceipt(prop.Name, prop.Value, sid, parent) is { } r) records.Add(prop.Name,r);
        }
        if (records.Values.Select(r=>r.Session).Distinct().Count()!=records.Count ||
            records.Values.Select(r=>r.Pid).Distinct().Count()!=records.Count)
            throw Block("工位登记中存在重复身份，已保留旧会话。");
        return (records, new(owner,row.GetProperty("leaseGeneration").GetInt64(),expected));
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool ProcessIdToSessionId(int pid, out uint session);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("kernel32.dll",SetLastError=true)]
    internal static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("advapi32.dll",SetLastError=true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public UIntPtr Heap;
        public uint Module, Threads, ParentPid;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=260)] public string FileName;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int count);

    internal static void CheckBrokerRegistration(SafeProcessHandle broker)
    {
        var runtime=new FileInfo(PoolPath()).Directory!.Parent!;
        using var input=new FileStream(Path.Combine(runtime.FullName,"launcher.json"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var doc=JsonDocument.Parse(input);
        var record=doc.RootElement;
        int capacity=32768;
        var path=new StringBuilder(capacity);
        if (WaitForSingleObject(broker,0)!=258 || GetProcessId(broker)!=record.GetProperty("pid").GetUInt32() ||
            !QueryFullProcessImageNameW(broker,0,path,ref capacity) ||
            !string.Equals(Path.GetFullPath(record.GetProperty("executable").GetString()!),path.ToString(),StringComparison.OrdinalIgnoreCase) ||
            !GetProcessTimes(broker,out long created,out _,out _,out _) ||
            DateTime.FromFileTimeUtc(created)!=record.GetProperty("startedUtc").GetDateTimeOffset().UtcDateTime)
            throw Block("AgentDesk 服务登记已更换，原恢复请求失效。");
    }

    private static int ParentPid(int child)
    {
        using var snapshot=CreateToolhelp32Snapshot(2,0);
        var entry=new ProcessEntry { Size=(uint)Marshal.SizeOf<ProcessEntry>(), FileName="" };
        bool found=Process32FirstW(snapshot,ref entry);
        while (found && entry.Pid!=child) found=Process32NextW(snapshot,ref entry);
        if (!found) throw Block("无法核实当前恢复操作的 AgentDesk 服务。");
        return checked((int)entry.ParentPid);
    }

    internal static SafeProcessHandle PinBroker(int parent,string sid,bool viaHelper=false)
    {
        int pid=ParentPid(Environment.ProcessId);
        var earliestDescendant=Process.GetCurrentProcess().StartTime.ToUniversalTime();
        using var helper=viaHelper?OpenProcess(0x00101000,false,pid):null;
        if (helper!=null)
        {
            int capacity=32768;
            var path=new StringBuilder(capacity);
            if (helper.IsInvalid || WaitForSingleObject(helper,0)!=258 || !QueryFullProcessImageNameW(helper,0,path,ref capacity) ||
                !string.Equals(path.ToString(),Environment.ProcessPath,StringComparison.OrdinalIgnoreCase) ||
                !ProcessIdToSessionId(pid,out uint session) || session!=parent || !GetProcessTimes(helper,out long born,out _,out _,out _) ||
                DateTime.FromFileTimeUtc(born)>earliestDescendant || !OpenProcessToken(helper,8,out var helperToken))
                throw Block("无法核实启动当前控制器的工位助手。");
            using (helperToken) using (var helperUser=new WindowsIdentity(helperToken.DangerousGetHandle()))
                if (helperUser.User?.Value!=sid) throw Block("任务助手账户不同。");
            earliestDescendant=DateTime.FromFileTimeUtc(born);
            pid=ParentPid(pid);
        }
        var process=OpenProcess(0x00101000,false,pid);
        try
        {
            int capacity=32768;
            var path=new StringBuilder(capacity);
            if (process.IsInvalid || !QueryFullProcessImageNameW(process,0,path,ref capacity) ||
                !ProcessIdToSessionId(pid,out uint session) || session!=parent || !GetProcessTimes(process,out long created,out _,out _,out _) ||
                DateTime.FromFileTimeUtc(created)>earliestDescendant ||
                WaitForSingleObject(process,0)!=258) throw Block("原 AgentDesk 服务已退出或发生变化。");
            var exe=new FileInfo(path.ToString());
            var appRoot=new DirectoryInfo(AppContext.BaseDirectory).Parent!.Parent!;
            var brokerDir=exe.Directory!;
            if (!exe.Name.Equals("AgentDesk.Broker.exe",StringComparison.OrdinalIgnoreCase) ||
                !System.Text.RegularExpressions.Regex.IsMatch(brokerDir.Name,"^(?:broker|broker-v[0-9]+|broker-v09-r2)$") ||
                !string.Equals(brokerDir.Parent?.FullName,Path.Combine(appRoot.FullName,"release"),StringComparison.OrdinalIgnoreCase))
                throw Block("请通过当前 AgentDesk 工位卡片发起恢复。");
            if (!OpenProcessToken(process,8,out var token)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            using (token) using (var owner=new WindowsIdentity(token.DangerousGetHandle()))
                if (owner.User?.Value!=sid) throw Block("AgentDesk 服务与恢复操作不属于同一账户。");
            CheckBrokerRegistration(process);
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    private static void CheckWindowsSession(Receipt receipt, SafeProcessHandle handle)
    {
        uint console = NativeWts.WTSGetActiveConsoleSessionId();
        if (console == uint.MaxValue || console == receipt.Session || receipt.Session <= 0 || receipt.Session == receipt.Parent ||
            !ProcessIdToSessionId(receipt.Pid,out uint mapped) || mapped != receipt.Session ||
            !NativeWts.IsDisconnected(receipt.Session) || WaitForSingleObject(handle,0) != 258)
            throw Block($"Windows 会话 {receipt.Session} 不是已断开且身份稳定的旧工位。");
    }

    private static async Task<SafeProcessHandle> VerifyAgent(Receipt r)
    {
        // Keep this handle until the operator decision and final check to prevent PID reuse.
        var process = OpenProcess(0x00101000, false,r.Pid); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        try
        {
            if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            CheckWindowsSession(r,process);
            if (!GetProcessTimes(process,out long created,out _,out _,out _) ||
                DateTime.FromFileTimeUtc(created).Ticks > r.Started) throw Block("原代理的 Windows 进程创建时间不匹配。");
            if (!OpenProcessToken(process,8,out var token)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            using (token)
            using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
                if (owner.User?.Value != r.Sid) throw Block("原代理的 Windows 安全主体与工位登记不匹配。");
            SeatConstants.ConfigureSeat(r.Seat);
            var client = new AgentClient();
            if (!client.PipeExists()) throw Block($"工位 {r.Seat} 未找到原代理管道。");
            var data = await client.CallAsync("hello", timeoutMs:1500);
            var hello = data.Deserialize<AgentHelloInfo>(SeatConstants.JsonOptions);
            if (hello == null || !Matches(r, hello)) throw Block($"工位 {r.Seat} 的代理身份已更改。");
            CheckWindowsSession(r,process);
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    private static Task<bool> Confirm(IReadOnlyList<Receipt> records, SafeProcessHandle broker)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => {
            try
            {
                using var dialog = new Form {
                    Text = "AgentDesk · 恢复旧工位", StartPosition = FormStartPosition.CenterScreen,
                    FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                    ClientSize = new Size(510,270), AutoScaleMode = AutoScaleMode.Dpi, TopMost = true,
                    Font = new Font("Microsoft YaHei UI",10f)
                };
                var content = new Label { Left=22,Top=20,Width=465,Height=184, Text =
                    "以下旧测试工位已断开，其 Windows 会话仍在运行。\r\n\r\n" +
                    string.Join("\r\n",records.Select(r=>$"工位 {r.Seat[5..]}　·　Windows 会话 {r.Session}")) +
                    "\r\n\r\n结束这些会话会关闭其中所有程序，未保存的内容会丢失。随后将为当前选定的工位重新打开 Windows 登录。" };
                var keep = new Button { Text="保留会话",Left=247,Top=217,Width=92,Height=34,DialogResult=DialogResult.Cancel };
                var end = new Button { Text="结束旧测试会话并重建",Left=347,Top=217,Width=147,Height=34,DialogResult=DialogResult.Yes };
                dialog.Controls.AddRange([content,keep,end]);
                dialog.AcceptButton=keep; dialog.CancelButton=keep; dialog.ActiveControl=keep;
                // The helper inherits Broker's SW_HIDE startup hint. Explicitly
                // show this window after the first ShowWindow has consumed it.
                dialog.Load += (_,_) => dialog.BeginInvoke(new Action(() => {
                    if (dialog.IsDisposed) return;
                    ShowWindow(dialog.Handle,1); // SW_SHOWNORMAL
                    dialog.Activate();
                }));
                using var timer=new System.Windows.Forms.Timer { Interval=500 };
                timer.Tick+=(_,_)=> { if(WaitForSingleObject(broker,0)!=258) dialog.Close(); };
                timer.Start();
                answer.SetResult(dialog.ShowDialog()==DialogResult.Yes);
            }
            catch(Exception ex) { answer.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return answer.Task;
    }

    internal static async Task ConfirmAndApply(IReadOnlyList<Receipt> records, Func<Task<bool>> confirm,
        Func<Receipt,Task> recheck, Func<Receipt,Task> apply)
    {
        if (!await confirm()) throw Block("已保留旧测试会话。");
        foreach (var record in records) await recheck(record);
        foreach (var record in records) { await recheck(record); await apply(record); }
    }

    internal static async Task Offer(string selected, OperatorRecovery previous, int parent, string sid, HashSet<int> peers,
        Func<string,int,Task<bool>> unclaimed)
    {
        using var caller = WindowsIdentity.GetCurrent();
        if (NativeWts.IsAppContainer() || !Environment.UserInteractive ||
            Process.GetCurrentProcess().SessionId!=parent || caller.User?.Value!=sid)
            throw Block("请从登记账户的 Windows 正常桌面发起恢复。");
        var sessions = NativeWts.OtherUserSessions(parent);
        sessions.ExceptWith(peers);
        if (sessions.Count == 0 || previous.Session is not int old || !sessions.Contains(old)) return;
        var held = new Dictionary<Receipt,SafeProcessHandle>();
        var issued = new List<int>();
        var exited = new List<int>();
        try
        {
            using var broker=PinBroker(parent,sid);
            var ledger = Registrations(selected,sid,parent);
            if (!ledger.Seats.TryGetValue(selected,out var origin) || origin.Session != previous.Session ||
                origin.Pid != previous.Pid || origin.Started != previous.Started?.UtcTicks)
                throw Block("选定工位与启动请求中的原登记身份不同。");
            var candidates = ledger.Seats.Values.Where(r=>sessions.Contains(r.Session)).OrderBy(r=>r.Seat).ToList();
            if (!sessions.SetEquals(candidates.Select(r=>r.Session)))
                throw Block("仍有无法核实登记的 Windows 会话，已保留全部会话。");
            async Task EnsureUnclaimed(Receipt r)
            {
                CheckBrokerRegistration(broker);
                var live = Registrations(selected,sid,parent);
                if (live.Reservation != ledger.Reservation || !live.Seats.TryGetValue(r.Seat,out var current) || current != r ||
                    !await unclaimed(r.Seat,r.Session)) throw Block($"工位 {r.Seat} 有控制器、任务或新的操作员，请重新核对。");
            }
            foreach (var r in candidates)
            {
                await EnsureUnclaimed(r);
                held.Add(r,await VerifyAgent(r));
            }
            await ConfirmAndApply(candidates,() => Confirm(candidates,broker), async r =>
            {
                await EnsureUnclaimed(r);
                using var verified=await VerifyAgent(r);
                await EnsureUnclaimed(r);
            }, async r =>
            {
                CheckBrokerRegistration(broker);
                CheckWindowsSession(r,held[r]);
                var (ok,error)=NativeWts.LogoffSession(r.Session,wait:false);
                if (!ok) throw Block($"Windows 会话 {r.Session} 未能结束（Win32 {error}）。请重新检查当前会话。");
                issued.Add(r.Session);
                var clock=Stopwatch.StartNew();
                SeatConstants.ConfigureSeat(r.Seat);
                var client=new AgentClient();
                while (clock.Elapsed<TimeSpan.FromSeconds(25))
                {
                    if (!NativeWts.EnumerateSessionIds().Contains(r.Session) && !client.PipeExists() &&
                        WaitForSingleObject(held[r],0)==0) break;
                    await Task.Delay(250);
                }
                if (NativeWts.EnumerateSessionIds().Contains(r.Session) || client.PipeExists() ||
                    WaitForSingleObject(held[r],0)!=0) throw Block($"Windows 会话 {r.Session} 尚未确认完全退出，已停止重建。");
                exited.Add(r.Session);
            });
        }
        catch (Exception ex) when (issued.Count>0)
        { throw Block($"已向会话 {string.Join("、",issued)} 发出注销，已确认退出 {exited.Count} 个。已停止后续操作。{ex.Message}"); }
        catch (Exception ex) when (!ex.Message.StartsWith("existing_session_needs_reconnect:",StringComparison.Ordinal))
        { throw Block("无法核实旧工位，已停止恢复。"+ex.Message); }
        finally
        {
            foreach (var process in held.Values) process.Dispose();
            SeatConstants.ConfigureSeat(selected);
        }
    }
}
