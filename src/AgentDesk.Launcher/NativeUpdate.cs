using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AgentDesk.Launcher;

internal static class NativeUpdate
{
    const string Host="MultiSessionSeatHost.exe", Profile="rdp-connect.json";
    const string InUse="工位控制器或连接配置仍被占用或不可写。若有未就绪的工位窗口，请先关闭该窗口，再次双击 Start-AgentDesk。";

    internal static void Apply(string root)
    {
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string stage=Path.Combine(root,"backend","update-v09");
        try
        {
            var attributes=File.GetAttributes(stage);
            if(!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("控制器更新目录不是本机常规目录。");
        }
        catch(FileNotFoundException) { return; }
        catch(DirectoryNotFoundException) { return; }
        string? drive=Path.GetPathRoot(root);
        if(drive is not {Length:3} || drive[1]!=':' || root==drive || root[3..].Contains(':'))
            throw new IOException("请从本机应用目录执行工位控制器更新。");
        var directories=new Dictionary<string,SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        void Pin(string path,bool create=false)
        {
            if(path.Equals(drive,StringComparison.OrdinalIgnoreCase) || directories.ContainsKey(path)) return;
            Pin(Path.GetDirectoryName(path)!,create);
            if(create && !Directory.Exists(path)) Directory.CreateDirectory(path);
            directories.Add(path,OpenHandle(path,0x80,FileShare.ReadWrite,true));
        }
        try
        {
            Pin(stage);
            string target=Path.Combine(root,"backend","release-v09"), backups=Path.Combine(root,"runtime","updates");
            Pin(target);
            using var manifest=Read(Path.Combine(stage,"manifest.json"));
            if(manifest.Length>8192) throw new InvalidDataException("控制器更新清单过大。");
            using var document=JsonDocument.Parse(manifest);
            var item=document.RootElement;
            if(item.ValueKind!=JsonValueKind.Object || item.EnumerateObject().Count()!=3 ||
                !item.TryGetProperty("version",out var version) || !version.TryGetInt32(out var v) || v!=1)
                throw new InvalidDataException("无法识别控制器更新清单。");
            string HashField(string name) => item.TryGetProperty(name,out var field) && field.ValueKind==JsonValueKind.String &&
                field.GetString() is {Length:64} value && value.All(Uri.IsHexDigit)?value.ToUpperInvariant():
                throw new InvalidDataException("控制器更新清单缺少有效的 SHA-256。");
            string hostHash=HashField("hostSha256"), profileHash=HashField("profileSha256");
            using var stagedHost=Read(Path.Combine(stage,Host));
            using var stagedProfile=Read(Path.Combine(stage,Profile));
            if(Hash(stagedHost)!=hostHash || Hash(stagedProfile)!=profileHash) throw new InvalidDataException("待更新的控制器或连接配置与清单不符。");
            Pin(backups,true);
            using var updateLock=OpenHandle(Path.Combine(backups,"native-v09.lock"),0xc0000000,FileShare.None,false,4);
            string host=Path.Combine(target,Host), profile=Path.Combine(target,Profile);
            bool current;
            try
            {
                using var probeHost=Read(host);
                using var probeProfile=Read(profile);
                current=Hash(probeHost)==hostHash && Hash(probeProfile)==profileHash;
            }
            catch(IOException ex) { throw new IOException(InUse,ex); }
            if(!current)
            {
                using var oldHost=LockForReplacement(host);
                using var oldProfile=LockForReplacement(profile);
                string oldHostHash=Hash(oldHost), oldProfileHash=Hash(oldProfile);
                string archive=Path.Combine(backups,"native-v09-"+Guid.NewGuid().ToString("N"));
                Pin(archive,true);
                CopyAtomic(oldHost,Path.Combine(archive,Host),oldHostHash,false);
                CopyAtomic(oldProfile,Path.Combine(archive,Profile),oldProfileHash,false);
                // Windows replace-by-name needs closed destination handles. The original pair is now backed up.
                oldHost.Dispose();oldProfile.Dispose();
                bool profileChanged=false;
                try
                {
                    if(oldProfileHash!=profileHash) { CopyAtomic(stagedProfile,profile,profileHash,true); profileChanged=true; }
                    if(oldHostHash!=hostHash) CopyAtomic(stagedHost,host,hostHash,true);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                {
                    if(profileChanged)
                    {
                        using var original=Read(Path.Combine(archive,Profile));
                        CopyAtomic(original,profile,oldProfileHash,true);
                    }
                    throw new IOException(InUse,ex);
                }
            }
            using var installedHost=Read(host);
            using var installedProfile=Read(profile);
            if(Hash(installedHost)!=hostHash || Hash(installedProfile)!=profileHash) throw new IOException("控制器更新后的校验未通过。");
            string marker=Path.Combine(stage,"applied.json");
            using var receipt=new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new {version=1,hostSha256=hostHash,profileSha256=profileHash}));
            string receiptHash=Hash(receipt);
            if(File.Exists(marker))
            {
                using var saved=Read(marker);
                if(Hash(saved)==receiptHash) return;
            }
            CopyAtomic(receipt,marker,receiptHash,true);
        }
        finally { foreach(var directory in directories.Values.Reverse()) directory.Dispose(); }
    }

    static FileStream Read(string path)=>new(OpenHandle(path,0x80000000,FileShare.Read,false),FileAccess.Read);
    static FileStream LockForReplacement(string path)
    {
        // Check that both originals are writable and hold them stable until the backup is complete.
        try { return new(OpenHandle(path,0xc0000000,FileShare.Delete,false),FileAccess.ReadWrite); }
        catch(IOException ex) { throw new IOException(InUse,ex); }
    }
    static string Hash(Stream source)
    {
        source.Position=0;
        return Convert.ToHexString(SHA256.HashData(source));
    }
    static void CopyAtomic(Stream source,string destination,string expected,bool overwrite)
    {
        string temp=Path.Combine(Path.GetDirectoryName(destination)!,".native-"+Guid.NewGuid().ToString("N")+".tmp");
        using var tempHandle=OpenHandle(temp,0xc0000000,FileShare.None,false,1);
        try
        {
            using(var file=new FileStream(tempHandle,FileAccess.ReadWrite))
            {
                source.Position=0; source.CopyTo(file); file.Flush(true);
                if(Hash(file)!=expected) throw new IOException("写入的控制器更新文件未通过校验。");
            }
            if(File.Exists(destination) && File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("控制器更新路径包含重解析点。");
            File.Move(temp,destination,overwrite);
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    [StructLayout(LayoutKind.Sequential)] struct AttributeTag { public uint Attributes,Tag; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,FileShare share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,int informationClass,out AttributeTag info,uint size);
    static SafeFileHandle OpenHandle(string path,uint access,FileShare share,bool directory,uint disposition=3)
    {
        // OPEN_REPARSE_POINT inspects the named object itself. Directory handles deny renames for the whole operation.
        uint flags=0x00200000u | (directory?0x02000000u:0u);
        var handle=CreateFileW(@"\\?\"+path,access,share,IntPtr.Zero,disposition,flags,IntPtr.Zero);
        if(handle.IsInvalid)
        {
            int error=Marshal.GetLastWin32Error();handle.Dispose();
            throw new IOException($"无法访问更新路径 {Path.GetFileName(path)}。",new Win32Exception(error));
        }
        if(!GetFileInformationByHandleEx(handle,9,out var info,8) || (info.Attributes&0x400)!=0 || ((info.Attributes&0x10)!=0)!=directory)
        {
            handle.Dispose();throw new IOException("控制器更新路径必须是本机常规文件或目录。");
        }
        return handle;
    }
}
