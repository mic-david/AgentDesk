using System.Diagnostics;
using System.Globalization;
using AiDesktopSeat.Core;

namespace AiDesktopSeat;

internal sealed partial class MainForm
{
    private void RequireShutdownViewer(SeatShutdown target,DateTimeOffset started)
    {
        if(InvokeRequired) { Invoke(()=>RequireShutdownViewer(target,started)); return; }
        bool hiddenReadOnly=_isHiddenOffscreen && !ShowInTaskbar && _viewOnly && _rdpHost is {Enabled:false} &&
            !Screen.AllScreens.Any(screen=>screen.Bounds.IntersectsWith(Bounds));
        target.RequireController(Environment.ProcessId,_controllerInstance,hiddenReadOnly,
            _nativeLoginActive || _operatorDesktop || _humanSession.HasValue);
        var hello=_lastAgentHello;
        if(!_poolMode || _isConnecting || _awaitingProof || !_agentClient.HasPin ||
            hello?.PoolProtocolVersion is not >=3 || !MatchesIdentity(target.SessionId,started))
            throw new InvalidOperationException("The original hidden read-only controller is required.");
        target.RequireWorker(hello.ProcessId,hello.SessionId,hello.StartedAtUtc);
    }

    private static long CheckLogon(int session)
    {
        using var controller=Process.GetCurrentProcess();
        uint console=NativeWts.WTSGetActiveConsoleSessionId();
        if(controller.SessionId<=0 || session==controller.SessionId || console==uint.MaxValue || console==(uint)session ||
            !NativeWts.IsCurrentAccountRdpSession(session))
            throw new InvalidOperationException("Windows did not verify a separate same-account RDP desktop.");
        return NativeWts.SessionLogonTime(session).UtcTicks;
    }

    internal async Task<object> ShutdownVerifiedDesktopAsync(SeatShutdown target,int session,DateTimeOffset started,CancellationToken ct)
    {
        if(session!=target.SessionId || started.UtcTicks.ToString(CultureInfo.InvariantCulture)!=target.AgentStartUtcTicks)
            throw new InvalidOperationException("Shutdown identity does not match its guard headers.");
        await _connectLock.WaitAsync(ct);
        try
        {
            RequireShutdownViewer(target,started);
            long logon=CheckLogon(session);
            if(logon<=0 || logon>started.UtcTicks) throw new InvalidOperationException("The worker predates this Windows logon.");
            var hello=await _agentClient.TryVerifyHelloAsync((uint)session,1500) ??
                throw new InvalidOperationException("The original child agent did not answer.");
            target.RequireWorker(hello.ProcessId,hello.SessionId,hello.StartedAtUtc);
            var release=await _agentClient.CallAsync("input_release",null,4000,ct);
            if(!release.TryGetProperty("released",out var done) || done.ValueKind!=System.Text.Json.JsonValueKind.True)
                throw new InvalidOperationException("Input release was not acknowledged.");
            var readiness=await ReadDesktopReadinessAsync(session,started,ct);
            if(!readiness.DesktopReady || readiness.HeldButtons!=0 || readiness.HeldKeys!=0)
                throw new InvalidOperationException("The pinned input desktop is not idle.");
            RequireShutdownViewer(target,started);
            if(CheckLogon(session)!=logon) throw new InvalidOperationException("The Windows logon instance changed.");
            string ticks=logon.ToString(CultureInfo.InvariantCulture);
            var accepted=await _agentClient.CallAsync("logoff_own_session",new {target,loginUtcTicks=ticks},5000,ct);
            if(!accepted.GetProperty("accepted").GetBoolean() || accepted.GetProperty("operationId").GetString()!=target.OperationId ||
               accepted.GetProperty("loginUtcTicks").GetString()!=ticks)
                throw new InvalidOperationException("The child did not acknowledge this logoff request.");
            await SeatShutdown.WaitForExitAsync(logon,()=>NativeWts.EnumerateSessionIds().Contains(session)
                ?NativeWts.SessionLogonTime(session).UtcTicks:null,TimeSpan.FromSeconds(18),ct);
            return target.Receipt(logon);
        }
        finally { _connectLock.Release(); }
    }

    internal void ExitAfterVerifiedShutdown()
    {
        if(!IsDisposed && IsHandleCreated) BeginInvoke(new Action(()=>{_exitFromTray=true; Close();}));
    }
}
