using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AgentDesk.Core;
using Microsoft.Win32.SafeHandles;

[assembly: InternalsVisibleTo("AgentDesk.TextInputHostTests")]

namespace AgentDesk.Broker;

// Scoped to one cleanup check, including the Core commit. A PID cannot be reused while its original
// process object is held. Each observation still checks its exit state, birth, image, session and SID.
[SupportedOSPlatform("windows")]
internal sealed class TextInputHostVerifier : ISystemWindowVerifier
{
    const string Package="MicrosoftWindows.Client.CBS_cw5n1h2txyewy";
    const string Image="TextInputHost.exe";
    const uint QueryLimitedInformation=0x1000, Synchronize=0x100000, WaitTimeout=258;
    readonly Dictionary<int,(SafeProcessHandle Handle,long Birth)> processes=[];
    readonly object sync=new();
    InstalledImage? image;
    bool disposed;
    public string? FailureReason {get;private set;}

    public SystemWindowEvidence? Verify(int pid,int expectedSessionId,long hwnd)
    {
        lock(sync)
        {
            FailureReason=null;
            try
            {
                if(disposed || pid<=0 || expectedSessionId<=0 || hwnd==0 ||
                    !ProcessIdToSessionId((uint)Environment.ProcessId,out uint parentSession) || expectedSessionId==parentSession)
                    throw Refused("无法确认独立的原始 Windows 会话。");
                if(processes.TryGetValue(pid,out var pinned))
                {
                    long birth=VerifyProcess(pinned.Handle,pid,expectedSessionId,image!.Path);
                    if(birth!=pinned.Birth) throw Refused("原进程的启动时间已改变。");
                    return Evidence(birth);
                }
                var process=OpenProcess(QueryLimitedInformation|Synchronize,false,(uint)pid);
                bool retained=false;
                try
                {
                    if(process.IsInvalid) throw Refused("无法以受限查询权限打开指定进程。");
                    string path=InstalledPath();
                    long birth=VerifyProcess(process,pid,expectedSessionId,path);
                    image??=new InstalledImage(path);
                    if(VerifyProcess(process,pid,expectedSessionId,path)!=birth)
                        throw Refused("进程在签名验证期间已变化。");
                    processes.Add(pid,(process,birth));
                    retained=true;
                    return Evidence(birth);
                }
                finally {if(!retained) process.Dispose();}
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or Win32Exception or
                System.Security.SecurityException or System.Security.Cryptography.CryptographicException or
                ArgumentException or OverflowException or PlatformNotSupportedException or TypeLoadException or DllNotFoundException)
            {
                FailureReason=e is VerificationFailure ? e.Message : "Windows 无法确认指定进程、系统文件或其签名。";
                return null;
            }
            SystemWindowEvidence Evidence(long birth) => new(pid,expectedSessionId,hwnd,birth,image!.Path,
                "Valid",image.Signer,ControllerBackend.TextInputWindowClass);
        }
    }

    public void Dispose()
    {
        lock(sync)
        {
            disposed=true;
            foreach(var pinned in processes.Values) pinned.Handle.Dispose();
            processes.Clear();
            image?.Dispose();
            image=null;
        }
    }

    static long VerifyProcess(SafeProcessHandle process,int pid,int session,string path)
    {
        if(GetProcessId(process)!=pid || ReadLiveBirth(process) is not long birth)
            throw Refused("原进程已退出，或无法确认进程及启动时间。");
        if(!OpenProcessToken(process,8,out var token)) throw Refused("无法读取指定进程的会话及账户。");
        using(token)
        {
            if(!GetTokenInformation(token,12,out uint tokenSession,4,out int bytes) || bytes!=4 || tokenSession!=session)
                throw Refused("指定进程不在任务的原 Windows 会话中。");
            using var account=new WindowsIdentity(token.DangerousGetHandle());
            using var current=WindowsIdentity.GetCurrent();
            if(account.User==null || account.User!=current.User)
                throw Refused("系统窗口的进程账户与工位账户不一致。");
        }
        var name=new StringBuilder(32768);
        int size=name.Capacity;
        if(!QueryFullProcessImageNameW(process,0,name,ref size) || !StringComparer.OrdinalIgnoreCase.Equals(path,name.ToString()))
            throw Refused("进程映像与 Windows 固定的 TextInputHost 路径不一致。");
        if(WaitForSingleObject(process,0)!=WaitTimeout) throw Refused("进程在验证期间已退出。");
        return birth;
    }

    internal static long? ReadLiveBirth(SafeProcessHandle process)
    {
        if(WaitForSingleObject(process,0)!=WaitTimeout || !GetExitCodeProcess(process,out uint exit) || exit!=259 ||
            !GetProcessTimes(process,out long created,out _,out _,out _) || created<=0) return null;
        return DateTime.FromFileTimeUtc(created).Ticks;
    }

    internal static string InstalledPath()
    {
        var system=new StringBuilder(32768);
        uint size=GetSystemWindowsDirectoryW(system,(uint)system.Capacity);
        if(size==0 || size>=system.Capacity) throw Refused("无法读取系统 Windows 目录。");
        string path=system.ToString();
        if(path.Length<3 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\')
            throw Refused("Windows 目录不在可确认的本地卷上。");
        return Path.Combine(path,"SystemApps",Package,Image);
    }

    // Fixed-file-only diagnostic used by the private regression; it cannot accept a file or PID.
    internal static string VerifyInstalledImage()
    {
        using var pinned=new InstalledImage(InstalledPath());
        return pinned.Signer;
    }

    sealed class InstalledImage:IDisposable
    {
        readonly List<SafeFileHandle> handles=[];
        internal string Path {get;}
        internal string Signer {get;}

        internal InstalledImage(string path)
        {
            Path=path;
            try
            {
                var parents=new Stack<DirectoryInfo>();
                for(var dir=new FileInfo(path).Directory;dir!=null;dir=dir.Parent) parents.Push(dir);
                while(parents.TryPop(out var dir)) Pin(dir.FullName,true);
                var file=Pin(path,false);
                Signer=WindowsImageSignature.Verify(file,path) ??
                    throw Refused("Windows 本地信任验证未能确认此映像的有效 Microsoft Windows 签名。");
            }
            catch {Dispose();throw;}
        }
        SafeFileHandle Pin(string path,bool directory)
        {
            const uint readControl=0x20000, fileReadAttributes=0x80, genericRead=0x80000000;
            const uint openReparsePoint=0x00200000, backupSemantics=0x02000000;
            var handle=CreateFileW(path,readControl|(directory?fileReadAttributes:genericRead),
                directory?FileShare.ReadWrite:FileShare.Read,IntPtr.Zero,3,openReparsePoint|backupSemantics,IntPtr.Zero);
            handles.Add(handle); // Pin parents against rename; deny writes and deletes to the verified executable.
            if(handle.IsInvalid || !GetFileInformationByHandle(handle,out var info) ||
                (info.Attributes&FileAttributes.ReparsePoint)!=0 || ((info.Attributes&FileAttributes.Directory)!=0)!=directory)
                throw Refused("无法锁定固定的系统路径，或其中存在重解析点。");
            var resolved=new StringBuilder(32768);
            uint length=GetFinalPathNameByHandleW(handle,resolved,(uint)resolved.Capacity,0);
            if(length==0 || length>=resolved.Capacity || !StringComparer.OrdinalIgnoreCase.Equals(resolved.ToString(),@"\\?\"+path))
                throw Refused("已打开对象的最终系统路径不一致。");
            uint status=GetSecurityInfo(handle,1,5,out _,out _,out _,out _,out var sd); // owner and DACL, by handle
            if(status!=0 || sd==IntPtr.Zero) throw Refused("无法核对系统路径的所有者与访问权限。");
            try
            {
                byte[] bytes=new byte[checked((int)GetSecurityDescriptorLength(sd))];
                Marshal.Copy(sd,bytes,0,bytes.Length);
                ValidateSecurity(new RawSecurityDescriptor(bytes,0),directory && path==System.IO.Path.GetPathRoot(path));
            }
            finally {LocalFree(sd);}
            return handle;
        }
        public void Dispose()
        {
            for(int i=handles.Count-1;i>=0;i--) handles[i].Dispose();
            handles.Clear();
        }
    }

    internal static void ValidateSecurity(RawSecurityDescriptor descriptor,bool driveRoot)
    {
        // Windows protects inbox system apps using these servicing/administrative principals.
        static bool Trusted(SecurityIdentifier? sid)=>sid?.Value is "S-1-5-18" or "S-1-5-32-544" or
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller
        if(!Trusted(descriptor.Owner) || !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || descriptor.DiscretionaryAcl==null)
            throw Refused("系统路径的所有者或访问控制表不可信。");
        // Creating an unrelated directory at the drive root grants no authority over the existing Windows directory.
        const int unsafeRights=0x40000000|0x10000000|0x10000|0x40000|0x80000|2|4|0x10|0x40|0x100;
        int forbidden=driveRoot?unsafeRights & ~4:unsafeRights;
        foreach(var entry in descriptor.DiscretionaryAcl)
        {
            if((entry.AceFlags&AceFlags.InheritOnly)!=0) continue;
            if(entry is not QualifiedAce acl) throw Refused("无法证明系统路径的访问控制项安全。");
            if(acl.AceQualifier==AceQualifier.AccessDenied) continue;
            if(acl.AceQualifier!=AceQualifier.AccessAllowed || !Trusted(acl.SecurityIdentifier) && (acl.AccessMask&forbidden)!=0)
                throw Refused("系统映像路径允许非受信任账户修改。");
        }
    }

    sealed class VerificationFailure(string message):IOException(message);
    static VerificationFailure Refused(string message)=>new(message);

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoByHandle
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Written;
        public uint Volume,SizeHigh,SizeLow,Links,IdHigh,IdLow;
    }
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern bool GetExitCodeProcess(SafeProcessHandle process,out uint exit);
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern bool ProcessIdToSessionId(uint pid,out uint session);
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern bool GetProcessTimes(SafeProcessHandle process,out long created,out long exit,out long kernel,out long user);
    [DllImport("advapi32.dll",ExactSpelling=true)] static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll",ExactSpelling=true)] static extern bool GetTokenInformation(SafeAccessTokenHandle token,int type,out uint value,int size,out int returned);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,StringBuilder name,ref int size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern uint GetSystemWindowsDirectoryW(StringBuilder path,uint size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern SafeFileHandle CreateFileW(string path,uint access,FileShare share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfoByHandle info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle,StringBuilder path,uint size,uint flags);
    [DllImport("advapi32.dll",ExactSpelling=true)] static extern uint GetSecurityInfo(SafeFileHandle handle,uint type,uint requested,out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr sd);
    [DllImport("advapi32.dll",ExactSpelling=true)] static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll",ExactSpelling=true)] static extern IntPtr LocalFree(IntPtr memory);
}

internal static class WindowsImageSignature
{
    private const string WindowsSigner = "Microsoft Windows";
    private const uint NoUi = 2, VerifyState = 1, CloseState = 2, CatalogChoice = 2;
    private const uint CacheOnly = 0x1000, DisallowMd2Md4 = 0x2000, CheckRevocationExceptRoot = 0x80;
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    // The caller holds the opened, non-replaceable member and its resolved path for this check.
    internal static string? Verify(SafeFileHandle file, string path)
    {
        if (!OperatingSystem.IsWindows() || file.IsInvalid || file.IsClosed) return null;
        bool retained = false;
        try
        {
            file.DangerousAddRef(ref retained);
            return VerifyCatalog(file, path) ? WindowsSigner : null;
        }
        finally { if (retained) file.DangerousRelease(); }
    }

    private static bool VerifyCatalog(SafeFileHandle file, string path)
    {
        if (!CryptCATAdminAcquireContext2(out var admin, 0, "SHA256", 0, 0)) return false;
        try
        {
            uint length = 0;
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref length, null, 0) || length != 32) return false;
            var hash = new byte[length];
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref length, hash, 0) || length != hash.Length) return false;
            var hashPin = GCHandle.Alloc(hash, GCHandleType.Pinned);
            try
            {
                nint catalog = CryptCATAdminEnumCatalogFromHash(admin, hash, length, 0, 0);
                try
                {
                    while (catalog != 0)
                    {
                        var info = new CatalogInfo { Size = (uint)Marshal.SizeOf<CatalogInfo>() };
                        if (CryptCATCatalogInfoFromContext(catalog, ref info, 0))
                        {
                            var subject = new CatalogMember
                            {
                                Size = (uint)Marshal.SizeOf<CatalogMember>(),
                                CatalogPath = info.Path,
                                MemberTag = Convert.ToHexString(hash),
                                MemberPath = path,
                                File = file.DangerousGetHandle(),
                                Hash = hashPin.AddrOfPinnedObject(),
                                HashLength = length,
                                Admin = admin
                            };
                            if (VerifyMember(subject)) return true;
                        }
                        // Continuing the native enumeration consumes the previous catalog context.
                        catalog = NextCatalog(admin, hash, length, 0, ref catalog);
                    }
                }
                finally { if (catalog != 0) CryptCATAdminReleaseCatalogContext(admin, catalog, 0); }
            }
            finally { hashPin.Free(); }
        }
        finally { CryptCATAdminReleaseContext(admin, 0); }
        return false;
    }

    private static bool VerifyMember(CatalogMember member)
    {
        var payload = Marshal.AllocHGlobal(Marshal.SizeOf<CatalogMember>());
        try
        {
            Marshal.StructureToPtr(member, payload, false);
            try
            {
                var trust = new TrustData
                {
                    Size = (uint)Marshal.SizeOf<TrustData>(), Ui = NoUi, Choice = CatalogChoice, Subject = payload,
                    Action = VerifyState, Flags = CacheOnly | DisallowMd2Md4 | CheckRevocationExceptRoot
                };
                var policy = GenericVerifyV2;
                try { return WinVerifyTrust(-1, ref policy, ref trust) == 0 && HasWindowsSigner(trust.State); }
                finally
                {
                    trust.Action = CloseState;
                    WinVerifyTrust(-1, ref policy, ref trust);
                }
            }
            finally { Marshal.DestroyStructure<CatalogMember>(payload); }
        }
        finally { Marshal.FreeHGlobal(payload); }
    }

    private static bool HasWindowsSigner(nint state)
    {
        if (state == 0) return false;
        nint provider = WTHelperProvDataFromStateData(state);
        if (provider == 0) return false;
        nint signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == 0 || Marshal.ReadInt32(signer) < Marshal.SizeOf<ProviderSigner>()) return false;
        var primary = Marshal.PtrToStructure<ProviderSigner>(signer);
        if (primary.Error != 0 || primary.Chain == 0) return false;
        // Pin the verified chain to a production Microsoft root, even if other roots are locally trusted.
        var parameters = new ChainPolicyParameters { Size = (uint)Marshal.SizeOf<ChainPolicyParameters>() };
        var status = new ChainPolicyStatus { Size = (uint)Marshal.SizeOf<ChainPolicyStatus>() };
        if (!CertVerifyCertificateChainPolicy(7, primary.Chain, ref parameters, ref status) || status.Error != 0) return false;
        nint leaf = WTHelperGetProvCertFromChain(signer, 0);
        if (leaf == 0 || Marshal.ReadInt32(leaf) < Marshal.SizeOf<ProviderCertificateHeader>()) return false;
        nint certificate = Marshal.PtrToStructure<ProviderCertificateHeader>(leaf).Certificate;
        return certificate != 0 && NameAttribute(certificate, "2.5.4.3") == WindowsSigner &&
            NameAttribute(certificate, "2.5.4.10") == "Microsoft Corporation";
    }

    private static string? NameAttribute(nint certificate, string oid)
    {
        const uint attribute = 3;
        uint count = CertGetNameStringW(certificate, attribute, 0, oid, null, 0);
        if (count < 2 || count > 256) return null;
        var text = new StringBuilder((int)count);
        return CertGetNameStringW(certificate, attribute, 0, oid, text, count) == count && text.Length == count - 1
            ? text.ToString() : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CatalogInfo
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Path;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CatalogMember
    {
        internal uint Size, Version;
        internal string CatalogPath, MemberTag, MemberPath;
        internal nint File, Hash;
        internal uint HashLength;
        internal nint Catalog, Admin;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal nint Callback, Sip;
        internal uint Ui, Revocation, Choice;
        internal nint Subject;
        internal uint Action;
        internal nint State, Url;
        internal uint Flags, Context;
        internal nint SignatureSettings;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderSigner
    {
        internal uint Size, AsOfLow, AsOfHigh, CertificateCount;
        internal nint Certificates;
        internal uint Type;
        internal nint SignerInfo;
        internal uint Error, CounterSignerCount;
        internal nint CounterSigners, Chain;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificateHeader { internal uint Size; internal nint Certificate; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ChainPolicyParameters { internal uint Size, Flags; internal nint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ChainPolicyStatus { internal uint Size, Error; internal int Chain, Element; internal nint Extra; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptCATAdminAcquireContext2(out nint admin, nint subsystem, string algorithm, nint strongPolicy, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(nint admin, SafeFileHandle file, ref uint count, [Out] byte[]? hash, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint CryptCATAdminEnumCatalogFromHash(nint admin, byte[] hash, uint count, uint flags, nint previous);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", EntryPoint = "CryptCATAdminEnumCatalogFromHash", ExactSpelling = true)]
    private static extern nint NextCatalog(nint admin, byte[] hash, uint count, uint flags, ref nint previous);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern bool CryptCATCatalogInfoFromContext(nint catalog, ref CatalogInfo info, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern bool CryptCATAdminReleaseCatalogContext(nint admin, nint catalog, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern bool CryptCATAdminReleaseContext(nint admin, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint index, bool countersigner, uint counterIndex);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint index);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", ExactSpelling = true)]
    private static extern bool CertVerifyCertificateChainPolicy(nint policy, nint chain, ref ChainPolicyParameters parameters, ref ChainPolicyStatus status);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CertGetNameStringW(nint certificate, uint type, uint flags, [MarshalAs(UnmanagedType.LPStr)] string oid, StringBuilder? output, uint count);
}
