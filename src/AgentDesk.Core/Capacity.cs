namespace AgentDesk.Core;

public sealed partial class Pool
{
    // Published catalogs are immutable. In-flight callers can finish on an old snapshot
    // while a settings request installs additional controllers and their operation lanes.
    private sealed record Catalog(Dictionary<string,SeatConfig> Seats,Dictionary<string,SemaphoreSlim> Lanes);
    private volatile Catalog catalog;
    private Dictionary<string,SeatConfig> configs=>catalog.Seats;
    private Dictionary<string,SemaphoreSlim> lanes=>catalog.Lanes;
    private readonly bool managedCapacity;
    private readonly Action<IReadOnlyList<SeatConfig>>? claimControllers;
    private readonly Func<SeatConfig,bool> supportsInitialSize;
    private int CapacityLimit=>managedCapacity?SeatAddress.MaxSeats:configs.Count;

    private void Materialize(int count)
    {
        if(!managedCapacity) return;
        var old=catalog;
        var added=Enumerable.Range(1,count).Where(n=>!old.Seats.ContainsKey(SeatAddress.Id(n)))
            .Select(n=>new SeatConfig(SeatAddress.Id(n),$"http://127.0.0.1:{SeatAddress.Port(n)}")).ToArray();
        if(added.Length==0) return;
        claimControllers?.Invoke(added);
        var next=new Catalog(new(old.Seats),new(old.Lanes));
        foreach(var cfg in added)
        {
            next.Seats.Add(cfg.Id,cfg);
            next.Lanes.Add(cfg.Id,new SemaphoreSlim(1,1));
            state.Seats.TryAdd(cfg.Id,new SeatRecord { Id=cfg.Id });
        }
        catalog=next;
    }

    private bool Retiring(SeatRecord s) => !configs.ContainsKey(s.Id) || (managedCapacity ?
        !SeatAddress.TryNumber(s.Id,out var number) || number>state.Settings.MaxSeats :
        !configs.Keys.Take(state.Settings.MaxSeats).Contains(s.Id));
    private bool VisibleSeat(SeatRecord s)=>!Retiring(s) || s.TaskId!=null || s.NativeLogin!=null || s.ShutdownStatus!=null ||
        s.OperatorSetup || s.ReservedTaskId!=null || s.TaskWakeTaskId!=null || s.SetupStatus=="starting" ||
        transitions.ContainsKey(s.Id) || WakeCancellationPending(s);

    public SeatConfig GetConfig(string id)=>configs[id];
    public int[] PeerNumbers()=>configs.Values.Where(s=>IsCanonical(s,out _))
        .Select(s=>{SeatAddress.TryNumber(s.Id,out int n);return n;}).Order().ToArray();

    public static bool IsCanonical(SeatConfig s,out int number)=>SeatAddress.TryNumber(s.Id,out number) &&
        Uri.TryCreate(s.Url,UriKind.Absolute,out var u) && u.Scheme=="http" && u.Host=="127.0.0.1" && u.Port==SeatAddress.Port(number) &&
        u.AbsolutePath=="/" && u.UserInfo=="" && u.Query=="" && u.Fragment=="";

    private bool CanConfigureInitialResolution(SeatRecord s,string owner)=>!storageFault && !Retiring(s) && s.ShutdownStatus==null &&
        configs.TryGetValue(s.Id,out var cfg) && supportsInitialSize(cfg) && !live.ContainsKey(s.Id) &&
        s.TaskId==null && s.NativeLogin==null && s.ReservedTaskId==null && !transitions.ContainsKey(s.Id) && !WakeCancellationPending(s) &&
        s.SetupStatus is not ("starting" or "requested") &&
        (!s.OperatorSetup || SetupReclaimable(s) || DeskJson.Equal(s.SetupOwner,DeskJson.Hash(owner)));
}
