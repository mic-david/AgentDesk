using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AgentDesk.RendererTrial;

internal sealed class WindowsPolicy : IRendererPolicy
{
    internal const string Subkey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    internal const string Name = "bEnumerateHWBeforeSW";

    public PolicyValue Read()
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hive.OpenSubKey(Subkey, false);
        return ReadValue(key);
    }

    private static PolicyValue ReadValue(RegistryKey? key)
    {
        if (key is null) return PolicyValue.Absent;
        // Query only this value. The metadata distinguishes missing from REG_NONE or malformed DWORD.
        uint size = 0;
        int status = QuerySize(key.Handle, Name, IntPtr.Zero, out uint type, IntPtr.Zero, ref size);
        if (status == 2) return PolicyValue.Absent;
        if (status != 0) throw new Win32Exception(status);
        if (type != 4) return new($"REG_TYPE_{type}", null);
        if (size != sizeof(int)) return new($"MalformedDWord({size} bytes)", null);
        status = QueryDword(key.Handle, Name, IntPtr.Zero, out type, out int value, ref size);
        if (status is 2 or 234 || type != 4 || size != sizeof(int))
            throw new PolicyConflictException("The registry type or value changed during the read.");
        if (status != 0) throw new Win32Exception(status);
        return new("DWord", value);
    }

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode)]
    private static extern int QuerySize(SafeRegistryHandle key, string name, IntPtr reserved, out uint type, IntPtr data, ref uint size);
    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode)]
    private static extern int QueryDword(SafeRegistryHandle key, string name, IntPtr reserved, out uint type, out int data, ref uint size);

    public void Change(PolicyValue expected, PolicyValue desired, Action beforeWrite)
    {
        if (!expected.Supported || !desired.Supported) throw new InvalidDataException("Unsupported registry operation.");
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = desired == PolicyValue.Absent
            ? hive.OpenSubKey(Subkey, true)
            : hive.OpenSubKey(Subkey, true) ?? hive.CreateSubKey(Subkey, true);
        if (ReadValue(key) != expected) throw new PolicyConflictException("The registry value changed before the write.");
        beforeWrite();
        if (desired == PolicyValue.Absent) key?.DeleteValue(Name, true);
        else key!.SetValue(Name, desired.Dword!.Value, RegistryValueKind.DWord);
        key?.Flush();
    }
}

internal static class WindowsHost
{
    internal static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static string MachineId()
    {
        // Bind the journal to the local machine account domain without reading unrelated registry keys.
        int error = NetUserModalsGet(null, 2, out IntPtr data);
        if (error != 0) throw new Win32Exception(error, "Cannot identify this Windows machine.");
        try
        {
            var sid = Marshal.ReadIntPtr(data, IntPtr.Size);
            if (sid == IntPtr.Zero) throw new InvalidDataException("The local machine SID is unavailable.");
            return new SecurityIdentifier(sid).Value;
        }
        finally { NetApiBufferFree(data); }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserModalsGet(string? serverName, int level, out IntPtr buffer);
    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
