using System.Diagnostics;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AgentDesk.Launcher;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly object StartLock = new();

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var options = Options.Parse(args);
            string root = options.Root, runtime = Path.Combine(root,"runtime");
            var candidates = new[] { (Folder:"broker-v09-r2", Version:9), (Folder:"broker-v09", Version:9), (Folder:"broker-v08", Version:8), (Folder:"broker-v07", Version:7), (Folder:"broker-v06", Version:6), (Folder:"broker-v05", Version:5), (Folder:"broker-v04", Version:4), (Folder:"broker-v03", Version:3), (Folder:"broker-v02", Version:2), (Folder:"broker", Version:1) };
            var selected = candidates.FirstOrDefault(candidate => File.Exists(Path.Combine(root,"release",candidate.Folder,"AgentDesk.Broker.exe")));
            string broker = Path.Combine(root,"release",selected.Folder ?? "broker","AgentDesk.Broker.exe");
            string mcp = Path.Combine(root,"release",selected.Version >= 6 ? "mcp-v06" : "mcp","AgentDesk.Mcp.exe");
            if (!File.Exists(broker) || !File.Exists(mcp)) throw new IOException("发布文件不完整，请保留整个 AgentDesk 目录。");
            if(options.Upgrade) NativeUpdate.Apply(root);
            Directory.CreateDirectory(runtime);
            string origin = "http://127.0.0.1:" + options.Port.ToString(CultureInfo.InvariantCulture);
            string state = Path.Combine(runtime,"pool"), keyFile = Path.Combine(state,"bootstrap.token");
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy=false, AllowAutoRedirect=false, UseCookies=false })
                { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize=2*1024*1024 };
            bool healthy=await Healthy(http);
            if (healthy && !File.Exists(keyFile) && options.Seats == null && !options.Test && !options.ShowOnboarding &&
                !options.NoProvision && !args.Any(a => a.Equals("--root", StringComparison.OrdinalIgnoreCase)))
                return await OpenRunningInstance(options, root, origin);
            bool? restoreAllocation=null;
            if(!options.NoProvision && (!healthy || options.ShowOnboarding))
            {
                int preparation=await FirstRun.CheckAsync(root, options.ShowOnboarding);
                if(preparation!=0)return preparation;
                if(options.ShowOnboarding)return 0;
            }
            if(healthy && options.Upgrade && selected.Version > 1)
            {
                using var healthResponse=await http.GetAsync("/api/health");
                using var healthData=JsonDocument.Parse(await healthResponse.Content.ReadAsStringAsync());
                int version=healthData.RootElement.TryGetProperty("version",out var versionValue)?versionValue.GetInt32():1;
                if(version>selected.Version) throw new IOException("运行中的服务版本较新，已保留原进程。");
                if(version<selected.Version || candidates.Count(c=>c.Version==version)>1)
                {
                    Console.WriteLine("正在核验 AgentDesk 服务及工位状态。");
                    restoreAllocation=await StopOlderBroker(http,root,keyFile,candidates,selected.Folder!,version);
                }
                if(restoreAllocation.HasValue)
                {
                    var releaseWait=Stopwatch.StartNew();
                    while(await PortUsed(options.Port))
                    {
                        if(releaseWait.Elapsed>TimeSpan.FromSeconds(6))throw new IOException("旧服务已退出，但本机端口尚未释放。请稍候重新启动；独立桌面仍保留。");
                        await Task.Delay(150);
                    }
                    healthy=false;
                }
            }
            if (!healthy)
            {
                if (await PortUsed(options.Port)) throw new IOException($"本机端口 {options.Port} 已被其他程序占用；没有关闭或替换该程序。");
                var start = new ProcessStartInfo(broker) { UseShellExecute=false, CreateNoWindow=true,
                    WindowStyle=ProcessWindowStyle.Hidden, WorkingDirectory=root };
                foreach (var item in new[]{"--port",options.Port.ToString(CultureInfo.InvariantCulture),"--state",state,"--wwwroot",Path.Combine(Path.GetDirectoryName(broker)!,"wwwroot")})
                    start.ArgumentList.Add(item);
                if(options.NoProvision) start.ArgumentList.Add("--no-provision");
                if(options.Seats!=null){start.ArgumentList.Add("--seats");start.ArgumentList.Add(options.Seats);}
                // The broker writes its own log and has no redirected pipes that depend on this launcher remaining alive.
                start.Environment["AGENTDESK_LOG_FILE"] = Path.Combine(runtime,"broker.log");
                start.Environment["Logging__LogLevel__Default"] = "Warning";
                using var process = StartDetached(start) ?? throw new IOException("无法启动 AgentDesk 服务。");
                await File.WriteAllTextAsync(Path.Combine(runtime,"launcher.json"),JsonSerializer.Serialize(new {
                    pid=process.Id,startedUtc=process.StartTime.ToUniversalTime().ToString("o"),executable=broker,url=origin },Json));
                var watch=Stopwatch.StartNew();
                while(!await Healthy(http))
                {
                    if(process.HasExited) throw new IOException($"AgentDesk 服务已退出（{process.ExitCode}），请查看 runtime\\broker.log。");
                    if(watch.Elapsed>TimeSpan.FromSeconds(30)) throw new IOException("启动超时，请查看 runtime\\broker.log。");
                    await Task.Delay(200);
                }
                if(selected.Version>=7)
                {
                    using var check=await http.GetAsync("/api/health");
                    using var data=JsonDocument.Parse(await check.Content.ReadAsStringAsync());
                    if(!check.IsSuccessStatusCode || !data.RootElement.TryGetProperty("version",out var v) || v.GetInt32()!=selected.Version)
                        throw new IOException("启动的 Broker 返回了不同的版本，请核对发布文件。");
                }
            }
            if(!File.Exists(keyFile)) throw new IOException("当前端口的服务不属于此目录，或本机授权文件不可用。请使用对应目录的启动入口。");
            string key=(await File.ReadAllTextAsync(keyFile)).Trim();
            if(key.Length!=64 || !key.All(Uri.IsHexDigit)) throw new IOException("本机授权文件格式不正确，请保留 runtime 目录以便排查。");
            if(restoreAllocation.HasValue)
            {
                string operatorToken=await CreateOperator(http,key);
                using var restore=new HttpRequestMessage(HttpMethod.Post,"/api/ui/settings") {Content=JsonContent.Create(new {allocationPaused=restoreAllocation.Value})};
                restore.Headers.Add("X-AgentDesk-UI",operatorToken);
                using var response=await http.SendAsync(restore);
                if(!response.IsSuccessStatusCode)throw new IOException("服务已更新，但分配仍暂停；请在监控室检查后恢复。");
            }
            var mcpEnvironment=new Dictionary<string,string>{["AGENTDESK_BROKER_URL"]=origin,["AGENTDESK_BOOTSTRAP_FILE"]=keyFile};
            string privateRuntime=Path.Combine(root,".runtime");
            if(File.Exists(Path.Combine(privateRuntime,"dotnet.exe")))
            { mcpEnvironment["DOTNET_ROOT_X64"]=privateRuntime;mcpEnvironment["DOTNET_ROOT"]=privateRuntime; }
            var configuration=new { mcpServers=new Dictionary<string,object>{["agentdesk"]=new {
                command=mcp,args=new[]{"--stdio"},env=mcpEnvironment}}};
            await File.WriteAllTextAsync(Path.Combine(root,"mcp-config.local.json"),JsonSerializer.Serialize(configuration,Json),new UTF8Encoding(false));
            Console.WriteLine("AgentDesk 已就绪："+origin);
            Console.WriteLine("MCP 配置："+Path.Combine(root,"mcp-config.local.json"));
            if(options.Test) return await RunAcceptance(root,origin,keyFile);
            if(!options.NoBrowser)
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,"/api/ui/launch") { Content=JsonContent.Create(new{}) };
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
                using var response=await http.SendAsync(request);
                if(!response.IsSuccessStatusCode) throw new IOException($"监控室授权失败（HTTP {(int)response.StatusCode}），请确认使用的是当前目录的服务。");
                using var data=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if(!data.RootElement.TryGetProperty("ticket",out var value) || value.GetString() is not string ticket ||
                    ticket.Length is <16 or >256 || !ticket.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_'))
                    throw new IOException("服务没有返回有效的监控室打开凭据。");
                // A one-use ticket is placed in a fragment; the UI removes it immediately. Never print it.
                Process.Start(new ProcessStartInfo(origin+"/#ticket="+Uri.EscapeDataString(ticket)) { UseShellExecute=true,WindowStyle=ProcessWindowStyle.Normal });
            }
            return 0;
        }
        catch(Exception e)
        {
            Console.Error.WriteLine("启动失败："+e.Message);
            return 1;
        }
    }

    private static int? ListenerPid(int port)
    {
        int size = 0;
        byte[]? table = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint status = GetExtendedTcpTable(table, ref size, false, 2, 3, 0);
            if (status == 122 && size is >= 4 and <= 16777216) { table = new byte[size]; continue; }
            if (status != 0 || table == null || size < 4 || size > table.Length) return null;
            int count = BinaryPrimitives.ReadInt32LittleEndian(table);
            if (count < 0 || count > (size - 4) / 24) return null;
            int? found = null;
            for (int i = 0; i < count; i++)
            {
                var row = table.AsSpan(4 + i * 24, 24);
                if (BinaryPrimitives.ReadUInt32BigEndian(row[4..]) != 0x7f000001 ||
                    BinaryPrimitives.ReadUInt16BigEndian(row[8..]) != port) continue;
                int pid = BinaryPrimitives.ReadInt32LittleEndian(row[20..]);
                if (pid <= 0 || found.HasValue && found != pid) return null;
                found = pid;
            }
            return found;
        }
        return null;
    }

    private static async Task<int> OpenRunningInstance(Options options, string requestedRoot, string origin)
    {
        if (!OperatingSystem.IsWindows())
            throw new IOException("已有 AgentDesk 正在运行，请从原程序目录打开。");
        int? listenerPid = ListenerPid(options.Port);
        Process[] candidates = listenerPid.HasValue ? [Process.GetProcessById(listenerPid.Value)] : Process.GetProcessesByName("AgentDesk.Broker");
        var matches = new List<(Process Process, RunningInstance Instance, string Image)>();
        foreach (var candidate in candidates)
        {
            bool retained = false;
            try
            {
                string image = candidate.MainModule?.FileName ?? throw new IOException();
                var born = new DateTimeOffset(candidate.StartTime.ToUniversalTime());
                if (!OpenProcessToken(candidate.Handle, 8, out var token)) throw new IOException();
                using (token)
                using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
                using (var current = WindowsIdentity.GetCurrent())
                    if (owner.User == null || current.User == null || !owner.User.Equals(current.User)) throw new IOException();
                var instance = RunningInstanceDiscovery.Resolve(image, candidate.Id, born, origin);
                string expectedState = Path.Combine(instance.Root, "runtime", "pool");
                bool? listener = OwnsListener(candidate.Id, options.Port);
                if (candidate.HasExited || listener == false || listener == null && !MatchesBrokerArguments(candidate, image, options.Port, expectedState))
                    continue;
                matches.Add((candidate, instance, image));
                retained = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                ArgumentException or System.ComponentModel.Win32Exception or JsonException or System.Security.SecurityException) { }
            finally { if (!retained) candidate.Dispose(); }
        }
        if (matches.Count != 1)
        {
            foreach (var candidate in matches) candidate.Process.Dispose();
            throw new IOException("已有 AgentDesk 正在运行，但无法将端口、账号、进程和原目录登记唯一对应。请从原程序目录打开；没有关闭任何进程。");
        }
        using var process = matches[0].Process;
        var existing = matches[0].Instance;
        string existingImage = matches[0].Image;
        bool StillBound()
        {
            if (process.HasExited) return false;
            bool? listener = OwnsListener(process.Id, options.Port);
            return listener == true || listener == null && MatchesBrokerArguments(process, existingImage, options.Port,
                Path.Combine(existing.Root, "runtime", "pool"));
        }
        if (string.Equals(Path.GetFullPath(existing.Root), Path.GetFullPath(requestedRoot), StringComparison.OrdinalIgnoreCase) || !StillBound())
            throw new IOException("已有实例的启动登记或本机授权不可用，请从原程序目录恢复打开。");
        if (File.Exists(Path.Combine(requestedRoot, "release-manifest.json")))
        {
            using var check = new HttpClient(new SocketsHttpHandler { UseProxy=false, AllowAutoRedirect=false })
                { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 65536 };
            using var reply = await check.GetAsync("/api/health");
            reply.EnsureSuccessStatusCode();
            using var health = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
            var info = health.RootElement;
            if (!info.TryGetProperty("version", out var protocol) || protocol.GetInt32() != 9 ||
                !info.TryGetProperty("capabilities", out var capabilities) ||
                !capabilities.EnumerateArray().Any(c => c.GetString() == "experimentalSelfTest") ||
                !MatchesBrokerArguments(process, existingImage, options.Port, Path.Combine(existing.Root, "runtime", "pool"),
                    Path.Combine(Path.GetDirectoryName(existingImage)!, "wwwroot")))
                throw new IOException("当前后台或页面目录无法核实为兼容版本，已保留原工位与界面。请先从原目录打开。" );
            try
            {
                if (MonitorUpdate.Apply(requestedRoot, existing.Root, existingImage, StillBound))
                    Console.WriteLine("已更新监控室界面和 Logo，原后台与工位保持运行。" );
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                InvalidOperationException or System.Security.SecurityException or FormatException)
            {
                throw new IOException("监控室界面更新未完成；原后台与工位已保留。" + ex.Message, ex);
            }
        }
        var start = new ProcessStartInfo(existing.Launcher)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = existing.Root, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(options.Port.ToString(CultureInfo.InvariantCulture));
        if (options.NoBrowser) start.ArgumentList.Add("--no-browser");
        if (File.Exists(Path.Combine(existing.PrivateRuntime, "dotnet.exe")))
        {
            start.Environment["DOTNET_ROOT"] = existing.PrivateRuntime;
            start.Environment["DOTNET_ROOT_X64"] = existing.PrivateRuntime;
            start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        }
        // Revalidate the pinned process just before opening its original launcher.
        if (!StillBound())
            throw new IOException("已有实例已退出，请重新打开 AgentDesk。");
        using var opener = Process.Start(start) ?? throw new IOException("无法打开已有实例的监控室。");
        var output = Forward(opener.StandardOutput, Console.Out);
        var error = Forward(opener.StandardError, Console.Error);
        await opener.WaitForExitAsync();
        await Task.WhenAll(output, error);
        if (opener.ExitCode == 0)
            Console.WriteLine("已打开正在运行的 AgentDesk，保留原目录、任务及所有工位：" + existing.Root);
        return opener.ExitCode;
    }

    private static async Task<bool> Healthy(HttpClient http)
    {
        try
        {
            using var response=await http.GetAsync("/api/health");
            if(!response.IsSuccessStatusCode)return false;
            using var data=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return data.RootElement.TryGetProperty("ok",out var ok) && ok.ValueKind==JsonValueKind.True &&
                data.RootElement.TryGetProperty("service",out var service) && service.GetString()=="AgentDesk";
        }
        catch(HttpRequestException){return false;}
        catch(OperationCanceledException){return false;}
        catch(JsonException){return false;}
    }
    private static async Task<bool> PortUsed(int port)
    {
        using var tcp=new TcpClient();
        try{await tcp.ConnectAsync(IPAddress.Loopback,port).WaitAsync(TimeSpan.FromSeconds(1));return true;}
        catch(SocketException){return false;}
        catch(TimeoutException){return false;}
    }
    private static async Task<string> CreateOperator(HttpClient http,string key)
    {
        using var launch=new HttpRequestMessage(HttpMethod.Post,"/api/ui/launch"){Content=JsonContent.Create(new{})};
        launch.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        using var response=await http.SendAsync(launch);
        if(!response.IsSuccessStatusCode)throw new IOException("无法核验当前服务的本机授权。");
        using var result=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var session=await http.PostAsJsonAsync("/api/ui/session",new{ticket=result.RootElement.GetProperty("ticket").GetString()});
        session.EnsureSuccessStatusCode();
        using var data=JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        return data.RootElement.GetProperty("uiToken").GetString()!;
    }
    private static async Task<bool?> StopOlderBroker(HttpClient http,string root,string keyFile,(string Folder,int Version)[] candidates,string selected,int version)
    {
        var metadata=Path.Combine(root,"runtime","launcher.json");
        if(!File.Exists(metadata)||!File.Exists(keyFile))throw new IOException("旧服务没有可核验的启动记录，已保留原进程。");
        using var doc=JsonDocument.Parse(await File.ReadAllTextAsync(metadata));
        var record=doc.RootElement;
        string recorded=record.GetProperty("executable").GetString() ?? "";
        if(!Path.IsPathFullyQualified(recorded)) throw new IOException("旧服务缺少完整可执行文件路径。");
        string expected=Path.GetFullPath(recorded);
        int oldIndex=Array.FindIndex(candidates,c=>c.Version==version &&
            string.Equals(expected,Path.GetFullPath(Path.Combine(root,"release",c.Folder,"AgentDesk.Broker.exe")),StringComparison.OrdinalIgnoreCase));
        int selectedIndex=Array.FindIndex(candidates,c=>c.Folder==selected);
        if(oldIndex<selectedIndex || oldIndex<0 ||
            !record.TryGetProperty("url",out var url) || url.GetString()!=http.BaseAddress?.GetLeftPart(UriPartial.Authority))
            throw new IOException("旧服务启动位置不属于本程序，已保留原进程。");
        using var process=Process.GetProcessById(record.GetProperty("pid").GetInt32());
        if(process.HasExited || !string.Equals(Path.GetFullPath(process.MainModule?.FileName??""),expected,StringComparison.OrdinalIgnoreCase) ||
            process.StartTime.ToUniversalTime()!=record.GetProperty("startedUtc").GetDateTimeOffset().UtcDateTime)
            throw new IOException("旧服务进程的身份已变化，已拒绝更新。");
        if(!OpenProcessToken(process.Handle,8,out var token))throw new IOException("无法核验旧服务所属账号，已保留原进程。");
        using(token)
        using(var owner=new WindowsIdentity(token.DangerousGetHandle()))
        using(var current=WindowsIdentity.GetCurrent())
            if(owner.User==null || current.User==null || !owner.User.Equals(current.User))throw new IOException("旧服务不属于当前账号，已拒绝更新。");
        string operatorToken=await CreateOperator(http,(await File.ReadAllTextAsync(keyFile)).Trim());
        int port=http.BaseAddress!.Port;
        bool? listener=OwnsListener(process.Id,port);
        if(listener==false || listener==null && !MatchesBrokerArguments(process,expected,port,Path.GetDirectoryName(keyFile)!))
            throw new IOException("无法将当前端口、工位目录和运行记录对应到同一进程，已保留原进程。");
        if(oldIndex==selectedIndex) return null;
        async Task<JsonElement> Snapshot()
        {
            using var req=new HttpRequestMessage(HttpMethod.Get,"/api/state");req.Headers.Add("X-AgentDesk-UI",operatorToken);
            using var response=await http.SendAsync(req);response.EnsureSuccessStatusCode();
            using var data=JsonDocument.Parse(await response.Content.ReadAsStringAsync());return data.RootElement.Clone();
        }
        async Task Allocation(bool value)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/ui/settings"){Content=JsonContent.Create(new{allocationPaused=value})};
            req.Headers.Add("X-AgentDesk-UI",operatorToken);using var response=await http.SendAsync(req);response.EnsureSuccessStatusCode();
        }
        bool allocation=await UpgradeGuard.PauseAndCheckAsync(version,Snapshot,Allocation);
        // Stop only the verified broker. The replacement reopens the same ledger, while
        // controllers and user applications keep their process handles and sessions.
        try { process.Kill(entireProcessTree:false); }
        catch { if(!process.HasExited) await Allocation(allocation); throw; }
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
        return allocation;
    }
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out]byte[]? table,ref int size,bool sort,int family,int tableClass,uint reserved);
    private static bool? OwnsListener(int pid,int port)
    {
        // The documented IPv4 OWNER_PID listener row has six DWORDs. Address and port are in network byte order.
        const int rowSize=24, insufficientBuffer=122;
        byte[]? table=null;
        int size=0;
        for(int attempt=0;attempt<4;attempt++)
        {
            uint status=GetExtendedTcpTable(table,ref size,false,2,3,0);
            if(status==5) return null;
            if(status==insufficientBuffer && size is >=4 and <=16777216) { table=new byte[size];continue; }
            if(status!=0 || table==null || size<4 || size>table.Length) return false;
            int count=BinaryPrimitives.ReadInt32LittleEndian(table);
            if(count<0 || count>(size-4)/rowSize) return false;
            for(int i=0;i<count;i++)
            {
                var row=table.AsSpan(4+i*rowSize,rowSize);
                if(BinaryPrimitives.ReadUInt32BigEndian(row[4..])==0x7f000001 &&
                    BinaryPrimitives.ReadUInt16BigEndian(row[8..])==port &&
                    BinaryPrimitives.ReadInt32LittleEndian(row[20..])==pid) return true;
            }
            return false;
        }
        return false;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process,int informationClass,IntPtr data,int length,out int written);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine,out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    private static bool MatchesBrokerArguments(Process process,string expectedExe,int port,string statePath,string? webRoot=null)
    {
        // Restricted Windows tokens may not list TCP owners. Query only the already authenticated
        // process handle for its own launch arguments, including this pool's exact exclusive state directory.
        const int processCommandLineInformation=60, capacity=131072;
        IntPtr buffer=Marshal.AllocHGlobal(capacity), argv=IntPtr.Zero;
        try
        {
            if(NtQueryInformationProcess(process.SafeHandle,processCommandLineInformation,buffer,capacity,out int written)!=0 ||
                written<IntPtr.Size*2 || written>capacity) return false;
            int bytes=(ushort)Marshal.ReadInt16(buffer);
            IntPtr data=Marshal.ReadIntPtr(buffer,IntPtr.Size);
            long offset=data.ToInt64()-buffer.ToInt64();
            if(bytes==0 || (bytes&1)!=0 || offset<IntPtr.Size*2 || offset>written-bytes) return false;
            string line=Marshal.PtrToStringUni(data,bytes/2)!;
            argv=CommandLineToArgvW(line,out int count);
            if(argv==IntPtr.Zero || count is <5 or >64) return false;
            var args=new string[count];
            for(int i=0;i<count;i++) args[i]=Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,i*IntPtr.Size))!;
            string? SingleOption(string name)
            {
                int at=Array.IndexOf(args,name);
                return at>0 && at+1<count && at==Array.LastIndexOf(args,name)?args[at+1]:null;
            }
            return string.Equals(args[0],expectedExe,StringComparison.OrdinalIgnoreCase) &&
                SingleOption("--port")==port.ToString(CultureInfo.InvariantCulture) &&
                string.Equals(SingleOption("--state"),statePath,StringComparison.OrdinalIgnoreCase) &&
                (webRoot == null || string.Equals(SingleOption("--wwwroot"),webRoot,StringComparison.OrdinalIgnoreCase));
        }
        finally { if(argv!=IntPtr.Zero) LocalFree(argv);Marshal.FreeHGlobal(buffer); }
    }
    [DllImport("advapi32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process,uint access,out SafeAccessTokenHandle token);
    private static Process? StartDetached(ProcessStartInfo start)
    {
        if(!OperatingSystem.IsWindows())return Process.Start(start);
        // A console launcher may itself be called by a pipe. Do not pass its standard
        // handles into the long-lived broker, or the caller can wait forever for EOF.
        lock(StartLock)
        {
            var changed=new List<IntPtr>();
            try
            {
                foreach(var kind in new[]{-10,-11,-12})
                {
                    var handle=GetStdHandle(kind);
                    if(handle==IntPtr.Zero || handle==new IntPtr(-1) || changed.Contains(handle))continue;
                    if(GetHandleInformation(handle,out var flags) && (flags&1)!=0)
                    {
                        if(!SetHandleInformation(handle,1,0))throw new IOException("无法分离后台服务的控制台句柄。");
                        changed.Add(handle);
                    }
                }
                return Process.Start(start);
            }
            finally { foreach(var handle in changed)SetHandleInformation(handle,1,1); }
        }
    }
    [DllImport("kernel32.dll")]private static extern IntPtr GetStdHandle(int kind);
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(IntPtr handle,out uint flags);
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle,uint mask,uint flags);
    private static async Task<int> RunAcceptance(string root,string origin,string keyFile)
    {
        string fixture=Path.Combine(root,"release","fixture","AgentDesk.InputFixture.exe");
        string runner=Path.Combine(root,"acceptance","PoolAcceptance.py");
        if(!File.Exists(fixture)||!File.Exists(runner))throw new IOException("绘图验收文件缺失，请保留完整发布包。");
        var start=new ProcessStartInfo("python.exe") { UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
            WorkingDirectory=root,RedirectStandardOutput=true,RedirectStandardError=true };
        foreach(var value in new[]{"-B",runner,"--url",origin,"--fixture",fixture,"--bootstrap-file",keyFile,"--out",Path.Combine(root,"acceptance","live")})start.ArgumentList.Add(value);
        start.Environment["PYTHONIOENCODING"]="utf-8";
        using var process=Process.Start(start)??throw new IOException("无法启动绘图验收，需要本机安装 Python。");
        var output=Forward(process.StandardOutput,Console.Out);var error=Forward(process.StandardError,Console.Error);
        await process.WaitForExitAsync();await Task.WhenAll(output,error);
        return process.ExitCode;
    }
    private static async Task Forward(StreamReader source,TextWriter destination)
    {while(await source.ReadLineAsync() is string line)await destination.WriteLineAsync(line);}

    private sealed record Options(string Root,int Port,bool NoBrowser,bool NoProvision,bool Test,string? Seats,bool Upgrade,bool ShowOnboarding)
    {
        internal static Options Parse(string[] args)
        {
            string root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..",".."));
            int port=17900;bool noBrowser=false,noProvision=false,test=false,upgrade=false,showOnboarding=false;string? seats=null;
            for(int i=0;i<args.Length;i++)
            {
                string next(){if(i+1>=args.Length)throw new ArgumentException("启动参数缺少值。");return args[++i];}
                switch(args[i].ToLowerInvariant())
                {
                    case "--root":root=Path.GetFullPath(next());break;
                    case "--port":case "-port":port=int.Parse(next(),CultureInfo.InvariantCulture);break;
                    case "--no-browser":case "-nobrowser":noBrowser=true;break;
                    case "--no-provision":case "-noprovision":noProvision=true;break;
                    case "--test":test=true;noBrowser=true;noProvision=true;break;
                    case "--upgrade":upgrade=true;break;
                    case "--show-onboarding":showOnboarding=true;break;
                    case "--seats":seats=Path.GetFullPath(next());break;
                    default:throw new ArgumentException("不支持的启动参数。");
                }
            }
            if(port is <1024 or >65535)throw new ArgumentOutOfRangeException(nameof(port));
            return new(root,port,noBrowser,noProvision,test,seats,upgrade,showOnboarding);
        }
    }
}
