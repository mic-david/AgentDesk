using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using AgentDesk.PagefileTrial;
using Microsoft.Win32.SafeHandles;

namespace AgentDesk.PagefileTrial.Tests;

internal static class WindowsTrialStoreTests
{
    internal static void Run()
    {
        const string secure="O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
        WindowsTrialStore.VerifyDescriptor(new RawSecurityDescriptor(secure));
        foreach(string hostile in new[] {
            "O:BUG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)",
            "O:BAG:BAD:(A;;FA;;;SY)(A;;FA;;;BA)",
            "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)",
            "O:BAG:BAD:P(A;;FA;;;BA)",
            "O:BAG:BAD:NO_ACCESS_CONTROL"
        }) Deny<UnauthorizedAccessException>(()=>WindowsTrialStore.VerifyDescriptor(new RawSecurityDescriptor(hostile)));
        Deny<IOException>(()=>WindowsTrialStore.CheckType(FileAttributes.ReparsePoint|FileAttributes.Directory,1,true));
        Deny<IOException>(()=>WindowsTrialStore.CheckType(FileAttributes.ReparsePoint,1,false));
        Deny<IOException>(()=>WindowsTrialStore.CheckType(FileAttributes.Normal,2,false));
        VerifyOriginalStrings();

        var temp=Directory.CreateTempSubdirectory("agentdesk-pagefile-store-");
        var untrusted=temp.CreateSubdirectory("untrusted");
        string unrelated=Path.Combine(untrusted.FullName,"keep.txt");
        File.WriteAllText(unrelated,"leave me");
        string junction=Path.Combine(temp.FullName,"junction");
        try
        {
            var unsafeStore=new WindowsTrialStore(untrusted.FullName);
            Deny<InvalidOperationException>(()=>unsafeStore.Read());
            RejectUntrusted(unsafeStore);
            Directory.CreateDirectory(junction);
            if(MakeJunction(junction,untrusted.FullName))
            {
                if(!File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint)) throw new Exception("Missing test junction.");
                RejectUntrusted(new WindowsTrialStore(junction));
                RejectUntrusted(new WindowsTrialStore(Path.Combine(junction,"new-state")));
                if(Directory.Exists(Path.Combine(untrusted.FullName,"new-state"))) throw new Exception("Store traversed an ancestor junction.");
            }
            if(File.ReadAllText(unrelated)!="leave me" || File.Exists(Path.Combine(untrusted.FullName,"state.lock")))
                throw new Exception("Rejected directory was modified.");
            TestPublish(temp.FullName);
        }
        finally
        {
            // Only our own entries are removed. Directory.Delete on the junction itself never recurses into its target.
            if(Directory.Exists(junction)) Directory.Delete(junction);
            File.Delete(unrelated);
            untrusted.Delete();
            temp.Delete();
        }
        Console.WriteLine("PASS pagefile store descriptor, path, hardlink, JSON and handle-rename checks");
    }

    static void VerifyOriginalStrings()
    {
        const string backup="""{"version":1,"machineId":"test","original":["?:\\pagefile.sys"],"phase":"prepared","originalKind":"MultiString"}""";
        static TrialState Parse(string json) => WindowsTrialStore.Parse(Encoding.UTF8.GetBytes(json));
        var saved=Parse(backup);
        if(!saved.Original.SequenceEqual([@"?:\pagefile.sys"],StringComparer.Ordinal)) throw new Exception("Managed pagefile backup did not round-trip.");
        var mixed=Parse(backup.Replace(@"?:\\pagefile.sys",@"c:\\PAGEFILE.SYS 0 0"));
        if(mixed.Original.Single()!=@"c:\PAGEFILE.SYS 0 0") throw new Exception("Snapshot lost the exact registry spelling.");
        Deny<InvalidDataException>(()=>Parse(backup.Replace("\"MultiString\"","\"String\"")));
        Deny<InvalidDataException>(()=>Parse(backup.Replace("\"version\":1","\"version\":1,\"version\":1")));
        Deny<InvalidDataException>(()=>Parse(backup.Replace("\"version\":1","\"version\":\"1\"")));
        Deny<InvalidDataException>(()=>Parse(backup.Replace("""["?:\\pagefile.sys"]""","null")));
        Deny<InvalidDataException>(()=>Parse(backup.Replace("""["?:\\pagefile.sys"]""","[null]")));
        Deny<InvalidDataException>(()=>Parse(backup.Replace(@"?:\\pagefile.sys",@"C:\\pagefile.sys 36864 49152")));
        Deny<InvalidDataException>(()=>Parse(backup.Replace("\"prepared\"","\"other\"")));
        var next=mixed with { Original=[..mixed.Original], Phase="applied" };
        WindowsTrialStore.RequireSameBackup(mixed,next);
        Deny<InvalidDataException>(()=>WindowsTrialStore.RequireSameBackup(mixed,next with {Original=[@"C:\pagefile.sys 0 0"]}));
        Deny<InvalidDataException>(()=>WindowsTrialStore.RequireSameBackup(mixed,next with {MachineId="different"}));
        Deny<InvalidDataException>(()=>WindowsTrialStore.RequireSameBackup(mixed,next with {OriginalKind="String"}));
        // The mutation comparison also protects order and multiplicity independently of which plans are supported.
        var sequence=saved with {Original=["first","second"]};
        Deny<InvalidDataException>(()=>WindowsTrialStore.RequireSameBackup(sequence,sequence with {Original=["second","first"]}));
        Deny<InvalidDataException>(()=>WindowsTrialStore.RequireSameBackup(sequence,sequence with {Original=["first"]}));
    }

    static void TestPublish(string directory)
    {
        // Exercise the actual Windows handle-based publish primitive in a test-owned directory.
        // No production ACL is installed or weakened for this test.
        string source=Path.Combine(directory,"source.tmp"), destination=Path.Combine(directory,"published.json");
        try
        {
            using var root=CreateFile(directory,0x82,FileShare.ReadWrite,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
            CheckHandle(root);
            void Publish(string value,bool replace)
            {
                File.WriteAllText(source,value);
                using var handle=CreateFile(source,0x10080,FileShare.None,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
                CheckHandle(handle);
                WindowsTrialStore.Rename(handle,destination,replace);
            }
            Publish("original",false);
            Deny<IOException>(()=>Publish("second",false));
            if(File.ReadAllText(destination)!="original") throw new Exception("Create replaced an existing backup.");
            Publish("committed",true);
            if(File.Exists(source) || File.ReadAllText(destination)!="committed") throw new Exception("Atomic replacement failed.");
        }
        finally { File.Delete(source); File.Delete(destination); }
    }

    static void RejectUntrusted(WindowsTrialStore store)
    {
        try { using var unexpected=store.Acquire(); }
        catch(Exception error) when(error is UnauthorizedAccessException or IOException) { return; }
        throw new Exception("An ordinary temp directory or junction was accepted as privileged state.");
    }

    static bool MakeJunction(string path,string destination)
    {
        // No symlink privilege is requested. Some sandboxes forbid all reparse operations.
        using var handle=CreateFile(path,0x40000000,FileShare.ReadWrite,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
        if(handle.IsInvalid) {
            int error=Marshal.GetLastPInvokeError();
            if(error==5) return false;
            throw new Win32Exception(error);
        }
        byte[] substitute=Encoding.Unicode.GetBytes(@"\??\"+destination), print=Encoding.Unicode.GetBytes(destination);
        var data=new byte[16+substitute.Length+2+print.Length+2];
        BitConverter.TryWriteBytes(data.AsSpan(0),0xA0000003u); // IO_REPARSE_TAG_MOUNT_POINT
        BitConverter.TryWriteBytes(data.AsSpan(4),checked((ushort)(data.Length-8)));
        BitConverter.TryWriteBytes(data.AsSpan(10),checked((ushort)substitute.Length));
        BitConverter.TryWriteBytes(data.AsSpan(12),checked((ushort)(substitute.Length+2)));
        BitConverter.TryWriteBytes(data.AsSpan(14),checked((ushort)print.Length));
        substitute.CopyTo(data,16);
        print.CopyTo(data,18+substitute.Length);
        if(DeviceIoControl(handle,0x900a4,data,(uint)data.Length,IntPtr.Zero,0,out _,IntPtr.Zero)) return true;
        int code=Marshal.GetLastPInvokeError();
        if(code is 1 or 5 or 50 or 1314) { Console.WriteLine("Junction creation unavailable in this temp directory; object-level rejection verified."); return false; }
        throw new Win32Exception(code);
    }

    static void CheckHandle(SafeFileHandle handle)
    {
        if(handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    static void Deny<T>(Action action) where T:Exception
    {
        try { action(); } catch(T) { return; }
        throw new Exception("Expected "+typeof(T).Name);
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path,uint access,FileShare share,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle file,uint code,byte[] data,uint length,IntPtr output,uint outputLength,out uint returned,IntPtr overlapped);
}
