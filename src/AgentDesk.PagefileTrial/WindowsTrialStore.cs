using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AgentDesk.PagefileTrial;

internal sealed class WindowsTrialStore : ITrialStore
{
    const string StateName="state.json", LockName="state.lock";
    const uint ReadControl=0x20000, ReadAttributes=0x80, ReadData=1, AddFile=2, Traverse=0x20;
    const int MaxStateBytes=8192;
    static readonly SecurityIdentifier Admins=new(WellKnownSidType.BuiltinAdministratorsSid,null);
    static readonly SecurityIdentifier SystemSid=new(WellKnownSidType.LocalSystemSid,null);
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    readonly object sync=new();
    readonly string directory;
    Lease? active;

    internal WindowsTrialStore(string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.Length<4 || !char.IsAsciiLetter(directory[0]) ||
            directory[1]!=':' || directory[2]!='\\' || directory.AsSpan(2).Contains(':'))
            throw new ArgumentException("The pagefile trial store needs an absolute local drive path.",nameof(directory));
        this.directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (this.directory==Path.GetPathRoot(this.directory)) throw new ArgumentException("A store directory is required.",nameof(directory));
    }

    public IDisposable Acquire()
    {
        lock(sync)
        {
            if (active!=null) throw new IOException("The pagefile trial store is already locked.");
            var lease=new Lease(this);
            try
            {
                var segments=new Stack<DirectoryInfo>();
                for (var d=new DirectoryInfo(directory);d!=null;d=d.Parent) segments.Push(d);
                while (segments.TryPop(out var entry))
                {
                    bool leaf=segments.Count==0;
                    uint rights=ReadAttributes | (leaf ? ReadControl|AddFile|Traverse : 0);
                    var handle=Open(entry.FullName,rights,FileShare.ReadWrite,allowMissing:leaf);
                    if (handle==null)
                    {
                        entry.Create(DirectoryAcl());
                        handle=Open(entry.FullName,rights,FileShare.ReadWrite,false)!;
                    }
                    lease.Handles.Add(handle); // Pin every ancestor against deletion or rename until the operation finishes.
                    CheckObject(handle,entry.FullName,isDirectory:true,verifyAcl:leaf);
                }
                string path=Path.Combine(directory,LockName);
                var existing=Open(path,ReadControl|ReadAttributes|ReadData,FileShare.None,true);
                if (existing!=null)
                {
                    lease.Handles.Add(existing);
                    CheckObject(existing,path,false,true);
                }
                else
                {
                    var created=NewFile(path);
                    lease.Handles.Add(created);
                    CheckObject(created.SafeFileHandle,path,false,true);
                }
                using var state=OpenState();
                active=lease;
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }
    }

    sealed class Lease(WindowsTrialStore owner) : IDisposable
    {
        internal List<IDisposable> Handles { get; }=[];
        public void Dispose()
        {
            lock(owner.sync)
            {
                for (int i=Handles.Count-1;i>=0;i--) Handles[i].Dispose();
                Handles.Clear();
                if (ReferenceEquals(owner.active,this)) owner.active=null;
            }
        }
    }

    public TrialState? Read()
    {
        lock(sync)
        {
            RequireLock();
            using var state=OpenState();
            if(state==null) return null;
            using var file=new FileStream(state,FileAccess.Read);
            if(file.Length is <1 or >MaxStateBytes) throw new InvalidDataException("Invalid pagefile backup size.");
            var bytes=new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return Parse(bytes);
        }
    }

    internal static TrialState Parse(byte[] bytes)
    {
        using var json=JsonDocument.Parse(bytes);
        if(json.RootElement.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("Invalid pagefile backup.");
        var required=new HashSet<string>(["version","machineId","original","phase","originalKind"],StringComparer.Ordinal);
        foreach(var field in json.RootElement.EnumerateObject())
            if(!required.Remove(field.Name)) throw new InvalidDataException("Duplicate or unknown pagefile backup field.");
        if(required.Count!=0) throw new InvalidDataException("Incomplete pagefile backup.");
        var original=json.RootElement.GetProperty("original");
        if(json.RootElement.GetProperty("version").ValueKind!=JsonValueKind.Number ||
            original.ValueKind!=JsonValueKind.Array || original.EnumerateArray().Any(item=>item.ValueKind!=JsonValueKind.String))
            throw new InvalidDataException("Pagefile backup requires an integer version and an array of original strings.");
        var data=json.RootElement.Deserialize<TrialState>(Json) ?? throw new InvalidDataException("Invalid pagefile backup.");
        Validate(data);
        return data;
    }

    static void Validate(TrialState data)
    {
        if (data.Version!=1 || string.IsNullOrWhiteSpace(data.MachineId) || data.Phase is not ("prepared" or "applied" or "restored") ||
            data.OriginalKind!="MultiString" || data.Original==null || data.Original.Any(value=>value==null) ||
            !PagefilePlans.IsSupportedOriginal(data.Original))
            throw new InvalidDataException("Invalid pagefile trial backup.");
    }

    internal static void RequireSameBackup(TrialState current,TrialState next)
    {
        if(current.Version!=next.Version || current.MachineId!=next.MachineId || current.OriginalKind!=next.OriginalKind ||
            !current.Original.SequenceEqual(next.Original,StringComparer.Ordinal))
            throw new InvalidDataException("A pagefile trial update cannot change the original strings or machine identity.");
    }

    public void Create(TrialState state) => Write(state,false);
    public void Replace(TrialState state) => Write(state,true);

    void Write(TrialState state,bool replace)
    {
        lock(sync)
        {
            RequireLock();
            // Work on one private snapshot: the caller's REG_MULTI_SZ array is mutable.
            state=state with {Original=state.Original?.ToArray() ?? throw new InvalidDataException("Missing original pagefile strings.")};
            Validate(state);
            var current=Read();
            if(replace!=(current!=null)) throw new IOException(replace?"Pagefile backup is missing.":"Pagefile backup already exists.");
            if(current!=null) RequireSameBackup(current,state);
            var bytes=JsonSerializer.SerializeToUtf8Bytes(state,Json);
            if(bytes.Length>MaxStateBytes) throw new InvalidDataException("Pagefile backup is too large.");
            string temp=Path.Combine(directory,"pending-"+Guid.NewGuid().ToString("N")+".tmp");
            using var file=NewFile(temp);
            bool renamed=false;
            try
            {
                CheckObject(file.SafeFileHandle,temp,false,true);
                file.Write(bytes);
                file.Flush(flushToDisk:true);
                Rename(file.SafeFileHandle,Path.Combine(directory,StateName),replace);
                renamed=true;
            }
            finally
            {
                // Delete only the temporary object we created. Never follow a pathname to clean up.
                if(!renamed) SetFileInformationByHandle(file.SafeFileHandle,4,[1,0,0,0],4);
            }
        }
    }

    Lease RequireLock() => active ?? throw new InvalidOperationException("Pagefile trial store lock required.");

    SafeFileHandle? OpenState()
    {
        string path=Path.Combine(directory,StateName);
        var handle=Open(path,ReadData|ReadControl|ReadAttributes,FileShare.Read,true);
        if(handle==null) return null;
        try { CheckObject(handle,path,false,true); return handle; }
        catch { handle.Dispose(); throw; }
    }

    static SecurityIdentifier Owner()
    {
        using var who=WindowsIdentity.GetCurrent();
        return who.User==SystemSid ? SystemSid : Admins;
    }

    static DirectorySecurity DirectoryAcl()
    {
        var acl=new DirectorySecurity();
        acl.SetOwner(Owner());
        acl.SetAccessRuleProtection(true,false);
        foreach(var group in new[]{Admins,SystemSid})
            acl.AddAccessRule(new FileSystemAccessRule(group,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        return acl;
    }

    static FileStream NewFile(string path)
    {
        var acl=new FileSecurity();
        acl.SetOwner(Owner());
        acl.SetAccessRuleProtection(true,false);
        foreach(var group in new[]{Admins,SystemSid})
            acl.AddAccessRule(new FileSystemAccessRule(group,FileSystemRights.FullControl,AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew,FileSystemRights.FullControl,FileShare.None,4096,FileOptions.WriteThrough,acl);
    }

    internal static void VerifyDescriptor(RawSecurityDescriptor sd)
    {
        if(sd.Owner!=Admins && sd.Owner!=SystemSid || !sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) ||
            !sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || sd.DiscretionaryAcl==null)
            throw new UnauthorizedAccessException("Pagefile state requires a protected DACL and an Administrators or SYSTEM owner.");
        bool admin=false,system=false;
        foreach(GenericAce entry in sd.DiscretionaryAcl)
        {
            if(entry is not CommonAce ace || ace.IsCallback || ace.AceQualifier!=AceQualifier.AccessAllowed ||
                ace.SecurityIdentifier!=Admins && ace.SecurityIdentifier!=SystemSid ||
                (ace.AceFlags & (AceFlags.Inherited|AceFlags.InheritOnly))!=0 || ace.AccessMask==0)
                throw new UnauthorizedAccessException("Unexpected access rule on pagefile state.");
            admin|=ace.SecurityIdentifier==Admins;
            system|=ace.SecurityIdentifier==SystemSid;
        }
        if(!admin || !system) throw new UnauthorizedAccessException("Pagefile state must grant access to Administrators and SYSTEM.");
    }

    internal static void CheckType(FileAttributes attributes,uint links,bool isDirectory)
    {
        if(attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory)!=isDirectory ||
            !isDirectory && links!=1) throw new IOException("Pagefile state cannot use a reparse point, hard link or unexpected object type.");
    }

    static void CheckObject(SafeFileHandle handle,string expectedPath,bool isDirectory,bool verifyAcl)
    {
        if(!GetFileInformationByHandle(handle,out var info)) throw Error("Cannot inspect pagefile state object.");
        CheckType(info.Attributes,info.Links,isDirectory);
        var path=new StringBuilder(32768);
        uint size=GetFinalPathNameByHandle(handle,path,(uint)path.Capacity,0);
        if(size==0 || size>=path.Capacity) throw Error("Cannot identify pagefile state path.");
        if(!string.Equals(path.ToString(),@"\\?\"+expectedPath,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Pagefile state resolved to a different location.");
        if(!verifyAcl) return;
        uint status=GetSecurityInfo(handle,1,5,out _,out _,out _,out _,out var descriptor);
        if(status!=0) throw new IOException("Cannot inspect pagefile state security.",new Win32Exception((int)status));
        try
        {
            byte[] bytes=new byte[checked((int)GetSecurityDescriptorLength(descriptor))];
            Marshal.Copy(descriptor,bytes,0,bytes.Length);
            VerifyDescriptor(new RawSecurityDescriptor(bytes,0));
        }
        finally { LocalFree(descriptor); }
    }

    static SafeFileHandle? Open(string path,uint access,FileShare share,bool allowMissing)
    {
        const uint flags=0x02000000|0x00200000; // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
        var handle=CreateFile(path,access,share,IntPtr.Zero,3,flags,IntPtr.Zero);
        if(!handle.IsInvalid) return handle;
        int error=Marshal.GetLastPInvokeError();
        handle.Dispose();
        if(allowMissing && error==2) return null; // only FILE_NOT_FOUND, never an inaccessible ancestor
        throw new IOException("Cannot safely open pagefile state: "+Path.GetFileName(path),new Win32Exception(error));
    }

    // Rename the open source object into the ACL-verified directory. All path ancestors remain pinned.
    internal static void Rename(SafeFileHandle file,string destination,bool replace)
    {
        int rootOffset=IntPtr.Size, lengthOffset=rootOffset+IntPtr.Size, nameOffset=lengthOffset+4;
        byte[] filename=Encoding.Unicode.GetBytes(destination);
        byte[] info=new byte[nameOffset+filename.Length+2];
        info[0]=(byte)(replace?1:0);
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset),filename.Length);
        filename.CopyTo(info,nameOffset);
        if(!SetFileInformationByHandle(file,3,info,(uint)info.Length)) throw Error("Cannot publish pagefile backup atomically.");
    }

    static IOException Error(string message) => new(message,new Win32Exception(Marshal.GetLastPInvokeError()));

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoByHandle
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Written;
        public uint Volume,SizeHigh,SizeLow,Links,IdHigh,IdLow;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path,uint access,FileShare share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInfoByHandle info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern uint GetFinalPathNameByHandle(SafeFileHandle file,StringBuilder path,uint length,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetFileInformationByHandle(SafeFileHandle file,int infoClass,byte[] data,uint length);
    [DllImport("advapi32.dll")] static extern uint GetSecurityInfo(SafeFileHandle handle,uint type,uint requested,out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr sd);
    [DllImport("advapi32.dll")] static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
}
