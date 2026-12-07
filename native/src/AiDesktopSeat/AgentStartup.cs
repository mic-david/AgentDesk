using System.Diagnostics;
using System.Text.Json;
using AgentDesk.Core;

namespace AiDesktopSeat;

internal static class AgentStartup
{
    internal static (string State,int? Candidate) InspectNewSession(int parent,int[] added,Func<int,bool> sameAccountRdp)
    {
        if(added.Length==0) return ("existing-session",null);
        if(added.Length!=1 || added[0]<=0 || added[0]==parent) return ("ambiguous-sessions",null);
        return sameAccountRdp(added[0])?("waiting-for-agent",added[0]):("unverified-account-or-protocol",null);
    }
    internal static void Record(string? seat,string stage,int? parent=null,int? code=null)
    {
        if(!SeatAddress.TryNumber(seat,out _)) return;
        try
        {
            using var process=Process.GetCurrentProcess();
            var data=new {utc=DateTimeOffset.UtcNow,stage,pid=process.Id,session=process.SessionId,parent,code};
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory,"agent-start-"+seat+".jsonl"),JsonSerializer.Serialize(data)+"\n");
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }

    internal static string ShellCommand(string host,string seat,int parent,int? expected=null)
    {
        var release=new FileInfo(Path.GetFullPath(host)).Directory!;
        var app=release.Parent?.Parent;
        string args=$" --agent --seat {seat} --parent-session {parent}";
        if(expected.HasValue) args+=" --expected-session "+expected.Value;
        string program=host;
        if(release.Name.Equals("release-v09",StringComparison.OrdinalIgnoreCase) &&
            release.Parent!.Name.Equals("backend",StringComparison.OrdinalIgnoreCase) && app!=null &&
            Directory.Exists(Path.Combine(app.FullName,".runtime")))
        {
            program=Path.Combine(app.FullName,"AgentDesk.exe");
            if(!File.Exists(program) || !File.Exists(Path.Combine(app.FullName,".runtime","dotnet.exe")))
                throw new InvalidOperationException("deployment_not_ready: 工位包内启动程序或 .NET 运行环境不完整。");
            args=$" --start-seat-agent {seat} {parent}";
            if(expected.HasValue) args+=" "+expected.Value;
        }
        var command=$"\"{program}\"{args}";
        if(command.Length>260) throw new InvalidOperationException("deployment_not_ready: 安装路径过长，Windows 无法登记工位启动命令。请使用较短的安装目录。");
        return command;
    }
}
