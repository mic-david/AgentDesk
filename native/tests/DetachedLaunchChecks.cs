using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AiDesktopSeat;

internal static class DetachedLaunchChecks
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int kind);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetHandleInformation(IntPtr handle,out uint flags);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool SetHandleInformation(IntPtr handle,uint mask,uint flags);

    private static ProcessStartInfo Self(params string[] args)
    {
        string exe=Environment.ProcessPath!;
        var start=new ProcessStartInfo(exe) { UseShellExecute=false, CreateNoWindow=true, WindowStyle=ProcessWindowStyle.Hidden };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    // This fixture exists only in the test executable. The grandchild waits on a test-owned event and has no GUI.
    internal static void Spawn(string mode, string stopName)
    {
        var writers=new[]{GetStdHandle(-11),GetStdHandle(-12)};
        foreach (var writer in writers)
            if (!SetHandleInformation(writer,1,1)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var start=Self("--test-sleeper",stopName);
        if (mode=="detached")
        {
            var missing=new ProcessStartInfo(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".exe")) { UseShellExecute=false };
            try { using var unused=ControllerProcess.Start(missing); throw new Exception("Unexpected launch success"); }
            catch (Win32Exception) { }
            VerifyRestored(writers);
        }
        using var child=mode=="legacy" ? Process.Start(start)! : ControllerProcess.Start(start);
        VerifyRestored(writers);
        Console.WriteLine(child.Id);
        Console.Error.WriteLine("helper-exited");
    }

    private static void VerifyRestored(IntPtr[] writers)
    {
        foreach (var writer in writers)
            if (!GetHandleInformation(writer,out uint flags) || (flags&1)==0) throw new Exception("Inherited pipe flags were not restored.");
    }

    internal static async Task Run(Action<bool,string> check)
    {
        foreach (string mode in new[]{"legacy","detached"})
        {
            string signal=@"Local\AgentDesk_PipeTest_"+Guid.NewGuid().ToString("N");
            using var stop=new EventWaitHandle(false,EventResetMode.ManualReset,signal);
            var start=Self("--pipe-probe",mode,signal);
            start.RedirectStandardOutput=true;
            start.RedirectStandardError=true;
            using var helper=Process.Start(start)!;
            try
            {
                string? pidLine=await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                if (!int.TryParse(pidLine,out int pid)) throw new IOException("Pipe fixture did not report a child PID.");
                using var child=Process.GetProcessById(pid);
                var stdout=helper.StandardOutput.ReadToEndAsync();
                var stderr=helper.StandardError.ReadToEndAsync();
                await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                check(helper.ExitCode==0 && !child.HasExited,mode+" probe exits while its grandchild remains alive");
                if (mode=="legacy")
                {
                    await Task.Delay(150);
                    check(!stdout.IsCompleted && !stderr.IsCompleted,"legacy launch reproduces both retained pipe writers");
                }
                else
                {
                    await Task.WhenAll(stdout,stderr).WaitAsync(TimeSpan.FromSeconds(2));
                    check(stdout.Result=="" && stderr.Result.Trim()=="helper-exited" && !child.HasExited,
                        "detached launch delivers stdout and stderr EOF before grandchild exits");
                }
                stop.Set();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await Task.WhenAll(stdout,stderr).WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally { stop.Set(); }
        }
    }
}
