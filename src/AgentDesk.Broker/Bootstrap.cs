using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AgentDesk.Core;

namespace AgentDesk.Broker;

internal sealed class Bootstrap
{
    private readonly string secret;
    private readonly ConcurrentDictionary<string,DateTimeOffset> tickets=[];
    public Bootstrap(string path)
    {
        path=Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using (var stream=PrivateFiles.CreateNew(temp))
                {
                    stream.Write(Encoding.ASCII.GetBytes(NewSecret()));
                    stream.Flush(true);
                }
                try { File.Move(temp,path); } catch(IOException) when(File.Exists(path)){}
            }
            finally { if(File.Exists(temp)) File.Delete(temp); }
        }
        PrivateFiles.Verify(path);
        secret=File.ReadAllText(path).Trim();
        if (secret.Length!=64 || !secret.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid bootstrap credential file.");
    }
    public static string NewSecret()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public void Check(string supplied)
    {
        if (!DeskJson.Equal(secret,supplied)) throw new DeskException(403,"bootstrap_required","需要当前 Windows 用户的本地连接凭证。");
    }
    public string Ticket()
    {
        var now=DateTimeOffset.UtcNow;
        foreach (var pair in tickets.Where(p=>p.Value<=now)) tickets.TryRemove(pair.Key,out _);
        var ticket=NewSecret();
        tickets[DeskJson.Hash(ticket)]=now.AddSeconds(60);
        return ticket;
    }
    public void Exchange(string ticket)
    {
        if (!tickets.TryRemove(DeskJson.Hash(ticket),out var expiry) || expiry<=DateTimeOffset.UtcNow)
            throw new DeskException(403,"invalid_ticket","控制台启动凭证已使用或过期，请重新打开监控台。");
    }
}
