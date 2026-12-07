using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Globalization;

internal static class Program
{
    [DllImport("wtsapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server,int session,int information,out IntPtr data,out int size);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr data);

    private static ProcessStartInfo SeatAgentStartInfo(string root,string seat,int parent)
    {
        string runtime=Path.Combine(root,".runtime");
        string release=Path.Combine(root,"backend","release-v09");
        var start=new ProcessStartInfo(Path.Combine(release,"MultiSessionSeatHost.exe"),
            "--agent --seat "+seat+" --parent-session "+parent.ToString(CultureInfo.InvariantCulture))
            {WorkingDirectory=release,UseShellExecute=false,CreateNoWindow=true};
        start.EnvironmentVariables["DOTNET_ROOT_X64"]=runtime;
        start.EnvironmentVariables["DOTNET_ROOT"]=runtime;
        start.EnvironmentVariables["DOTNET_MULTILEVEL_LOOKUP"]="0";
        return start;
    }

    // This entry is invoked by the logged-in user's shell. It never opens another
    // session, obtains a token, or accepts a program path from the command line.
    private static int StartSeatAgent(string[] args)
    {
        int number,parent,expected=0;
        if((args.Length!=3 && args.Length!=4) || args[1].Length!=7 || !args[1].StartsWith("seat-",StringComparison.Ordinal) ||
            !int.TryParse(args[1].Substring(5),NumberStyles.None,CultureInfo.InvariantCulture,out number) ||
            number<1 || number>16 || args[1]!="seat-"+number.ToString("D2",CultureInfo.InvariantCulture) ||
            !int.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out parent) || parent<=0 ||
            args[2]!=parent.ToString(CultureInfo.InvariantCulture) ||
            args.Length==4 && (!int.TryParse(args[3],NumberStyles.None,CultureInfo.InvariantCulture,out expected) ||
                expected<=0 || expected==parent || args[3]!=expected.ToString(CultureInfo.InvariantCulture))) return 2;
        string root=AppDomain.CurrentDomain.BaseDirectory;
        string release=Path.Combine(root,"backend","release-v09");
        using(var current=Process.GetCurrentProcess())
        {
            int session=current.SessionId;
            Action<string,int> observe=(stage,code)=>{
                try
                {
                    string row=string.Format(CultureInfo.InvariantCulture,
                        "{{\"utc\":\"{0:o}\",\"stage\":\"{1}\",\"pid\":{2},\"session\":{3},\"parent\":{4},\"code\":{5}}}\n",
                        DateTime.UtcNow,stage,current.Id,session,parent,code);
                    File.AppendAllText(Path.Combine(release,"agent-start-"+args[1]+".jsonl"),row,new UTF8Encoding(false));
                }
                catch(IOException) { }
                catch(UnauthorizedAccessException) { }
            };
            try
            {
                observe("shell-entry",0);
                if(expected!=0 && session!=expected) {observe("target-session-mismatch",7); return 7;}
                if(session<=0 || session==parent) { observe("parent-or-service-refused",7); return 7; }
                IntPtr protocol; int size;
                if(!WTSQuerySessionInformationW(IntPtr.Zero,session,16,out protocol,out size))
                { observe("session-unverified",Marshal.GetLastWin32Error()); return 7; }
                try { if(size<2 || Marshal.ReadInt16(protocol)!=2) {observe("non-rdp-refused",7); return 7;} }
                finally { WTSFreeMemory(protocol); }
                string runtime=Path.Combine(root,".runtime");
                string host=Path.Combine(release,"MultiSessionSeatHost.exe");
                if(!File.Exists(host) || !File.Exists(Path.Combine(runtime,"dotnet.exe")) ||
                    !Directory.Exists(Path.Combine(runtime,"shared","Microsoft.WindowsDesktop.App")))
                { observe("package-incomplete",2); return 2; }
                var start=SeatAgentStartInfo(root,args[1],parent);
                if(expected!=0) start.Arguments+=" --expected-session "+args[3];
                using(var child=Process.Start(start))
                {
                    observe("agent-started",0);
                    if(child.WaitForExit(3500)) { observe("agent-early-exit",child.ExitCode); return child.ExitCode; }
                    return 0;
                }
            }
            catch(Exception error) { observe("shell-entry-failed",error.HResult); return 1; }
        }
    }
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string message, string caption, uint flags);

    private static int Fail(string message, int status)
    {
        MessageBoxW(IntPtr.Zero, message, "AgentDesk", 0x10);
        return status;
    }

    // Win32 splits a run of backslashes differently before a quote or the closing quote.
    private static void AppendArgument(StringBuilder command, string argument)
    {
        command.Append(" \"");
        int slashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }
            if (character == '"')
                command.Append('\\', slashes * 2 + 1);
            else
                command.Append('\\', slashes);
            command.Append(character);
            slashes = 0;
        }
        command.Append('\\', slashes * 2).Append('"');
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Length>0 && args[0]=="--start-seat-agent") return StartSeatAgent(args);
        try
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string runtime = Path.Combine(root, ".runtime");
            string launcher = Path.Combine(root, "release", "launcher", "AgentDesk.Launcher.exe");
            if (!File.Exists(Path.Combine(runtime, "dotnet.exe")) ||
                !Directory.Exists(Path.Combine(runtime, "host", "fxr")) ||
                !Directory.Exists(Path.Combine(runtime, "shared", "Microsoft.NETCore.App")))
                return Fail("缺少包内 .NET 运行环境。请完整解压 AgentDesk 压缩包后重试。", 2);
            if (!File.Exists(launcher))
                return Fail("缺少 release\\launcher 中的启动程序。请完整解压 AgentDesk 压缩包后重试。", 2);

            var command = new StringBuilder("--upgrade");
            foreach (string argument in args)
                AppendArgument(command, argument);
            var start = new ProcessStartInfo(launcher, command.ToString())
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.EnvironmentVariables["DOTNET_ROOT_X64"] = runtime;
            start.EnvironmentVariables["DOTNET_ROOT"] = runtime;
            start.EnvironmentVariables["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            using (Process process = Process.Start(start))
            {
                process.WaitForExit();
                // Setup already showed the restart or configuration/cancellation message.
                if (process.ExitCode == 4 || process.ExitCode == 5)
                    return process.ExitCode;
                if (process.ExitCode != 0)
                    return Fail("AgentDesk 启动失败（退出代码 " + process.ExitCode +
                        "）。请确认压缩包已完整解压到可写目录。服务启动详情见 runtime\\broker.log（如已生成）。", process.ExitCode);
            }
            return 0;
        }
        catch (Exception)
        {
            return Fail("Windows 无法启动 AgentDesk。请确认使用 x64 Windows，且当前账户可以读取并运行解压目录中的程序。", 1);
        }
    }
}
