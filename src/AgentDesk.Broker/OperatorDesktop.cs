using AgentDesk.Core;

namespace AgentDesk.Broker;

public sealed partial class ControllerBackend
{
    async Task<Peer> OperatorPeer(HttpClient client,SeatConfig seat,string identity,ControllerStamp? expected)
    {
        var peer=await Identify(client,seat,identity,allowOperatorInput:true);
        RequireWake(peer);
        if(peer.ControllerPid is not >0 || peer.ControllerPid==peer.Pid || peer.ControllerInstance==null ||
            expected!=null && expected!=ControllerStamp.From(Describe(peer)))
            throw Conflict("原生控制器已更换，工位仍由操作员保留。");
        var authenticated=ParseStatus(await Send(client,peer,"/status",Empty),seat,identity,allowOperatorInput:true);
        RequireReportPeer(authenticated,Describe(peer),exactInstance:true);
        RequireWake(authenticated);
        return authenticated;
    }

    // An older persisted reservation can lack the controller stamp. Only an explicit UI open
    // may adopt it, and only while the original authenticated child still confirms a reservation.
    public async Task<ControllerStamp> IdentifyReservedOperatorAsync(SeatConfig seat,string identity)
    {
        using var client=Connect(seat);
        var peer=await OperatorPeer(client,seat,identity,null);
        if(!peer.LoginReserved) throw Conflict("原生控制器未确认此前保留的工位。");
        return ControllerStamp.From(Describe(peer))!;
    }

    public async Task ReleaseOperatorInputAsync(SeatConfig seat,string identity,ControllerStamp controller)
    {
        using var client=Connect(seat);
        var peer=await OperatorPeer(client,seat,identity,controller);
        if(peer.LoginReserved || !peer.ViewOnly) throw Conflict("原生窗口已有操作员，无法核实任务输入释放。");
        if(!Flag(await Send(client,peer,"/input/release",Empty),"released"))
            throw new IOException("控制器未确认键鼠已释放。");
        await OperatorPeer(client,seat,identity,controller);
    }

    public async Task OpenOperatorAsync(SeatConfig seat,string identity,ControllerStamp controller)
    {
        using var client=Connect(seat);
        var peer=await OperatorPeer(client,seat,identity,controller);
        // Readiness inspects the input desktop and held-key counts, never the screen or credentials.
        var desktop=await Desktop(client,peer,default);
        if(desktop==DesktopState.Unverified) throw Conflict("Windows 尚未核实此工位的输入桌面。");
        await Send(client,peer,peer.OperatorControls?"/seat/operator":"/seat/login",Empty);
        var shown=await OperatorPeer(client,seat,identity,controller);
        if(!shown.LoginReserved || !shown.Visible || shown.ViewOnly)
            throw Conflict("Windows 未确认此工位的可操作桌面已打开。");
    }

    public async Task<bool> OperatorClosedAsync(SeatConfig seat,string identity,ControllerStamp controller)
    {
        using var client=Connect(seat);
        var peer=await OperatorPeer(client,seat,identity,controller);
        if(!peer.LoginReserved) throw Conflict("原生窗口的保留状态已变化。");
        return !peer.Visible && peer.ViewOnly;
    }

    public async Task<BackendInfo> ReturnOperatorAsync(SeatConfig seat,string identity,ControllerStamp controller,bool onlyIfClosed)
    {
        using var client=Connect(seat);
        var peer=await OperatorPeer(client,seat,identity,controller);
        if(onlyIfClosed && (!peer.LoginReserved || peer.Visible || !peer.ViewOnly))
            throw Conflict("操作员仍在使用此工位。");

        if(peer.OperatorControls && peer.LoginReserved)
            await Send(client,peer,"/seat/operator-hide",DeskJson.Element(new {onlyIfClosed}));
        else if(peer.Visible)
            await Send(client,peer,"/seat/hide",Empty);
        peer=await OperatorPeer(client,seat,identity,controller);
        if(peer.Visible || !peer.ViewOnly) throw Conflict("原生窗口仍然可见，或仍允许键鼠输入。");
        await RequireDesktop(client,peer,default);
        if(peer.LoginReserved)
            await Send(client,peer,"/seat/viewonly",DeskJson.Element(new {viewOnly=true}));
        peer=await OperatorPeer(client,seat,identity,controller);
        if(peer.Visible || !peer.ViewOnly || peer.LoginReserved) throw Conflict("工位的只读状态尚未核实。");
        await RequireDesktop(client,peer,default);
        var frame=await Send(client,peer,"/screenshot",DeskJson.Element(new {format="png",engine="auto"}));
        DecodeNativeFrame(VerifyLoginFrame(frame,peer),peer.Width,peer.Height);
        var verified=await OperatorPeer(client,seat,identity,controller);
        if(verified.Visible || !verified.ViewOnly || verified.LoginReserved ||
           verified.Width!=peer.Width || verified.Height!=peer.Height) throw Conflict("核验期间原生窗口发生变化。");
        await RequireDesktop(client,verified,default);
        return Describe(verified);
    }
}
