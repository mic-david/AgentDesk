using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using AgentDesk.Core;
using AiDesktopSeat.Core;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AiDesktopSeat;

internal readonly record struct InteractiveAgentStartResult(bool Dispatched, string Code,
    int? Error = null, int? CleanupError = null, bool CallerIsFullAdministrator = false);

internal sealed record InteractiveAgentTask(string Name, string Executable, string Arguments, string UserSid, int SessionId)
{
    internal const int InteractiveToken = 3;
    internal const int LeastPrivilege = 0;
    internal const int CreateOnly = 2;
    internal const int UseSessionAndSid = 0x4 | 0x8;
}

internal interface IInteractiveAgentScheduler
{
    IInteractiveAgentRegistration Create(InteractiveAgentTask task);
}

internal interface IInteractiveAgentRegistration
{
    bool Dispatch();
    void Delete();
}

internal sealed record InteractiveAgentDeployment(string Executable, bool Portable);

internal sealed record InteractiveAgentContext(string UserSid, bool InteractiveDesktop, bool CallerIsFullAdministrator,
    bool? UacEnabled, int ParentSession, Func<uint> CurrentConsoleSession, InteractiveAgentDeployment? Deployment,
    Func<int?> CurrentAuthorizedSession, Func<int, bool> IsCurrentAccountRdpSession);

// This is a separate proof for launching a process, independent of the native-only human window proof.
// Register Channel on the current ActiveX control before Connect, feed its channel events to Receive, and
// invalidate on disconnect, replacement, or cancellation. Verification never asks the desktop to run code.
internal sealed class InteractiveAgentConnectionProof
{
    private readonly RdpSessionProof channelProof = new();
    private int verifiedSession;
    private int invalidated;

    internal string Channel => channelProof.Channel;
    internal int? VerifiedSessionId
    {
        get
        {
            int session = Volatile.Read(ref verifiedSession);
            return session > 0 && Volatile.Read(ref invalidated) == 0 ? session : null;
        }
    }

    internal void Receive(string channel, string data) => channelProof.Receive(channel, data);

    internal async Task VerifyAsync(int candidate)
    {
        await channelProof.VerifyAsync(candidate);
        Volatile.Write(ref verifiedSession, candidate);
    }

    internal void Invalidate()
    {
        Volatile.Write(ref invalidated, 1);
        channelProof.Invalidate();
    }
}

internal static class InteractiveAgentStart
{
    // The controller supplies this only for an operator-approved attempt or an authorized new-seat attempt.
    // Read the current, live ActiveX proof and attempt again on every callback. Never pass a WTS candidate as proof.
    // Successful dispatch does not pin a workstation. The controller still verifies the child pipe and ownership.
    internal static InteractiveAgentStartResult Start(InteractiveAgentConnectionProof proof,
        Func<InteractiveAgentConnectionProof?> currentAuthorizedProof)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
            return new(false, "interactive_desktop_required");
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            if (identity.User is not { } user || NativeWts.IsAppContainer())
                return new(false, "interactive_desktop_required");
            int? CurrentSession() => ReferenceEquals(currentAuthorizedProof(), proof) ? proof.VerifiedSessionId : null;
            bool fullAdmin = IsFullAdministrator(identity);
            var context = new InteractiveAgentContext(user.Value, true, fullAdmin, fullAdmin ? null : UacEnabled(),
                process.SessionId, NativeWts.WTSGetActiveConsoleSessionId,
                ResolveDeployment(Environment.ProcessPath, File.Exists, Directory.Exists),
                CurrentSession, NativeWts.IsCurrentAccountRdpSession);
            return StartCore(context, SeatConstants.SeatId, new WindowsScheduler());
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            return new(false, "interactive_context_unavailable", NativeError(error));
        }
    }

    internal static InteractiveAgentStartResult StartCore(InteractiveAgentContext context, string seat,
        IInteractiveAgentScheduler scheduler)
    {
        var fullAdmin = context.CallerIsFullAdministrator;
        InteractiveAgentStartResult Refuse(string code) => new(false, code, CallerIsFullAdministrator: fullAdmin);
        if (!context.InteractiveDesktop || !IsUserSid(context.UserSid)) return Refuse("interactive_desktop_required");
        // Windows ignores LUA for the built-in Administrator and when UAC is off. In that case a full
        // administrator can use their own session. A filtered caller cannot rely on LUA at the target.
        if (!fullAdmin && (context.UserSid.EndsWith("-500", StringComparison.Ordinal) || context.UacEnabled is not true))
            return Refuse("target_privilege_unverified");
        if (!SeatAddress.TryNumber(seat, out int number)) return Refuse("invalid_seat");
        if (context.Deployment is not { } deployment) return Refuse("agent_bootstrap_unavailable");

        IInteractiveAgentRegistration? registration = null;
        var result = Refuse("rdp_proof_required");
        try
        {
            int? session = context.CurrentAuthorizedSession();
            if (session is not > 0 || !IsEligible(context, session.Value))
                return result;

            string id = SeatAddress.Id(number);
            string arguments = deployment.Portable
                ? FormattableString.Invariant($"--start-seat-agent {id} {context.ParentSession} {session.Value}")
                : FormattableString.Invariant($"--agent --seat {id} --parent-session {context.ParentSession} --expected-session {session.Value}");
            var task = new InteractiveAgentTask("AgentDesk-Interactive-" + Guid.NewGuid().ToString("N"),
                deployment.Executable, arguments, context.UserSid, session.Value);
            result = Refuse("task_registration_failed");
            registration = scheduler.Create(task);
            result = Refuse("rdp_proof_expired");
            if (context.CurrentAuthorizedSession() == session && IsEligible(context, session.Value))
            {
                result = Refuse("task_dispatch_failed");
                if (registration.Dispatch()) result = result with { Dispatched = true, Code = "task_dispatched" };
            }
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            result = result with { Error = NativeError(error) };
        }
        finally
        {
            if (registration != null)
            {
                try { registration.Delete(); }
                catch (Exception error) when (ExpectedFailure(error))
                {
                    result = result with { CleanupError = NativeError(error) };
                }
            }
        }
        return result;
    }

    private static bool IsEligible(InteractiveAgentContext context, int session)
    {
        if (context.ParentSession <= 0 || session == context.ParentSession) return false;
        uint console = context.CurrentConsoleSession();
        return console != uint.MaxValue && (uint)session != console && context.IsCurrentAccountRdpSession(session);
    }

    internal static InteractiveAgentDeployment? ResolveDeployment(string? processPath, Func<string, bool> fileExists,
        Func<string, bool> directoryExists)
    {
        if (processPath == null) return null;
        var host = new FileInfo(processPath);
        var release = host.Directory;
        var backend = release?.Parent;
        var root = backend?.Parent;
        if (!host.Name.Equals("MultiSessionSeatHost.exe", StringComparison.OrdinalIgnoreCase) ||
            release?.Name.Equals("release-v09", StringComparison.OrdinalIgnoreCase) != true ||
            backend?.Name.Equals("backend", StringComparison.OrdinalIgnoreCase) != true || root == null || !fileExists(host.FullName))
            return null;
        string runtime = Path.Combine(root.FullName, ".runtime");
        if (!directoryExists(runtime)) return new(host.FullName, false);
        string bootstrap = Path.Combine(root.FullName, "AgentDesk.exe");
        return fileExists(bootstrap) && fileExists(Path.Combine(runtime, "dotnet.exe")) &&
            directoryExists(Path.Combine(runtime, "host", "fxr")) &&
            directoryExists(Path.Combine(runtime, "shared", "Microsoft.WindowsDesktop.App")) ? new(bootstrap, true) : null;
    }

    private static bool IsUserSid(string sid)
    {
        try
        {
            var identity = new SecurityIdentifier(sid);
            return !identity.IsWellKnown(WellKnownSidType.LocalSystemSid) &&
                !identity.IsWellKnown(WellKnownSidType.LocalServiceSid) &&
                !identity.IsWellKnown(WellKnownSidType.NetworkServiceSid) &&
                !identity.IsWellKnown(WellKnownSidType.AnonymousSid);
        }
        catch (ArgumentException) { return false; }
    }

    private static bool IsFullAdministrator(WindowsIdentity identity)
    {
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return false;
        if (!GetTokenInformation(identity.AccessToken, 20, out int elevation, sizeof(int), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return elevation != 0;
    }

    private static bool? UacEnabled()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
        return key?.GetValue("EnableLUA") is int enabled ? enabled != 0 : null;
    }

    private static bool ExpectedFailure(Exception error) => error is COMException or Win32Exception or IOException
        or UnauthorizedAccessException or SecurityException or InvalidOperationException or RuntimeBinderException
        or PlatformNotSupportedException;

    private static int NativeError(Exception error) => error is Win32Exception win32 ? win32.NativeErrorCode : error.HResult;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass,
        out int information, int length, out int resultLength);

    private sealed class WindowsScheduler : IInteractiveAgentScheduler
    {
        public IInteractiveAgentRegistration Create(InteractiveAgentTask task)
        {
            var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic folder = service.GetFolder(@"\");
            dynamic definition = service.NewTask(0);
            definition.Principal.UserId = task.UserSid;
            definition.Principal.LogonType = InteractiveAgentTask.InteractiveToken;
            definition.Principal.RunLevel = InteractiveAgentTask.LeastPrivilege;
            definition.Settings.Enabled = true;
            definition.Settings.AllowDemandStart = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";
            dynamic action = definition.Actions.Create(0);
            action.Path = task.Executable;
            action.Arguments = task.Arguments;
            action.WorkingDirectory = Path.GetDirectoryName(task.Executable)!;
            dynamic registered = folder.RegisterTaskDefinition(task.Name, definition, InteractiveAgentTask.CreateOnly,
                task.UserSid, null, InteractiveAgentTask.InteractiveToken, null);
            return new WindowsRegistration(folder, registered, task);
        }
    }

    private sealed class WindowsRegistration(object folder, object registered, InteractiveAgentTask task) : IInteractiveAgentRegistration
    {
        public bool Dispatch()
        {
            dynamic scheduled = registered;
            dynamic running = scheduled.RunEx(null, InteractiveAgentTask.UseSessionAndSid, task.SessionId, task.UserSid);
            if (running == null) return false;
            // An accepted request may merely be queued. Do not delete it until the scheduler has entered running state.
            var watch = Stopwatch.StartNew();
            while ((int)running.State == 2 && watch.Elapsed < TimeSpan.FromSeconds(2))
            {
                Thread.Sleep(50);
                running.Refresh();
            }
            return (int)running.State == 4;
        }

        public void Delete()
        {
            dynamic containingFolder = folder;
            // This registration was created with CREATE_ONLY and this unique name. Never delete a name from the caller.
            containingFolder.DeleteTask(task.Name, 0);
        }
    }
}
