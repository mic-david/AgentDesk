using System.Runtime.InteropServices;

namespace AiDesktopSeat.Core;

public static class NativeWts
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SessionInfoLevel1
    {
        public int Id, State, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 33)] public string Station;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string User;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 18)] public string Domain;
        public long Logon, Connect, Disconnect, LastInput, Current;
        public uint IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames, IncomingCompressed, OutgoingCompressed;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SessionInfoEx { public int Level; public SessionInfoLevel1 Data; }

    public static DateTimeOffset SessionLogonTime(int session)
    {
        if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, 25, out var data, out uint size))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (size < Marshal.SizeOf<SessionInfoEx>()) throw new InvalidDataException("Incomplete Windows session instance.");
            var value = Marshal.PtrToStructure<SessionInfoEx>(data);
            if (value.Level != 1 || value.Data.Id != session || value.Data.Logon <= 0)
                throw new InvalidDataException("Windows did not identify this login instance.");
            return DateTimeOffset.FromFileTime(value.Data.Logon);
        }
        finally { WTSFreeMemory(data); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct WtsSessionInfo { public int SessionId; public IntPtr Station; public int State; }
    [DllImport("wtsapi32.dll",SetLastError=true)] private static extern bool WTSEnumerateSessionsW(IntPtr server,int reserved,int version,out IntPtr sessions,out int count);
    public static HashSet<int> EnumerateSessionIds()
    {
        if(!WTSEnumerateSessionsW(IntPtr.Zero,0,1,out var sessions,out int count)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try {
            var result=new HashSet<int>();int step=Marshal.SizeOf<WtsSessionInfo>();
            for(int i=0;i<count;i++) result.Add(Marshal.PtrToStructure<WtsSessionInfo>(sessions+i*step).SessionId);
            return result;
        } finally { WTSFreeMemory(sessions); }
    }
    public static bool IsNewIndependentSession(int candidate,int parent,IReadOnlySet<int> existing) => candidate>0 && candidate!=parent && !existing.Contains(candidate);
    public static HashSet<int> TaskDesktopSessions(int parent)
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero,0,1,out var sessions,out int count))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var result=new HashSet<int>();
            int stride=Marshal.SizeOf<WtsSessionInfo>();
            for (int i=0;i<count;i++)
            {
                var entry=Marshal.PtrToStructure<WtsSessionInfo>(sessions+i*stride);
                // Only the service session, the parent and listener stations can be ignored for an automatic login.
                if (entry.SessionId>0 && entry.SessionId!=parent && entry.State!=6) result.Add(entry.SessionId);
            }
            return result;
        }
        finally { WTSFreeMemory(sessions); }
    }
    public static bool IsOnlyNewIndependentSession(int candidate, int parent, IReadOnlySet<int> before, IReadOnlySet<int> after) =>
        IsNewIndependentSession(candidate, parent, before) && after.Contains(candidate) && after.All(id => before.Contains(id) || id == candidate);

    public static bool IsCurrentAccountRdpSession(int session)
    {
        if(session<=0 || session==System.Diagnostics.Process.GetCurrentProcess().SessionId ||
           !WTSQuerySessionInformationW(IntPtr.Zero,session,16,out var protocol,out var size)) return false;
        try { if(size<2 || Marshal.ReadInt16(protocol)!=2) return false; }
        finally { WTSFreeMemory(protocol); }
        static string? Read(int session,int kind)
        {
            if(!WTSQuerySessionInformationW(IntPtr.Zero,session,kind,out var value,out _)) return null;
            try { return Marshal.PtrToStringUni(value); } finally { WTSFreeMemory(value); }
        }
        string? user=Read(session,5),domain=Read(session,7);
        if(string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(domain)) return false;
        using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();
        try
        {
            var account=new System.Security.Principal.NTAccount(domain,user);
            return identity.User?.Equals(account.Translate(typeof(System.Security.Principal.SecurityIdentifier)))==true;
        }
        catch(System.Security.Principal.IdentityNotMappedException) { return false; }
    }
    public static HashSet<int> OtherUserSessions(int parentSession)
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var sessions, out int count))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var result = new HashSet<int>();
            int stride = Marshal.SizeOf<WtsSessionInfo>();
            for (int i = 0; i < count; i++)
            {
                var session = Marshal.PtrToStructure<WtsSessionInfo>(sessions + i * stride);
                if (session.SessionId <= 0 || session.SessionId == parentSession || session.State is 6 or 8) continue;
                // WTSUserName (5). Preserve sessions whose owner cannot be read.
                if (!WTSQuerySessionInformationW(IntPtr.Zero, session.SessionId, 5, out var ptr, out _))
                {
                    result.Add(session.SessionId);
                    continue;
                }
                try
                {
                    string? user = Marshal.PtrToStringUni(ptr);
                    if (string.Equals(user, Environment.UserName, StringComparison.OrdinalIgnoreCase) ||
                        (string.IsNullOrEmpty(user) && session.State <= 4)) result.Add(session.SessionId);
                }
                finally { WTSFreeMemory(ptr); }
            }
            return result;
        }
        finally { WTSFreeMemory(sessions); }
    }
    private const int WTS_CURRENT_SESSION = -1;
    private const int WTSClientProtocolType = 16;
    private const int WTSIsRemoteSession = 29;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSIsChildSessionsEnabled(out bool enabled);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnableChildSessions(bool enable);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSGetChildSessionId(out uint sessionId);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSLogoffSession(IntPtr hServer, int sessionId, bool bWait);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(
        IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("kernel32.dll")]
    public static extern uint WTSGetActiveConsoleSessionId();

    public static bool IsDisconnected(int session)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero,session,8,out var data,out uint size))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try { return size >= 4 && Marshal.ReadInt32(data) == 4; }
        finally { WTSFreeMemory(data); }
    }

    public static (bool Ok, bool Enabled, int LastError) IsChildSessionsEnabled()
    {
        bool ok = WTSIsChildSessionsEnabled(out bool enabled);
        return (ok, enabled, ok ? 0 : Marshal.GetLastWin32Error());
    }

    public static (bool Ok, int LastError) EnableChildSessions(bool enable)
    {
        bool ok = WTSEnableChildSessions(enable);
        return (ok, ok ? 0 : Marshal.GetLastWin32Error());
    }

    public static (bool Ok, uint? SessionId, int LastError) GetChildSessionId()
    {
        bool ok = WTSGetChildSessionId(out uint id);
        int error = ok ? 0 : Marshal.GetLastWin32Error();
        return NormalizeChildSessionResult(ok, id, error);
    }

    public static (bool Ok, uint? SessionId, int LastError) NormalizeChildSessionResult(bool ok, uint id, int error)
    {
        // This Windows build reports ERROR_NOT_FOUND when the parent has no child yet.
        // Preserve that native code, but allow creation; never swallow access-denied.
        if (!ok) return error == 1168 ? (true, null, error) : (false, null, error);
        return (true, id == uint.MaxValue ? null : id, 0);
    }

    public static (bool Ok, int LastError) LogoffSession(int sessionId, bool wait = true)
    {
        bool ok = WTSLogoffSession(IntPtr.Zero, sessionId, wait);
        return (ok, ok ? 0 : Marshal.GetLastWin32Error());
    }

    public static bool IsCurrentProcessRemoteOrChildSession()
    {
        if (System.Diagnostics.Process.GetCurrentProcess().SessionId <= 0) return false;
        try
        {
            if (WTSQuerySessionInformationW(IntPtr.Zero, WTS_CURRENT_SESSION, WTSIsRemoteSession, out IntPtr ptr, out uint bytes))
            {
                try
                {
                    if (bytes >= 1 && Marshal.ReadByte(ptr) != 0) return true;
                }
                finally { WTSFreeMemory(ptr); }
            }
            if (WTSQuerySessionInformationW(IntPtr.Zero, WTS_CURRENT_SESSION, WTSClientProtocolType, out IntPtr p2, out uint b2))
            {
                try
                {
                    if (b2 >= 2 && Marshal.ReadInt16(p2) == 2) return true;
                }
                finally { WTSFreeMemory(p2); }
            }
        }
        catch { }

        int mySession = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        uint consoleSession = WTSGetActiveConsoleSessionId();
        return consoleSession != 0xFFFFFFFF && mySession != (int)consoleSession;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError=true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError=true)]
    private static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int info, out int value, int length, out int returned);

    public static bool IsAppContainer()
    {
        if (!OpenProcessToken(GetCurrentProcess(),8,out var token)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            if (!GetTokenInformation(token,29,out int value,sizeof(int),out _)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return value != 0;
        }
    }

    public static bool CanStartAgent(int currentSession, int parentSession, bool remoteOrChild) =>
        remoteOrChild && currentSession > 0 && parentSession > 0 && currentSession != parentSession;
}
