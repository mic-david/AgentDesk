using AiDesktopSeat.Core;
using AgentDesk.Core;

namespace AiDesktopSeat;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Contains("--agent",StringComparer.OrdinalIgnoreCase))
        {
            int seat=Array.IndexOf(args,"--seat");
            string? id=seat>=0 && seat+1<args.Length?args[seat+1]:null;
            AgentStartup.Record(id,"managed-entry");
            try
            {
                int result=Run(args);
                AgentStartup.Record(id,"managed-exit",code:result);
                return result;
            }
            catch(Exception error)
            {
                AgentStartup.Record(id,"managed-failed",code:error.HResult);
                return 1;
            }
        }
        return Run(args);
    }

    private static int Run(string[] args)
    {
        if ((args.Length >= 1 && args[0] == "--ensure-seat") || args.SequenceEqual(new[] { "--pool-probe" }))
        {
            // A WinExe launched by Broker has redirected pipes and no console.
            // Setting Console.OutputEncoding calls SetConsoleOutputCP and throws
            // ERROR_INVALID_HANDLE in precisely that supported launch mode.
            var utf8 = new System.Text.UTF8Encoding(false);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
        }
        if (args.Length >= 1 && args[0] == "--ensure-seat")
        {
            if (args.Length < 2 || !SeatLaunchOptions.TryInteger(args[1], out int number))
            {
                Console.Error.WriteLine("Provide a numeric seat number for --ensure-seat.");
                return 2;
            }
            return SeatProvisioner.Run(number, args);
        }
        if (args.SequenceEqual(new[] { "--pool-probe" }))
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId,
                userSid = identity.User?.Value, appContainer = NativeWts.IsAppContainer(),
                interactive = Environment.UserInteractive, launchProtocolVersion = 6, maxSeats = SeatAddress.MaxSeats,
                nativeOperator = true
            }));
            return 0;
        }
        if (NativeWts.IsAppContainer())
        {
            Console.Error.WriteLine("Normal desktop context required. Run Start.cmd from Windows Explorer; AppContainer cannot create this WTS child session.");
            return 7;
        }
        int seatIndex = Array.IndexOf(args,"--seat");
        if(seatIndex < 0 || seatIndex+1 >= args.Length) return 2;
        int port;
        DesktopSize initialSize;
        bool pool = args.Contains("--pool", StringComparer.OrdinalIgnoreCase);
        bool frameBufferRedirection;
        TaskWake? taskLogin;
        int? previousOperatorSession=null;
        DateTimeOffset? previousOperatorLogon=null;
        OperatorAttemptClaim? operatorClaim=null;
        try
        {
            SeatConstants.ConfigureSeat(args[seatIndex+1]);
            initialSize = DesktopSize.Parse(args);
            frameBufferRedirection = SeatLaunchOptions.ParseFrameBufferRedirection(args);
            port = SeatLaunchOptions.HostPort(SeatConstants.SeatId, pool, args);
            taskLogin = TaskWake.Parse(SeatConstants.SeatId,args,controller:true);
            if(pool && args.Contains("--operator-start",StringComparer.Ordinal))
                operatorClaim=OperatorAttemptClaim.Parse(SeatConstants.SeatId,args);
            if(SeatLaunchOptions.Option(args,"--operator-previous-session") is string previous)
            {
                if(!pool || !args.Contains("--operator-start") || !SeatLaunchOptions.TryInteger(previous,out int number) ||
                   number<=0 || number==System.Diagnostics.Process.GetCurrentProcess().SessionId)
                    throw new ArgumentException("Invalid previous operator session.");
                previousOperatorSession=number;
            }
            if(SeatLaunchOptions.Option(args,"--operator-session-logon") is string logon)
            {
                if(previousOperatorSession==null || !long.TryParse(logon,out long ticks) || ticks<=DateTimeOffset.UnixEpoch.UtcTicks ||
                   ticks>DateTimeOffset.UtcNow.UtcTicks) throw new ArgumentException("Invalid operator login instance.");
                previousOperatorLogon=new DateTimeOffset(ticks,TimeSpan.Zero);
            }
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        TaskWakeLease? wake;
        try { wake=TaskWakeLease.Open(taskLogin,viaHelper:true); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }
        using var wakeRegistration=wake;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (args.Any(a => string.Equals(a, "--agent", StringComparison.OrdinalIgnoreCase)))
        {
            int index = Array.IndexOf(args, "--parent-session");
            if (index < 0 || index + 1 >= args.Length || !int.TryParse(args[index+1], out int parentSession)) return 2;
            if(SeatLaunchOptions.Option(args,"--expected-session") is string expected &&
                (!SeatLaunchOptions.TryInteger(expected,out int target) || target<=0 || target==parentSession ||
                 target!=System.Diagnostics.Process.GetCurrentProcess().SessionId))
            {
                AgentStartup.Record(SeatConstants.SeatId,"target-session-mismatch",parentSession,7);
                return 7;
            }
            return SeatAgent.Run(parentSession);
        }

        // 主控端单实例保护
        using var hostMutex = new Mutex(true, @"Local\MultiSessionSeat_Host_" + SeatConstants.SeatId, out bool createdNew);
        if (!createdNew)
        {
            return 0;
        }

        bool startHidden = args.Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));
        bool autoConnect = args.Any(a => string.Equals(a, "--autoconnect", StringComparison.OrdinalIgnoreCase));
        Application.Run(new MainForm(startHidden, autoConnect, port, initialSize, frameBufferRedirection, pool,
            args.Contains("--operator-start", StringComparer.Ordinal),wake,previousOperatorSession,previousOperatorLogon,operatorClaim));
        return 0;
    }
}
