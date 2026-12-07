using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using AiDesktopSeat;

internal static class OfflineRdpProfileCheck
{
    internal static void Run()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckUnconnectedControl(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void CheckUnconnectedControl()
    {
        foreach (string clsid in RdpComHelper.CandidateClsids)
        {
            object control;
            try { control = Activator.CreateInstance(Type.GetTypeFromCLSID(Guid.Parse(clsid), true)!)!; }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x80040154)) { continue; }
            try
            {
                var proof=new RdpSessionProof();
                ((dynamic)control).CreateVirtualChannels(proof.Channel);
                new RdpComHelper().Subscribe(control,"OnChannelReceivedData",(Action<string,string>)proof.Receive);
                var settings = (IExtendedSettings)control;
                settings.Get("EnableFrameBufferRedirection", out object before);
                if (before is not bool original || RdpComHelper.ConfigureFrameBufferRedirection(control, false) != original)
                    throw new InvalidOperationException("Unexpected frame buffer default on a fresh control.");
                settings.Get("EnableFrameBufferRedirection", out object afterDefault);
                if (!Equals(afterDefault, original) || (int)((dynamic)control).Connected != 0)
                    throw new InvalidOperationException("Default profile changed the unconnected control.");
                var applied = RdpComHelper.ConfigureFrameBufferRedirection(control, true);
                settings.Get("EnableFrameBufferRedirection", out object afterOptIn);
                if (applied != true || afterOptIn is not true || (int)((dynamic)control).Connected != 0)
                    throw new InvalidOperationException("Opt-in value did not read back on the unconnected control.");
                if (RdpComHelper.ConfigureFrameBufferRedirection(control, false) != true || (int)((dynamic)control).Connected != 0)
                    throw new InvalidOperationException("Default profile overwrote the control's existing flag.");
                Console.WriteLine($"PASS unconnected RDP control {clsid} reported initial {original}, read back True after opt-in, and preserved True on the default path");
                return;
            }
            finally { Marshal.FinalReleaseComObject(control); }
        }
        throw new InvalidOperationException("No supported RDP client control is installed.");
    }
}
