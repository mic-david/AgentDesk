using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using AgentDesk.Broker;
using AgentDesk.Core;

static class ClaimTests
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length!=0) return await InChild(args);
        // Only named claims are exercised. No controller is started and no TCP connection is opened.
        int[] ports=UnusedPorts();
        int original=ports[0], first=ports[1], blocked=ports[2], extra=ports[3];
        var owner=new ControllerClaims(Seats(original));
        try
        {
            using var holder=StartChild("--hold",[blocked]);
            try
            {
                var ready=await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8));
                Check(ready=="ready","Could not establish the external controller claim.");
                try
                {
                    owner.Ensure(Seats(original,first,blocked));
                    throw new Exception("Growth accepted a port owned by another process.");
                }
                catch (DeskException ex) when (ex.Status==409 && ex.Code=="controller_in_use" &&
                    ex.Message.Contains(blocked.ToString()) && ex.Message.Contains("already holds")) { }
                await Probe(false,first);
                await Probe(true,original);
                await Probe(true,blocked);
                Console.WriteLine("PASS second-port conflict rolled back only the new ports");
            }
            finally
            {
                if (!holder.HasExited) { await holder.StandardInput.WriteLineAsync("release"); holder.StandardInput.Close(); }
                await holder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            await Task.WhenAll(Enumerable.Range(0,8).Select(i=>Task.Run(()=>
                owner.Ensure(i%2==0 ? Seats(first,blocked,original,first) : Seats(extra,original,blocked)))));
            owner.Ensure(Seats(original));
            owner.Ensure([]);
            foreach (int port in ports) await Probe(true,port);
            Console.WriteLine("PASS concurrent overlapping growth was idempotent; smaller requests preserved every claim");

            var race=Enumerable.Range(0,24).Select(i=>Task.Run(()=> {
                if (i%3==0) owner.Dispose();
                else
                {
                    try { owner.Ensure(Seats(original,extra)); }
                    catch (ObjectDisposedException) { }
                }
            }));
            await Task.WhenAll(race);
            try { owner.Ensure([]); throw new Exception("A disposed claim owner accepted a request."); }
            catch (ObjectDisposedException) { }
            await Probe(false,ports);
            Console.WriteLine("PASS concurrent disposal released the full portfolio for another process");
        }
        finally { owner.Dispose(); }
        return 0;
    }

    static int[] UnusedPorts()
    {
        for (int attempt=0;attempt<12;attempt++)
        {
            int first=RandomNumberGenerator.GetInt32(49152,65000);
            int[] ports=[first,first+1,first+2,first+3];
            try { using var trial=new ControllerClaims(Seats(ports)); return ports; }
            catch (DeskException ex) when(ex.Code=="controller_in_use") { }
        }
        throw new Exception("Cannot find unclaimed test port numbers.");
    }

    static SeatConfig[] Seats(params int[] ports) =>
        ports.Select(p=>new SeatConfig("test-"+p,$"http://127.0.0.1:{p}")).ToArray();

    static Process StartChild(string mode,int[] ports)
    {
        var start=new ProcessStartInfo(Environment.ProcessPath!) {
            UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add(mode);
        foreach (int port in ports) start.ArgumentList.Add(port.ToString());
        return Process.Start(start) ?? throw new IOException("Cannot start claim test helper.");
    }

    static async Task<int> InChild(string[] args)
    {
        try
        {
            using var claims=new ControllerClaims(Seats(args.Skip(1).Select(int.Parse).ToArray()));
            if (args[0]=="--hold")
            {
                Console.WriteLine("ready");
                await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
            else if (args[0]!="--probe") return 2;
            return 0;
        }
        catch (DeskException ex) when (ex.Status==409 && ex.Code=="controller_in_use")
        {
            Console.Error.WriteLine(ex.Message);
            return 9;
        }
    }

    static async Task Probe(bool occupied,params int[] ports)
    {
        using var probe=StartChild("--probe",ports);
        var error=probe.StandardError.ReadToEndAsync();
        await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
        string detail=await error;
        Check(probe.ExitCode==(occupied?9:0) && (!occupied || detail.Contains("already holds")),
            $"Unexpected claim result {probe.ExitCode} for {string.Join(',',ports)}. {detail}");
    }

    static void Check(bool value,string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
