using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace AiDesktopSeat;

/// <summary>
/// 贴合在画中画 RDP 画面正上方的每像素透明、完全鼠标穿透的分层浮窗。
/// 仅在主控端绘制，绝不污染子桌面内部画面和 AI 截图，同时实时显示 AI 光标位置、点击波纹与拖拽轨迹。
/// </summary>
internal sealed class CursorOverlayForm : Form
{
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int ULW_ALPHA = 0x02;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private sealed class ClickRipple
    {
        public int RemoteX;
        public int RemoteY;
        public DateTime CreatedUtc;
        public Color Color;
        public bool IsDouble;
    }

    private sealed class DragTrail
    {
        public int X1, Y1, X2, Y2;
        public DateTime CreatedUtc;
    }

    private readonly List<ClickRipple> _ripples = new();
    private DragTrail? _lastDrag;
    private int _remoteX = -1;
    private int _remoteY = -1;
    private int _remoteWidth = 1280;
    private int _remoteHeight = 800;
    private bool _hasCursor;
    private bool _overlayEnabled = true;
    private Rectangle _targetScreenRect;
    private readonly System.Windows.Forms.Timer _animTimer;

    internal CursorOverlayForm(Form owner)
    {
        Owner = owner;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Enabled = false;

        _animTimer = new System.Windows.Forms.Timer { Interval = 33 }; // ~30fps 用于平滑播放点击波纹与淡出
        _animTimer.Tick += (_, _) =>
        {
            if (!_overlayEnabled || !Visible) return;
            var now = DateTime.UtcNow;
            bool hadEffects = _ripples.Count > 0 || _lastDrag != null;
            _ripples.RemoveAll(r => (now - r.CreatedUtc).TotalMilliseconds > 520);
            if (_lastDrag != null && (now - _lastDrag.CreatedUtc).TotalMilliseconds > 850)
                _lastDrag = null;
            if (hadEffects) Redraw();
        };
        _animTimer.Start();

        FormClosed += (_, _) => _animTimer.Dispose();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    internal bool OverlayEnabled
    {
        get => _overlayEnabled;
        set
        {
            _overlayEnabled = value;
            if (!_overlayEnabled)
            {
                if (Visible) Hide();
            }
            else if (_targetScreenRect.Width > 10 && _targetScreenRect.Height > 10)
            {
                if (!Visible) Show();
                Redraw();
            }
        }
    }

    internal void SyncBounds(Rectangle screenRect, bool hostVisible)
    {
        if (IsDisposed) return;
        _targetScreenRect = screenRect;
        if (!hostVisible || !_overlayEnabled || screenRect.Width < 10 || screenRect.Height < 10)
        {
            if (Visible) Hide();
            return;
        }
        if (!Visible) Show();
        Redraw();
    }

    internal void UpdateCursor(int remoteX, int remoteY, int remoteWidth, int remoteHeight)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateCursor(remoteX, remoteY, remoteWidth, remoteHeight));
            return;
        }
        bool changed = !_hasCursor || _remoteX != remoteX || _remoteY != remoteY ||
                       _remoteWidth != remoteWidth || _remoteHeight != remoteHeight;
        _remoteX = remoteX;
        _remoteY = remoteY;
        _remoteWidth = Math.Max(1, remoteWidth);
        _remoteHeight = Math.Max(1, remoteHeight);
        _hasCursor = true;
        if (changed && Visible && _overlayEnabled)
        {
            Redraw();
        }
    }

    internal void TriggerClickEffect(int remoteX, int remoteY, string button, string action)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => TriggerClickEffect(remoteX, remoteY, button, action));
            return;
        }
        _remoteX = remoteX;
        _remoteY = remoteY;
        _hasCursor = true;
        Color c = button.Equals("right", StringComparison.OrdinalIgnoreCase)
            ? Color.FromArgb(255, 145, 30)
            : Color.FromArgb(0, 210, 255);
        _ripples.Add(new ClickRipple
        {
            RemoteX = remoteX,
            RemoteY = remoteY,
            CreatedUtc = DateTime.UtcNow,
            Color = c,
            IsDouble = action.Equals("double", StringComparison.OrdinalIgnoreCase)
        });
        if (Visible && _overlayEnabled) Redraw();
    }

    internal void TriggerDragEffect(int x1, int y1, int x2, int y2)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => TriggerDragEffect(x1, y1, x2, y2));
            return;
        }
        _lastDrag = new DragTrail { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, CreatedUtc = DateTime.UtcNow };
        _remoteX = x2;
        _remoteY = y2;
        _hasCursor = true;
        if (Visible && _overlayEnabled) Redraw();
    }

    private PointF MapPoint(int rx, int ry, int w, int h)
    {
        float sx = (float)(rx * (double)w / Math.Max(1, _remoteWidth));
        float sy = (float)(ry * (double)h / Math.Max(1, _remoteHeight));
        return new PointF(Math.Clamp(sx, 0, w - 1), Math.Clamp(sy, 0, h - 1));
    }

    private void Redraw()
    {
        if (IsDisposed || !IsHandleCreated || !Visible) return;
        int w = _targetScreenRect.Width;
        int h = _targetScreenRect.Height;
        if (w <= 0 || h <= 0) return;

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            var now = DateTime.UtcNow;

            // 1. 拖拽轨迹线（淡出）
            if (_lastDrag != null)
            {
                double t = Math.Clamp((now - _lastDrag.CreatedUtc).TotalMilliseconds / 850.0, 0, 1);
                int alpha = (int)((1.0 - t) * 210);
                if (alpha > 5)
                {
                    var p1 = MapPoint(_lastDrag.X1, _lastDrag.Y1, w, h);
                    var p2 = MapPoint(_lastDrag.X2, _lastDrag.Y2, w, h);
                    using var pen = new Pen(Color.FromArgb(alpha, 0, 210, 255), 3f)
                    {
                        DashStyle = DashStyle.Dash,
                        StartCap = LineCap.Round,
                        EndCap = LineCap.ArrowAnchor
                    };
                    g.DrawLine(pen, p1, p2);
                }
            }

            // 2. 点击脉冲波纹
            foreach (var r in _ripples)
            {
                double t = Math.Clamp((now - r.CreatedUtc).TotalMilliseconds / 520.0, 0, 1);
                var pt = MapPoint(r.RemoteX, r.RemoteY, w, h);
                float radius = (float)(8 + t * 28);
                int alpha = (int)((1.0 - t) * 230);
                if (alpha > 5)
                {
                    using var pen = new Pen(Color.FromArgb(alpha, r.Color), 2.6f);
                    g.DrawEllipse(pen, pt.X - radius, pt.Y - radius, radius * 2, radius * 2);
                    if (r.IsDouble && t > 0.15)
                    {
                        float r2 = (float)(4 + (t - 0.15) * 22);
                        using var pen2 = new Pen(Color.FromArgb(alpha / 2, r.Color), 2f);
                        g.DrawEllipse(pen2, pt.X - r2, pt.Y - r2, r2 * 2, r2 * 2);
                    }
                }
            }

            // 3. 高辨识度 AI 虚拟光标箭头 + 淡淡光环 + 小坐标标签
            if (_hasCursor)
            {
                var pt = MapPoint(_remoteX, _remoteY, w, h);

                // 淡淡光标外圈，一眼定位
                using (var haloBrush = new SolidBrush(Color.FromArgb(55, 0, 200, 255)))
                {
                    g.FillEllipse(haloBrush, pt.X - 11, pt.Y - 11, 22, 22);
                }

                // 经典指针箭头（尖端精确对齐 pt）
                PointF[] arrow =
                [
                    new(pt.X, pt.Y),
                    new(pt.X, pt.Y + 21),
                    new(pt.X + 5.2f, pt.Y + 16.2f),
                    new(pt.X + 9.2f, pt.Y + 24.5f),
                    new(pt.X + 12.2f, pt.Y + 23.0f),
                    new(pt.X + 8.2f, pt.Y + 14.8f),
                    new(pt.X + 14.8f, pt.Y + 14.8f)
                ];

                // 轻微投影
                var shadow = arrow.Select(p => new PointF(p.X + 1.5f, p.Y + 1.5f)).ToArray();
                using (var shadowBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                {
                    g.FillPolygon(shadowBrush, shadow);
                }

                using (var fillBrush = new SolidBrush(Color.FromArgb(245, 0, 205, 255)))
                using (var borderPen = new Pen(Color.FromArgb(255, 255, 255, 255), 1.8f) { LineJoin = LineJoin.Round })
                {
                    g.FillPolygon(fillBrush, arrow);
                    g.DrawPolygon(borderPen, arrow);
                }
            }
        }

        // 提交 32 位 ARGB 分层位图到屏幕
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var size = new SIZE { cx = w, cy = h };
            var srcPt = new POINT { x = 0, y = 0 };
            var dstPt = new POINT { x = _targetScreenRect.Left, y = _targetScreenRect.Top };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };
            UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
