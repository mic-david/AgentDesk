using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AiDesktopSeat;

internal static class ControllerProcess
{
    private const uint Inherit = 1;
    private static readonly object StartLock = new();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int kind);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetHandleInformation(IntPtr handle, out uint flags);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    internal static Process Start(ProcessStartInfo info)
    {
        // The broker waits for EOF on its two pipes to the short-lived provisioner.
        // A persistent RDP viewer must not retain any copy of either writer.
        lock (StartLock)
        {
            var changed = new List<IntPtr>(3);
            try
            {
                foreach (int kind in new[] { -10, -11, -12 })
                {
                    var handle = GetStdHandle(kind);
                    if (handle == IntPtr.Zero || handle == new IntPtr(-1) || changed.Contains(handle)) continue;
                    if (!GetHandleInformation(handle, out uint flags))
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (error == 6) continue; // A GUI parent may have no valid console handle.
                        throw new Win32Exception(error);
                    }
                    if ((flags & Inherit) == 0) continue;
                    if (!SetHandleInformation(handle, Inherit, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
                    changed.Add(handle);
                }
                return Process.Start(info) ?? throw new IOException("Could not start the workstation controller.");
            }
            finally
            {
                // The helper still owns these handles and uses them to return its result.
                foreach (var handle in changed) SetHandleInformation(handle, Inherit, Inherit);
            }
        }
    }
}
