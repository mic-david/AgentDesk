using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentDesk.Broker;

public sealed record ProvisionResult(int ExitCode,string StandardOutput,string StandardError,bool StandardOutputTruncated=false);

public static class ProvisionOutput
{
    // The caller owns the direct process. This method is the only reader of its two redirected pipes.
    public static async Task<ProvisionResult> CollectAsync(Process process,CancellationToken stopping)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows redirected pipes are required.");
        using var stdout=process.StandardOutput;
        using var stderr=process.StandardError;
        var output=new PipeCapture(stdout);
        var error=new PipeCapture(stderr);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var exited=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers=Task.WhenAll(output.DrainAsync(exited.Task,stop),error.DrainAsync(exited.Task,stop));
        try
        {
            // No BeginOutputReadLine/BeginErrorReadLine handlers: this waits only for the original helper.
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            exited.TrySetResult();
            await readers.ConfigureAwait(false);
            stopping.ThrowIfCancellationRequested();
            return new(process.ExitCode,output.Text(),error.Text(),output.Truncated);
        }
        finally
        {
            stop.Cancel();
            // All Peek/Read calls consume only already-buffered bytes. No thread or inherited writer
            // has to finish before these local read handles can close.
            await readers.ConfigureAwait(false);
        }
    }

    sealed class PipeCapture
    {
        const int CaptureBytes=32*1024;
        readonly SafeFileHandle handle;
        readonly Encoding encoding;
        readonly byte[] tail=new byte[CaptureBytes];
        readonly byte[] buffer=new byte[8192];
        int next, length;
        internal bool Truncated { get; private set; }

        internal PipeCapture(StreamReader reader)
        {
            if (reader.BaseStream is not FileStream file) throw new IOException("The helper output was not redirected to a Windows pipe.");
            handle=file.SafeFileHandle;
            encoding=reader.CurrentEncoding;
        }

        internal async Task DrainAsync(Task helperExited,CancellationTokenSource stop)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    bool final=helperExited.IsCompleted;
                    if (!PeekNamedPipe(handle,IntPtr.Zero,0,IntPtr.Zero,out uint available,IntPtr.Zero))
                    {
                        if (ClosedPipe()) return;
                        throw new Win32Exception(Marshal.GetLastPInvokeError(),"Cannot inspect helper output.");
                    }
                    // After exit take a bounded snapshot of available bytes. A surviving GUI process
                    // may hold or continue writing the pipe for the rest of the Windows session.
                    if (final && available>CaptureBytes) Truncated=true;
                    int remaining=(int)Math.Min(available,(uint)(final ? CaptureBytes : buffer.Length));
                    while (remaining>0)
                    {
                        int requested=Math.Min(remaining,buffer.Length);
                        if (!ReadFile(handle,buffer,requested,out int count,IntPtr.Zero))
                        {
                            if (ClosedPipe()) return;
                            throw new Win32Exception(Marshal.GetLastPInvokeError(),"Cannot read helper output.");
                        }
                        if (count==0) return;
                        Append(count);
                        remaining-=count;
                    }
                    if (final) return;
                    if (available==0) await Task.Delay(12,stop.Token).ConfigureAwait(false);
                    else await Task.Yield();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch
            {
                stop.Cancel(); // Surface a reader failure even if the launcher is still alive.
                throw;
            }
        }

        void Append(int count)
        {
            if (count>tail.Length-length) Truncated=true;
            int first=Math.Min(count,tail.Length-next);
            buffer.AsSpan(0,first).CopyTo(tail.AsSpan(next));
            buffer.AsSpan(first,count-first).CopyTo(tail);
            next=(next+count)%tail.Length;
            length=Math.Min(tail.Length,length+count);
        }

        internal string Text()
        {
            if (length<tail.Length || next==0) return encoding.GetString(tail,0,length).TrimStart('\uFEFF');
            byte[] ordered=new byte[length];
            tail.AsSpan(next).CopyTo(ordered);
            tail.AsSpan(0,next).CopyTo(ordered.AsSpan(length-next));
            return encoding.GetString(ordered).TrimStart('\uFEFF');
        }
    }

    static bool ClosedPipe() => Marshal.GetLastPInvokeError() is 109 or 232 or 233;
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool PeekNamedPipe(SafeFileHandle pipe,IntPtr buffer,int size,IntPtr read,out uint available,IntPtr remaining);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool ReadFile(SafeFileHandle pipe,[Out] byte[] buffer,int size,out int read,IntPtr overlapped);
}
