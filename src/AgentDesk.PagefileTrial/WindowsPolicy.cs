using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AgentDesk.PagefileTrial;

internal interface IPagefilePolicy
{
    RegistrySetting Read();
    void Change(RegistrySetting expected, RegistrySetting desired, Action beforeWrite);
}

internal sealed class ConflictException(string message) : IOException(message);
internal sealed class WindowsPolicy : IPagefilePolicy
{
    internal const string Subkey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
    internal const string ValueName = "PagingFiles";
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    public RegistrySetting Read()
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hive.OpenSubKey(Subkey, false);
        return key == null ? new("Absent", null) : ReadValue(key);
    }

    private static RegistrySetting ReadValue(RegistryKey key)
    {
        uint size = 0;
        int status = RegQueryValueExW(key.Handle, ValueName, IntPtr.Zero, out uint type, null, ref size);
        if (status == 2) return new("Absent", null);
        if (status != 0) throw new Win32Exception(status);
        if (type != 7) return new($"REG_TYPE_{type}", null);
        if (size is < 4 or > 65536 || size % 2 != 0) return new("MalformedMultiString", null);
        var data = new byte[size];
        status = RegQueryValueExW(key.Handle, ValueName, IntPtr.Zero, out type, data, ref size);
        if (status is 2 or 234 || type != 7 || size != data.Length) throw new ConflictException("PagingFiles changed during the read.");
        if (status != 0) throw new Win32Exception(status);
        return Decode(data);
    }

    internal static RegistrySetting Decode(byte[] data)
    {
        string value;
        try { value = Utf16.GetString(data); }
        catch (DecoderFallbackException) { return new("MalformedMultiString", null); }
        if (!value.EndsWith("\0\0", StringComparison.Ordinal)) return new("MalformedMultiString", null);
        var items = value[..^2].Split('\0');
        if (items.Any(string.IsNullOrEmpty)) return new("MalformedMultiString", null);
        return new("MultiString", items);
    }

    public void Change(RegistrySetting expected, RegistrySetting desired, Action beforeWrite)
    {
        if (desired.Kind != "MultiString" || (!desired.EqualsSetting(PagefilePlans.Target) && !PagefilePlans.IsSupportedOriginal(desired.Values)))
            throw new InvalidDataException("Unsupported configuration.");
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hive.OpenSubKey(Subkey, true) ?? throw new IOException("Memory Management subkey is unavailable.");
        if (!ReadValue(key).EqualsSetting(expected)) throw new ConflictException("PagingFiles changed before the write.");
        beforeWrite();
        key.SetValue(ValueName, desired.Values!, RegistryValueKind.MultiString);
        key.Flush();
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved, out uint type, [Out] byte[]? data, ref uint size);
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
        int error = NetUserModalsGet(null, 2, out IntPtr data);
        if (error != 0) throw new Win32Exception(error);
        try
        {
            IntPtr sid = Marshal.ReadIntPtr(data, IntPtr.Size);
            if (sid == IntPtr.Zero) throw new InvalidDataException("Missing machine SID.");
            return new SecurityIdentifier(sid).Value;
        }
        finally { NetApiBufferFree(data); }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserModalsGet(string? server, int level, out IntPtr data);
    [DllImport("netapi32.dll")] private static extern int NetApiBufferFree(IntPtr data);
}
