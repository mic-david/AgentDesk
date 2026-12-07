using System.Diagnostics;
using System.Security.AccessControl;
using AgentDesk.Broker;

if(args.SequenceEqual(["--exit-259"])) {Environment.ExitCode=259;return;}

// Tests inspect the installed system FILE and the test process only. Never start the target,
// enumerate sessions, query desktop processes, open a workstation or inject input.
static void Check(bool ok,string message)
{
    if(!ok) throw new InvalidOperationException(message);
}
static void RejectAcl(string sddl,bool root=false)
{
    try {TextInputHostVerifier.ValidateSecurity(new RawSecurityDescriptor(sddl),root);}
    catch(IOException) {return;}
    throw new InvalidOperationException("Writable or untrusted fixture accepted.");
}
RejectAcl("O:WDD:(A;;FR;;;WD)");
RejectAcl("O:SYD:(A;;FA;;;WD)");
RejectAcl("O:SYD:(A;;WD;;;BU)");
RejectAcl("O:SYD:(A;;DC;;;AU)",true);
TextInputHostVerifier.ValidateSecurity(new RawSecurityDescriptor("O:SYD:(A;;FR;;;WD)(A;;FA;;;BA)"),false);
Console.WriteLine("PASS immutable system owners, writable file and delete-child ACL denial");

using(var self=Process.GetCurrentProcess())
using(var verifier=new TextInputHostVerifier())
{
    Check(TextInputHostVerifier.ReadLiveBirth(self.SafeHandle)==self.StartTime.ToUniversalTime().Ticks,"A running process had no stable birth.");
    var start=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true};
    if(Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
    start.ArgumentList.Add("--exit-259");
    using var child=Process.Start(start)!;
    child.WaitForExit();
    Check(child.ExitCode==259 && TextInputHostVerifier.ReadLiveBirth(child.SafeHandle)==null,"An exited process with STILL_ACTIVE exit code was accepted.");
    Check(verifier.Verify(self.Id,self.SessionId,1)==null && verifier.FailureReason!=null,"Parent WTS accepted.");
    Check(verifier.Verify(self.Id,self.SessionId+1,1)==null && verifier.FailureReason!=null,"Incorrect WTS accepted.");
    Check(verifier.Verify(self.Id,self.SessionId+1,0)==null,"Invalid window handle accepted.");
    Check(verifier.Verify(-1,self.SessionId+1,1)==null,"Invalid process accepted.");
    verifier.Dispose();
    Check(verifier.Verify(self.Id,self.SessionId+1,1)==null,"A released verifier produced evidence.");
}
Console.WriteLine("PASS wrong Windows session, process identity and disposed verifier");

string path=TextInputHostVerifier.InstalledPath();
if(!File.Exists(path))
{
    try {TextInputHostVerifier.VerifyInstalledImage();}
    catch(IOException) {Console.WriteLine("PASS missing installed component fails closed");return;}
    throw new InvalidOperationException("The missing Windows component produced a signer.");
}
Check(TextInputHostVerifier.VerifyInstalledImage()=="Microsoft Windows","Fixed, signed system package did not verify.");
string temp=Path.Combine(Path.GetTempPath(),"AgentDesk.SignatureTest-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    string copy=Path.Combine(temp,"TextInputHost.exe");
    File.Copy(path,copy);
    using(var f=new FileStream(copy,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
    {
        // Modify the first raw section body. PE's checksum and certificate-table fields are excluded
        // from the Authenticode digest and would make an unreliable tampering fixture.
        using var r=new BinaryReader(f,System.Text.Encoding.UTF8,leaveOpen:true);
        f.Position=0x3c;
        int pe=r.ReadInt32();
        f.Position=pe+20;
        int optionalHeader=r.ReadUInt16();
        f.Position=pe+24+optionalHeader+20;
        uint firstSection=r.ReadUInt32();
        Check(firstSection>0 && firstSection<(ulong)f.Length,"Invalid PE test fixture.");
        f.Position=firstSection;
        int b=f.ReadByte();
        f.Position=firstSection;
        f.WriteByte((byte)(b^1));
    }
    using var tampered=File.OpenHandle(copy,FileMode.Open,FileAccess.Read,FileShare.Read);
    Check(WindowsImageSignature.Verify(tampered,copy)==null,"Tampered image accepted.");
}
finally {File.Delete(Path.Combine(temp,"TextInputHost.exe"));Directory.Delete(temp);}
Console.WriteLine("PASS installed Microsoft Windows catalog signature and tampered file rejection");
