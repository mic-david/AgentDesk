using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace AgentDesk.InputFixture;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string label = args.Length > 0 ? args[0] : "A";
        string path = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(AppContext.BaseDirectory, "fixture-" + label + ".json");
        Application.Run(new DrawingFixture(label, path));
    }
}

internal sealed class DrawingFixture : Form
{
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point screenPoint);

    private readonly string _label, _path;
    private readonly DrawingSurface _surface;
    private readonly TextBox _task;
    private readonly Label _info;
    private readonly System.Windows.Forms.Timer _timer;
    private int _ticks;
    private bool _closed;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private readonly long _processStartedTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

    internal DrawingFixture(string label, string path)
    {
        _label = label; _path = path;
        Text = "AgentDesk Input Fixture " + label;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(0, 0); Size = new Size(1260, 770);
        BackColor = Color.White;
        var top = new Panel { Dock = DockStyle.Top, Height = 76, BackColor = Color.FromArgb(245,245,245) };
        var heading = new Label { Text = "AgentDesk · Independent seat " + label, Location = new Point(18,10), AutoSize = true, Font = new Font("Segoe UI",12,FontStyle.Bold) };
        _task = new TextBox { Text = "Ready " + label, Location = new Point(20,39), Width = 850, Font = new Font("Segoe UI",11) };
        top.Controls.Add(heading); top.Controls.Add(_task);
        var reset = new Button { Text = "Clear test canvas", Location = new Point(910,36), Size = new Size(180,29) };
        reset.Click += (_,_) => _surface!.Reset();
        top.Controls.Add(reset);
        _info = new Label { Dock = DockStyle.Bottom, Height = 32, Font = new Font("Consolas",10), Padding = new Padding(18,8,0,0) };
        _surface = new DrawingSurface(label == "A" ? Color.FromArgb(43,105,183) : Color.FromArgb(189,110,43)) { Dock = DockStyle.Fill };
        Controls.Add(_surface); Controls.Add(top); Controls.Add(_info);
        _timer = new System.Windows.Forms.Timer { Interval = 250 };
        _timer.Tick += (_,_) => {
            if (File.Exists(_path + ".close")) { Close(); return; }
            _ticks++;
            _info.Text = $"Seat {label} | PID {Environment.ProcessId} | moves {_surface.Moves} | strokes {_surface.Strokes} | tick {_ticks}";
            Save();
        };
        Shown += (_,_) => { _timer.Start(); Save(); };
        FormClosing += (_,_) => { _closed = true; _timer.Stop(); Save(); };
    }

    private void Save()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var rect = _surface.RectangleToScreen(_surface.ClientRectangle);
            var textRect = _task.RectangleToScreen(_task.ClientRectangle);
            var hitPoint = new Point(textRect.X + Math.Min(12, textRect.Width / 2), textRect.Y + textRect.Height / 2);
            var report = new { label=_label, processId=Environment.ProcessId, sessionId=Process.GetCurrentProcess().SessionId, userSid=identity.User?.Value,
                startedUtc=_started, processStartedUtcTicks=_processStartedTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                sampledUtc=DateTimeOffset.UtcNow, closed=_closed, hwnd=Handle.ToInt64(), inputText=_task.Text,
                canvas=new {x=rect.X,y=rect.Y,width=rect.Width,height=rect.Height},
                textBox=new{x=textRect.X,y=textRect.Y,width=textRect.Width,height=textRect.Height,
                    hwnd=_task.Handle.ToInt64(),hitX=hitPoint.X,hitY=hitPoint.Y,
                    hitHwnd=WindowFromPoint(hitPoint).ToInt64(),focused=_task.Focused},
                moves=_surface.Moves,strokes=_surface.Strokes,mouseDown=_surface.IsDown,points=_surface.Points.ToArray(),ticks=_ticks };
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(report));
            File.Move(temp,_path,true);
        }
        catch { /* A test-report write must never affect input or other applications. */ }
    }
}

internal sealed class DrawingSurface : Control
{
    private readonly List<(Point A,Point B)> _lines = [];
    private readonly Color _color;
    private Point _last;
    internal int Moves {get; private set;}
    internal int Strokes {get; private set;}
    internal bool IsDown {get; private set;}
    internal List<object> Points {get;}=[];
    internal DrawingSurface(Color color)
    {
        _color=color; BackColor=Color.White;
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
        MouseDown += (_,e) => { if(e.Button!=MouseButtons.Left)return;IsDown=true;Strokes++;_last=e.Location;Capture=true; };
        MouseUp += (_,e) => { if(e.Button!=MouseButtons.Left)return;IsDown=false;Capture=false; };
        MouseCaptureChanged += (_,_) => {if(!Capture)IsDown=false;};
        MouseMove += (_,e) => {if(!IsDown)return;_lines.Add((_last,e.Location));_last=e.Location;Moves++;if(Points.Count<5000)Points.Add(new{x=e.X,y=e.Y,stroke=Strokes,at=DateTimeOffset.UtcNow});Invalidate();};
    }
    internal void Reset(){_lines.Clear();Points.Clear();Moves=0;Strokes=0;IsDown=false;Invalidate();}
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        using var grid = new Pen(Color.FromArgb(241,241,241));
        for(int x=30;x<Width;x+=50)e.Graphics.DrawLine(grid,x,0,x,Height);
        for(int y=30;y<Height;y+=50)e.Graphics.DrawLine(grid,0,y,Width,y);
        using var pen = new Pen(_color,4){StartCap=LineCap.Round,EndCap=LineCap.Round};
        foreach(var line in _lines)e.Graphics.DrawLine(pen,line.A,line.B);
    }
}
