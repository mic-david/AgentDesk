using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AiDesktopSeat.Core;

namespace AiDesktopSeat;

internal sealed class PoolAccess : IDisposable
{
    private readonly string _path;
    private readonly byte[] _token = Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    internal PoolAccess()
    {
        var directory = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "controllers"));
        _path = Path.Combine(directory.FullName, SeatConstants.SeatId + ".token");
        string temp = _path + "." + Guid.NewGuid().ToString("N");
        using var user = WindowsIdentity.GetCurrent();
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        try
        {
            using (var file = FileSystemAclExtensions.Create(new FileInfo(temp), FileMode.CreateNew,
                FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, acl))
                file.Write(_token);
            File.Move(temp, _path, true);
        }
        finally { File.Delete(temp); }
    }

    internal bool IsAuthorized(string? value) => value?.Length == _token.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(value), _token);

    public void Dispose()
    {
        try { File.Delete(_path); } catch (IOException) { }
        CryptographicOperations.ZeroMemory(_token);
    }
}
