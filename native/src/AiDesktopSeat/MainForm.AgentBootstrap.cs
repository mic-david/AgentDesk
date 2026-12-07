using System.Diagnostics;
using System.Security.Principal;
using AiDesktopSeat.Core;

namespace AiDesktopSeat;

internal sealed partial class MainForm
{
    private bool CheckPendingOperatorAttempt()
    {
        if (!_operatorStart || !_awaitingProof && _operatorAttempt == null || _agentClient.HasPin) return true;
        try
        {
            _operatorAttempt?.Verify();
            if(_humanSession is int owned) _operatorAttempt?.VerifyTarget(owned);
            if(_humanSession is int target && (!NativeWts.IsCurrentAccountRdpSession(target) ||
                NativeWts.WTSGetActiveConsoleSessionId()==(uint)target || NativeWts.SessionLogonTime(target)!=_humanLogon))
                throw new InvalidOperationException("The human desktop login instance changed.");
            return _operatorAttempt != null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Security.SecurityException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            _humanSession=null; _nativeLoginActive=false; _operatorDesktop=false;
            _agentConnectionProof?.Invalidate(); _connectionProof?.Invalidate();
            SetViewOnly(true); _verificationMask.Visible=true; _verificationMask.BringToFront();
            _verificationMask.Text="接管预约已撤回或更新。现有 Windows 会话已保留，请从监控室重新接管。";
            return false;
        }
    }

    private bool IsReconnectCandidate(int session, HashSet<int> before)
    {
        if (!_operatorStart || _previousOperatorSession != session || _previousOperatorLogon is not { } logon ||
            !before.Contains(session) || !NativeWts.EnumerateSessionIds().All(before.Contains) ||
            !NativeWts.IsCurrentAccountRdpSession(session) || NativeWts.SessionLogonTime(session) != logon) return false;
        return CheckPendingOperatorAttempt();
    }

    private bool IsVerifiedReconnection(int session, HashSet<int> before) =>
        _isRdpConnected && _awaitingProof && _agentConnectionProof?.VerifiedSessionId == session &&
        IsReconnectCandidate(session, before);

    private bool BootstrapScopeCurrent(int session, HashSet<int> before, bool existing)
    {
        uint console=NativeWts.WTSGetActiveConsoleSessionId();
        if(session<=0 || session==Process.GetCurrentProcess().SessionId || console==uint.MaxValue || console==(uint)session) return false;
        if (!_isRdpConnected || !_awaitingProof || _agentClient.HasPin || IsDisposed ||
            (!_operatorStart && _taskWake == null) || !CheckPendingTaskWake() || !CheckPendingOperatorAttempt()) return false;
        if(_operatorStart) _operatorAttempt!.VerifyTarget(session);
        return existing ? IsReconnectCandidate(session, before) :
            NativeWts.IsOnlyNewIndependentSession(session, Process.GetCurrentProcess().SessionId,
                before, NativeWts.EnumerateSessionIds()) && NativeWts.IsCurrentAccountRdpSession(session);
    }

    private async Task VerifyAgentTargetAsync(int session, HashSet<int> before, bool existing)
    {
        var proof=_agentConnectionProof;
        if(!_poolMode) return;
        if(proof==null || !BootstrapScopeCurrent(session,before,existing))
            throw new InvalidOperationException("connection_proof_required: 尚未核实当前独立桌面连接。");
        if(proof.VerifiedSessionId!=session) await proof.VerifyAsync(session);
        if(!ReferenceEquals(proof,_agentConnectionProof) || proof.VerifiedSessionId!=session ||
            !BootstrapScopeCurrent(session,before,existing))
            throw new InvalidOperationException("connection_proof_expired: 工位连接或接管预约已变化。");
    }

    private async Task StartProvenAgentAsync(int session, HashSet<int> before, bool existing)
    {
        var proof = _agentConnectionProof;
        if (proof == null || _agentBootstrapAttempted || !BootstrapScopeCurrent(session, before, existing)) return;
        _agentBootstrapAttempted = true;
        try
        {
            await VerifyAgentTargetAsync(session,before,existing);
            if (!ReferenceEquals(proof, _agentConnectionProof) || !BootstrapScopeCurrent(session, before, existing)) return;
            InteractiveAgentConnectionProof? CurrentProof()
            {
                if (IsDisposed) return null;
                if (InvokeRequired) return (InteractiveAgentConnectionProof?)Invoke((Func<InteractiveAgentConnectionProof?>)CurrentProof);
                return ReferenceEquals(proof, _agentConnectionProof) && BootstrapScopeCurrent(session, before, existing) ? proof : null;
            }
            var result = await Task.Run(() => InteractiveAgentStart.Start(proof, CurrentProof));
            AgentStartup.Record(SeatConstants.SeatId, result.Code, Process.GetCurrentProcess().SessionId, result.Error);
            RecordRdpEvent(result.Dispatched ? "agent-bootstrap-dispatched" : "agent-bootstrap-refused", result.Error);
            if (!result.Dispatched && _humanSession == session)
                _loginBanner.Text = "人工接管已就绪；操作代理暂未启动（" + result.Code + "）。现有程序保持运行，Agent 仍不可操作。";
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException or
            System.ComponentModel.Win32Exception or UnauthorizedAccessException or OperationCanceledException)
        {
            AgentStartup.Record(SeatConstants.SeatId, "agent-bootstrap-unverified", Process.GetCurrentProcess().SessionId, error.HResult);
            RecordRdpEvent("agent-bootstrap-unverified");
        }
    }
}
