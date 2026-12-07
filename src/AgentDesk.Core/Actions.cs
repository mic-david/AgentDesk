using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDesk.Core;

public sealed partial class Pool
{
    private readonly Dictionary<string,TaskCompletionSource> transitions = [];
    private void StartTransition(string id) => transitions.Add(id,new(TaskCreationOptions.RunContinuationsAsynchronously));
    private void EndTransition(string id) { if(transitions.Remove(id,out var completed)) completed.SetResult(); }
    private static readonly HashSet<string> readOnly = ["screenshot","window_list","mouse_pos","selftest_read"];
    private static readonly HashSet<string> manualActions = ["mouse_move","mouse_click","mouse_drag","mouse_scroll","keyboard_type","keyboard_press","keyboard_hotkey"];
    private static void Generation(DeskTask t,long generation)
    {
        if (t.LeaseGeneration != generation) throw Conflict("租约已变化，请重新读取任务状态。");
    }
    private static void Guard(SeatRecord s,string? expected,long generation)
    {
        if (s.TaskId != expected || s.LeaseGeneration != generation) throw Conflict("该工位的任务或控制权限已变化。");
    }
    private void Stable(SeatRecord s)
    {
        Writable();
        if(s.ShutdownStatus!=null) throw Conflict("工位注销尚未核实。");
        if (s.TaskWakePhase!=null) throw Conflict("The workstation is reserved for task preparation or verification.");
        if (!VisibleSeat(s)) throw Conflict("工位已退休。");
        if (s.NativeLogin!=null) throw Conflict("此工位由 Windows 登录窗口独占，请先返回并验证桌面。");
        if (s.OperatorSetup) throw Conflict("工位正在为操作员启动，请先完成登录。");
        if (transitions.ContainsKey(s.Id)) throw Conflict("工位正在切换状态。");
    }
    private BackendInfo Identity(SeatRecord s,DeskTask? t)
    {
        if(s.ShutdownStatus!=null) throw Conflict("工位注销尚未核实。");
        if(!VisibleSeat(s)) throw Conflict("工位已退休。");
        if (!live.TryGetValue(s.Id,out var info)) throw Unavailable("工位离线。");
        if (t!=null && t.SeatIdentity != info.Identity) throw Conflict("原任务的桌面身份已变化。");
        return info;
    }
    private static void RequireAction(BackendInfo info,string action)
    {
        if (!info.Capabilities.Contains(action))
            throw new DeskException(422,"unsupported_action",$"当前工位不支持 {action}。");
    }
    private static JsonElement BoundedArgs(string action,JsonElement args, BackendInfo info, string taskId)
    {
        if (args.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
            throw Invalid("args must be an object.");
        var p=args.ValueKind==JsonValueKind.Object ? JsonNode.Parse(args.GetRawText())!.AsObject() : new JsonObject();
        if (p.ContainsKey("taskId") || p.ContainsKey("expectedSessionId") || p.ContainsKey("expectedUserSid"))
            throw Invalid("控制器身份字段由服务管理。");
        int Number(string k,int lo,int hi,bool required=false)
        {
            if (!p.ContainsKey(k) && !required) return 0;
            if (p[k] is not JsonValue j || !j.TryGetValue<int>(out var n) || n<lo || n>hi) throw Invalid($"Invalid {k}.");
            return n;
        }
        string Str(string k,int max,bool required=true)
        {
            if (!p.ContainsKey(k) && !required) return "";
            if (p[k] is not JsonValue j || !j.TryGetValue<string>(out var x) || x.Length>max || (required && x.Length==0))
                throw Invalid($"Invalid {k}.");
            return x;
        }
        string[] keys = action switch {
            "screenshot" => ["engine","format","quality"],
            "mouse_move" => ["x","y"],
            "mouse_click" => ["x","y","button","action"],
            "mouse_drag" => ["x1","y1","x2","y2","button","durationMs","steps"],
            "mouse_scroll" => ["x","y","deltaX","deltaY"],
            "keyboard_type" => ["text","delayMs"],
            "keyboard_press" => ["key","holdMs"],
            "keyboard_hotkey" => ["keys","holdMs"],
            "app_launch" => ["target","args","workingDirectory"],
            "window_focus" => ["hwnd","title"],
            "mouse_pos" or "window_list" or "selftest_open" or "selftest_read" or "selftest_close" => [],
            _ => throw Invalid("Unknown action.")
        };
        if (p.Any(x=>!keys.Contains(x.Key))) throw Invalid($"Unknown argument for {action}.");
        foreach (string x in new[]{"x","x1","x2"}) Number(x,0,info.Width-1,action=="mouse_move" && x=="x" || action=="mouse_drag" && x!="x");
        foreach (string y in new[]{"y","y1","y2"}) Number(y,0,info.Height-1,action=="mouse_move" && y=="y" || action=="mouse_drag" && y!="y");
        if (p.ContainsKey("x")!=p.ContainsKey("y")) throw Invalid("x and y must be supplied together.");
        if (p.ContainsKey("button") && Str("button",8) is not ("left" or "middle" or "right")) throw Invalid("Invalid mouse button.");
        if (p.ContainsKey("action") && Str("action",8) is not ("click" or "double" or "up") &&
            !(Str("action",8)=="down" && info.Capabilities.Contains("mouse_hold"))) throw Invalid("Use a bounded click or drag.");
        Number("deltaX",-12000,12000); Number("deltaY",-12000,12000);
        Number("durationMs",0,1500); Number("steps",2,60); Number("holdMs",0,500);
        if (action=="keyboard_type")
        {
            var value=Str("text",4096);
            var delayed=Number("delayMs",0,25)*value.Length;
            if (delayed>1500 || delayed+25*value.Count(c=>c=='\n')>4000) throw Invalid("输入持续时间过长，请拆分文本。");
        }
        if (action=="keyboard_press") Str("key",32);
        if (action=="keyboard_hotkey" && (p["keys"] is not JsonArray a || a.Count is <1 or >8 ||
            a.Any(v=> v is not JsonValue j || !j.TryGetValue<string>(out var k) || string.IsNullOrWhiteSpace(k) || k.Length>32)))
            throw Invalid("Invalid keys.");
        if (action=="screenshot")
        {
            if (p.ContainsKey("format") && Str("format",8) is not ("png" or "jpeg" or "jpg")) throw Invalid("Invalid screenshot format.");
            Number("quality",1,100);
            Str("engine",24,false);
        }
        if (action=="app_launch")
        {
            Str("target",1024); Str("args",4096,false); Str("workingDirectory",1024,false);
        }
        if (action=="app_launch" || action.StartsWith("selftest_")) p["taskId"]=taskId;
        return DeskJson.Element(p);
    }
    public Task<JsonElement> AgentActionAsync(string id,string token,long gen,string action,JsonElement args,long? display)
    {
        lock (sync)
        {
            var t=Auth(id,token);
            Generation(t,gen);
            if (t.SeatId==null) throw Conflict("任务尚未占用工位。");
            return ExecuteAsync(Seat(t.SeatId),t,gen,action,args,display,null);
        }
    }
    public Task<JsonElement> ManualInputAsync(string seatId,string? expected,long gen,string owner,string action,JsonElement args,long? display)
    {
        lock(sync)
        {
            var s=Seat(seatId);
            Guard(s,expected,gen);
            if (!manualActions.Contains(action)) throw Invalid("Unsupported manual input.");
            if (s.TaskId==null) throw Conflict("工位尚未接管。");
            return ExecuteAsync(s,TaskById(s.TaskId),gen,action,args,display,owner);
        }
    }
    private async Task<JsonElement> ExecuteAsync(SeatRecord s,DeskTask t,long gen,string action,JsonElement args,long? display,string? owner)
    {
        bool read=readOnly.Contains(action);
        void Check()
        {
            Stable(s);
            Guard(s,t.Id,gen);
            RequireAllocationPermission();
            if (state.Settings.Panic) throw Conflict("全局暂停中。");
            if (owner == null && t.Status!="running" && !(read && t.Status=="waiting"))
                throw Conflict("当前任务状态不接受该操作。");
            if (owner==null && Expired(t)) throw Conflict("连接已超时，请发送心跳并刷新任务状态。");
            if (owner!=null && (t.Status!="manual" || !DeskJson.Equal(s.ManualOwner,DeskJson.Hash(owner))))
                throw Conflict("当前页面未取得工位输入权。");
            if (action.StartsWith("mouse_") && action!="mouse_pos" && s.DisplayGeneration!=display)
                throw Conflict("画面坐标已变化，请重新观察。");
        }
        Check();
        var lane=lanes[s.Id];
        await lane.WaitAsync();
        try
        {
            string identity;
            JsonElement bounded;
            lock(sync)
            {
                Check();
                var info=Identity(s,t);
                RequireAction(info,action);
                identity=info.Identity;
                bounded=BoundedArgs(action,args,info,t.RunId ?? t.Id);
            }
            // Pull fresh dimensions before coordinate injection to catch external display changes.
            if (action.StartsWith("mouse_") && action!="mouse_pos")
            {
                var current=await backend.ProbeAsync(configs[s.Id]);
                lock(sync)
                {
                    if (current.Identity!=identity) throw Conflict("桌面身份已变化。");
                    UpdateDimensions(s,current.Width,current.Height);
                    Check();
                }
            }
            if (!read && t.BaselineWindows==null)
            {
                var windows=await backend.CallAsync(configs[s.Id],identity,"window_list",DeskJson.Element(new{}));
                var baseline=WindowKeys(windows);
                lock(sync) { Check(); t.BaselineWindows=baseline; }
            }
            lock(sync)
            {
                Check();
                if (!read)
                {
                    if (manualActions.Contains(action)) { t.HasInput=true; t.InputReleaseConfirmed=false; }
                    t.PendingAction=action; Save();
                }
            }
            JsonElement data;
            try
            {
                data=await backend.CallAsync(configs[s.Id],identity,action,bounded);
                lock(sync)
                {
                    if (action=="app_launch")
                    {
                        var app=new OwnedApp(data.GetProperty("pid").GetInt32(),data.GetProperty("startUtcTicks").GetInt64(),data.GetProperty("sessionId").GetInt32());
                        if (app.Pid<=0 || app.StartUtcTicks<=0 || app.SessionId!=s.LastSessionId) throw new InvalidDataException("未能核实进程归属。");
                        t.Apps.Add(app);
                    }
                    if (!read) { t.PendingAction=null; Save(); }
                    if (action=="screenshot") UpdateDimensions(s,data.GetProperty("width").GetInt32(),data.GetProperty("height").GetInt32());
                }
            }
            catch(Exception ex)
            {
                lock(sync)
                {
                    if (!read && ex is DeskException {Status:400 or 422})
                    {
                        t.PendingAction=null; Save(); throw;
                    }
                    if (!read)
                    {
                        if (action=="app_launch") t.LaunchUnconfirmed=true;
                        Attention(s,t,ex.Message);
                        Save();
                    }
                }
                throw Unavailable(ex.Message);
            }
            lock(sync)
            {
                Guard(s,t.Id,gen);
                return DeskJson.Element(new { data,leaseGeneration=gen,displayGeneration=s.DisplayGeneration });
            }
        }
        finally { lane.Release(); }
    }
    private static List<string> WindowKeys(JsonElement windows) => windows.EnumerateArray().Select(w =>
        w.GetProperty("processId").GetInt32().ToString() + "/" + w.GetProperty("hwnd").GetInt64()).ToList();
    private void UpdateDimensions(SeatRecord s,int width,int height)
    {
        if (width<=0 || height<=0) throw Unavailable("无法确认画面尺寸。");
        if (s.Width==width && s.Height==height) return;
        s.Width=width; s.Height=height; s.DisplayGeneration++;
        Save();
    }
    public async Task<(JsonElement Frame,long Generation,int? X,int? Y)> FrameAsync(string seatId,string? expected,long? gen)
    {
        SeatRecord s;
        lock(sync) s=Seat(seatId);
        if (!lanes.TryGetValue(seatId,out var lane)) throw Unavailable("工位未配置。");
        await lane.WaitAsync();
        try
        {
            string identity;
            bool cursor;
            lock(sync)
            {
                if (s.TaskWakePhase!=null) throw Conflict("Frames are unavailable during task preparation.");
                if (gen.HasValue) Guard(s,expected,gen.Value);
                if (s.NativeLogin!=null || s.OperatorSetup) throw Conflict("Windows 登录期间不提供桌面画面。");
                var info=Identity(s,s.TaskId==null?null:TaskById(s.TaskId));
                identity=info.Identity;
                RequireAction(info,"screenshot");
                cursor=s.ShowCursor && info.Capabilities.Contains("mouse_pos");
            }
            var result=await backend.CallAsync(configs[s.Id],identity,"screenshot",DeskJson.Element(new{format="jpeg",quality=65}));
            int? x=null,y=null;
            if (cursor)
            {
                try
                {
                    var pos=await backend.CallAsync(configs[s.Id],identity,"mouse_pos",DeskJson.Element(new{}));
                    x=pos.GetProperty("x").GetInt32(); y=pos.GetProperty("y").GetInt32();
                }
                catch { /* A real frame remains usable if the cursor sample fails. */ }
            }
            lock(sync)
            {
                if (gen.HasValue) Guard(s,expected,gen.Value);
                if (s.ShutdownStatus!=null) throw Conflict("工位注销尚未核实。");
                if (s.TaskWakePhase!=null) throw Conflict("Frames are unavailable during task preparation.");
                if (s.NativeLogin!=null || s.OperatorSetup) throw Conflict("Windows 登录期间不提供桌面画面。");
                UpdateDimensions(s,result.GetProperty("width").GetInt32(),result.GetProperty("height").GetInt32());
                return(result,s.DisplayGeneration,x,y);
            }
        }
        finally { lane.Release(); }
    }
}
