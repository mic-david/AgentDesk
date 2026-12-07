namespace AiDesktopSeat;
internal static class BootstrapLease
{
    internal static async Task<FileStream> AcquireAsync()
    {
        string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MultiSessionSeat");
        Directory.CreateDirectory(dir);
        var deadline=DateTime.UtcNow.AddSeconds(200);
        while(true) {
            try { return new FileStream(Path.Combine(dir,"bootstrap.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
            catch(IOException) when(DateTime.UtcNow<deadline) { await Task.Delay(250); }
        }
    }
}
