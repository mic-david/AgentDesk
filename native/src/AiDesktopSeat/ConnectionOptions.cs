using System.Net;
using System.Text.Json;
using Microsoft.Win32;

namespace AiDesktopSeat;
internal sealed record ConnectionOptions
{
    public string Server { get; init; }="127.0.0.2";
    public int Port { get; init; }=3389;
    public bool EnableCredSsp { get; init; }
    internal static ConnectionOptions Load()
    {
        const string station=@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
        const string policy=@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
        int auth=Convert.ToInt32(Registry.GetValue(policy,"UserAuthentication",Registry.GetValue(station,"UserAuthentication",1)));
        int layer=Convert.ToInt32(Registry.GetValue(policy,"SecurityLayer",Registry.GetValue(station,"SecurityLayer",0)));
        var options=new ConnectionOptions { Port=Convert.ToInt32(Registry.GetValue(station,"PortNumber",3389)),EnableCredSsp=auth!=0 || layer!=2 };
        string path=Path.Combine(AppContext.BaseDirectory,"rdp-connect.json");
        if(File.Exists(path)) options=JsonSerializer.Deserialize<ConnectionOptions>(File.ReadAllText(path),new JsonSerializerOptions{PropertyNameCaseInsensitive=true}) ?? throw new InvalidOperationException("Invalid connection options.");
        options.Validate(auth,layer);
        return options;
    }
    internal void Validate(int requiredNla,int securityLayer)
    {
        if(!IPAddress.TryParse(Server,out var address) || !IPAddress.IsLoopback(address)) throw new InvalidOperationException("Only numeric loopback server addresses are permitted.");
        if(Port<1 || Port>65535) throw new InvalidOperationException("Invalid RDP port.");
        if(!EnableCredSsp && (requiredNla!=0 || securityLayer!=2)) throw new InvalidOperationException("Interactive login requires the existing server to allow it and require TLS. Server security settings were not changed.");
    }
}
