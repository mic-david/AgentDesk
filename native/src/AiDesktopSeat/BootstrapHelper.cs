using AiDesktopSeat.Core;
using Microsoft.Win32;

namespace AiDesktopSeat;

/// <summary>
/// 临时一次性启动钩子：仅在新建子会话期间写入当前用户 HKCU\Run，
/// 子会话代理上线（或超时/退出）后立即移除，确保主桌面重启无任何残留自启。
/// </summary>
internal static class BootstrapHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    internal static void ArmAgentBootstrap(string exePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        int parentSession = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        string command=AgentStartup.ShellCommand(exePath,SeatConstants.SeatId,parentSession);
        key.SetValue(SeatConstants.BootstrapRunValueName,command,RegistryValueKind.String);
        if(!string.Equals(key.GetValue(SeatConstants.BootstrapRunValueName) as string,command,StringComparison.Ordinal))
            throw new IOException("Windows 未确认已登记此次工位启动命令。");
        AgentStartup.Record(SeatConstants.SeatId,command.Contains(" --start-seat-agent ")?"portable-entry-registered":"host-entry-registered",parentSession);
    }

    internal static void DisarmAgentBootstrap()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(SeatConstants.BootstrapRunValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    internal static string RegistrationState()
    {
        try
        {
            using var key=Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(SeatConstants.BootstrapRunValueName) is string?"present":"absent";
        }
        catch(UnauthorizedAccessException) { return "unreadable"; }
        catch(System.Security.SecurityException) { return "unreadable"; }
        catch(IOException) { return "unreadable"; }
    }
}
