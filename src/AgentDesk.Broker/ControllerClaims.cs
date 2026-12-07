using AgentDesk.Core;

namespace AgentDesk.Broker;

// Hold a named kernel object for each controller for the lifetime of the broker.
// Creation is atomic. No thread-affine mutex ownership needs to cross an async continuation.
public sealed class ControllerClaims : IDisposable
{
    private const string BatchGuard = @"Global\AgentDesk.Controller.ClaimBatch";
    private readonly object sync = new();
    private readonly Dictionary<int,Mutex> claims = [];
    private bool disposed;

    public ControllerClaims(IEnumerable<SeatConfig> seats) => Ensure(seats);

    public void Ensure(IEnumerable<SeatConfig> seats)
    {
        ArgumentNullException.ThrowIfNull(seats);
        // Validate the entire request before creating any kernel objects.
        var ports=seats.Select(s => Port(s.Url)).Distinct().Order().ToArray();
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            var additional=ports.Where(p => !claims.ContainsKey(p)).ToArray();
            if (additional.Length==0) return;
            // Concurrent growing brokers must not see a partially acquired batch that will roll back.
            // This mutex is held only inside this synchronous method, never across an await.
            using var guard=new Mutex(false,BatchGuard);
            bool entered;
            try { entered=guard.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { entered=true; }
            if (!entered) throw new DeskException(409,"controller_in_use","Another broker is updating controller claims. Retry the capacity change.");
            try { AddBatch(additional); }
            finally { guard.ReleaseMutex(); }
        }
    }

    static int Port(string address)
    {
        if (!Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme!="http" ||
            uri.Host!="127.0.0.1" || uri.Port<1)
            throw new ArgumentException("A controller must have an explicit loopback HTTP endpoint.",nameof(address));
        return uri.Port;
    }

    void AddBatch(int[] additional)
    {
        var acquired=new List<int>(additional.Length);
        claims.EnsureCapacity(claims.Count+additional.Length);
        try
        {
            foreach (int port in additional)
            {
                Mutex handle;
                bool created;
                try { handle=new Mutex(false,$@"Global\AgentDesk.Controller.TcpLoopback.{port}",out created); }
                catch (UnauthorizedAccessException) { throw Occupied(port); }
                catch (WaitHandleCannotBeOpenedException) { throw Occupied(port); }
                if (!created)
                {
                    handle.Dispose();
                    throw Occupied(port);
                }
                claims.Add(port,handle);
                acquired.Add(port);
            }
        }
        catch
        {
            foreach (int port in acquired)
            {
                claims[port].Dispose();
                claims.Remove(port);
            }
            throw;
        }
    }

    static DeskException Occupied(int port) =>
        new(409,"controller_in_use",$"Another broker already holds the lease on controller port {port}.");

    public void Dispose()
    {
        lock(sync)
        {
            if (disposed) return;
            disposed=true;
            foreach (var handle in claims.Values) handle.Dispose();
            claims.Clear();
        }
    }
}
