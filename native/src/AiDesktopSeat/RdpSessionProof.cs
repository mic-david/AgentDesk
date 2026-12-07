using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AiDesktopSeat;

// A static RDP channel carries only a short random challenge, from WTS to this particular OCX.
// Neither side interprets messages as commands or propagates them to the desktop.
internal sealed class RdpSessionProof
{
    internal string Channel { get; }="A"+Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
    private readonly string challenge=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly TaskCompletionSource received=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int attempted;
    private int invalidated;

    [DllImport("wtsapi32.dll",CharSet=CharSet.Ansi,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr WTSVirtualChannelOpen(IntPtr server,int session,string channel);
    [DllImport("wtsapi32.dll",SetLastError=true)]
    private static extern bool WTSVirtualChannelWrite(IntPtr handle,byte[] bytes,uint count,out uint written);
    [DllImport("wtsapi32.dll")]
    private static extern bool WTSVirtualChannelClose(IntPtr handle);

    internal void Receive(string channel,string data)
    {
        if(Volatile.Read(ref attempted)!=0 && Volatile.Read(ref invalidated)==0 && Matches(Channel,challenge,channel,data))
            received.TrySetResult();
    }

    internal void Invalidate()
    {
        Interlocked.Exchange(ref invalidated,1);
        received.TrySetCanceled();
    }

    internal static bool Matches(string expectedChannel,string expected,string channel,string data) =>
        channel==expectedChannel && (data==expected || data.Length*2==expected.Length &&
            Encoding.Unicode.GetBytes(data).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(expected)));

    internal Task VerifyAsync(int session)=>VerifyAsync(session,Exchange);

    internal async Task VerifyAsync(int session,Action<int,string,byte[],Task> exchange)
    {
        if(session<=0 || Volatile.Read(ref invalidated)!=0 || Interlocked.Exchange(ref attempted,1)!=0)
            throw new InvalidOperationException("This RDP connection proof cannot be reused.");
        try
        {
            await Task.Run(()=>exchange(session,Channel,Encoding.ASCII.GetBytes(challenge),received.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            if(!received.Task.IsCompletedSuccessfully || Volatile.Read(ref invalidated)!=0)
                throw new IOException("The original RDP connection did not acknowledge its challenge.");
        }
        catch { Invalidate(); throw; }
    }

    private static void Exchange(int session,string channel,byte[] bytes,Task reply)
    {
        var handle=WTSVirtualChannelOpen(IntPtr.Zero,session,channel);
        if(handle==IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if(!WTSVirtualChannelWrite(handle,bytes,(uint)bytes.Length,out var written) || written!=bytes.Length)
                throw new IOException("The RDP identity challenge could not be delivered.");
            reply.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
        finally { WTSVirtualChannelClose(handle); }
    }
}
