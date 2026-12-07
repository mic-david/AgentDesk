using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace AgentDesk.PagefileTrial;

internal sealed record PagefileReading(string Path, ulong AllocatedBytes, ulong InUseBytes, ulong PeakUseBytes);

internal sealed record CapacityReading(PagefileReading[] Pagefiles, ulong CommitBytes, ulong CommitLimitBytes,
    ulong CommitPeakBytes, ulong PhysicalBytes, ulong PhysicalAvailableBytes, ulong DiskFreeBytes, DateTimeOffset ObservedUtc);

internal static class WindowsMetrics
{
    internal static CapacityReading Read()
    {
        var size = (uint)Marshal.SizeOf<PerformanceInformation>();
        var performance = new PerformanceInformation { Size = size };
        if (!GetPerformanceInfo(ref performance, size))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetPerformanceInfo failed.");
        if (performance.PageSize == 0 || performance.PhysicalTotal == 0 || performance.CommitLimit == 0)
            throw new InvalidDataException("GetPerformanceInfo returned incomplete system memory counters.");

        ulong Bytes(nuint pages) => checked((ulong)pages * (ulong)performance.PageSize);

        List<PagefileReading> pagefiles = [];
        Exception? callbackError = null;
        bool Collect(nint context, ref PagefileInformation info, nint name)
        {
            try
            {
                string? path = Marshal.PtrToStringUni(name);
                if (string.IsNullOrWhiteSpace(path))
                    throw new InvalidDataException("EnumPageFilesW returned an empty paging file name.");
                // PSAPI can report a DOS device prefix. Preserve other device names as-is so that an
                // unrecognized volume can never be mistaken for the trial's single C: paging file.
                if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
                    path = path[4..];
                pagefiles.Add(new(path, Bytes(info.TotalSize), Bytes(info.TotalInUse), Bytes(info.PeakUsage)));
                return true;
            }
            catch (Exception error)
            {
                callbackError = error;
                return false;
            }
        }
        bool enumerated = EnumPageFilesW(Collect, 0);
        int enumerationError = Marshal.GetLastPInvokeError();
        if (callbackError is not null) throw new InvalidDataException("Cannot read an installed paging file.", callbackError);
        if (!enumerated) throw new Win32Exception(enumerationError, "EnumPageFilesW failed.");
        if (!GetDiskFreeSpaceExW(@"C:\", out ulong availableToCaller, out _, out ulong freeOnVolume))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot read free space on C:.");

        return new(pagefiles.ToArray(), Bytes(performance.CommitTotal), Bytes(performance.CommitLimit),
            Bytes(performance.CommitPeak), Bytes(performance.PhysicalTotal), Bytes(performance.PhysicalAvailable),
            Math.Min(availableToCaller, freeOnVolume), DateTimeOffset.UtcNow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        internal uint Size;
        internal nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache,
            KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        internal uint HandleCount, ProcessCount, ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PagefileInformation
    {
        internal uint Size, Reserved;
        internal nuint TotalSize, TotalInUse, PeakUsage;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool FileCallback(nint context, ref PagefileInformation pagefile, nint name);

    [DllImport("psapi.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(ref PerformanceInformation info, uint size);

    [DllImport("psapi.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumPageFilesW(FileCallback callback, nint context);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string root, out ulong availableToCaller, out ulong total, out ulong freeOnVolume);
}
