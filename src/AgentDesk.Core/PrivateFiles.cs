using System.Security.AccessControl;
using System.Security.Principal;

namespace AgentDesk.Core;

public static class PrivateFiles
{
    public static FileStream CreateNew(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path,new FileStreamOptions {Mode=FileMode.CreateNew,Access=FileAccess.ReadWrite,
                Share=FileShare.None,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite});
        using var identity=WindowsIdentity.GetCurrent();
        var sid=identity.User ?? throw new InvalidOperationException("Missing Windows user identity.");
        var acl=new FileSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew,FileSystemRights.FullControl,FileShare.None,
            4096,FileOptions.None,acl);
    }

    public static void Verify(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity=WindowsIdentity.GetCurrent();
        var sid=identity.User ?? throw new InvalidOperationException("Missing Windows user identity.");
        var acl=new FileInfo(path).GetAccessControl();
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !(owner==sid || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            throw new UnauthorizedAccessException("The bootstrap credential has an unexpected owner.");
        foreach(FileSystemAccessRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier)))
        {
            if(rule.AccessControlType!=AccessControlType.Allow) continue;
            var who=(SecurityIdentifier)rule.IdentityReference;
            if(who!=sid && !who.IsWellKnown(WellKnownSidType.LocalSystemSid) && !who.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                throw new UnauthorizedAccessException("The bootstrap credential is readable by an unexpected Windows principal.");
        }
    }
}
