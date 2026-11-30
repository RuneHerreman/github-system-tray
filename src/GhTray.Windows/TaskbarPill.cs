using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GhTray;

/// <summary>
/// The "docked pill": a small per-pixel-alpha window that sits on the taskbar just left of the
/// notification area, showing stacked faces, the active count and a CI dot.
/// It's owned by the taskbar window, which keeps it above the taskbar in z-order.
/// This is an overlay, not an official taskbar slot. If Windows changes the taskbar it may need adjusting.
/// </summary>
public sealed class TaskbarPill : Form
{
    private const int MaxFaces = 4;

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly IntPtr _taskbar;
    private Snapshot? _snapshot;
    private bool _hasError;
    private bool _hover;
    private Size _size;
    private int _taskbarHeight;
    private int _fullscreenTicks;

    /// <summary>Raised with the pill's top-centre point (screen coordinates).</summary>
    public event Action<Point>? Clicked;

    public IntPtr OwnerTaskbar => _taskbar;

    public TaskbarPill()
    {
        _taskbar = FindWindow("Shell_TrayWnd", null);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Cursor = Cursors.Hand;
        _timer.Tick += (_, _) => Reposition();
        Avatars.Loaded += () => { if (!IsDisposed) Render(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x8;
            const int WS_POPUP = unchecked((int)0x80000000);
            var cp = base.CreateParams;
            cp.Style = WS_POPUP;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            if (_taskbar != IntPtr.Zero) cp.Parent = _taskbar; // for a popup window this sets the owner
            return cp;
        }
    }

    public static bool TaskbarAvailable => FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;

    public void Start()
    {
        CreateHandle();
        Reposition();
        _timer.Start();
    }

    /// <summary>
    /// Make the taskbar our owner, so Windows always keeps us above it. WinForms replaces the owner from
    /// CreateParams with its own hidden window for ShowInTaskbar=false forms, so it's set directly here
    /// and re-checked on every tick. Without it the pill is drawn but clicks fall through to the taskbar.
    /// </summary>
    private void EnsureOwnedByTaskbar()
    {
        if (_taskbar == IntPtr.Zero || GetWindow(Handle, 4 /* GW_OWNER */) == _taskbar) return;
        SetWindowLongPtr(Handle, -8 /* GWLP_HWNDPARENT */, _taskbar);
        SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* NOSIZE|NOMOVE|NOACTIVATE */);
    }

    private readonly ToolTip _tip = new() { ShowAlways = true, InitialDelay = 400 }; // ShowAlways: we never get activated

    public void SetData(Snapshot? snapshot, bool hasError)
    {
        _snapshot = snapshot;
        _hasError = hasError;
        _tip.SetToolTip(this, Describe());
        Render();
        Reposition();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Render(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Render(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left) Clicked?.Invoke(new Point(Left + Width / 2, Top));
    }

    // ================================================================ placement

    private void Reposition()
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (_taskbar == IntPtr.Zero || !IsWindow(_taskbar) || !GetWindowRect(_taskbar, out var tb))
        {
            Hide();
            return;
        }

        var screen = Screen.FromHandle(_taskbar).Bounds;
        var horizontal = tb.Right - tb.Left > tb.Bottom - tb.Top;
        var autoHidden = tb.Top >= screen.Bottom - 3 || tb.Bottom <= screen.Top + 3;
        // Two ticks in a row (~2 s), so windows passing through (e.g. while a snip finishes) don't flicker us away.
        _fullscreenTicks = IsFullscreenAppActive(screen) ? _fullscreenTicks + 1 : 0;
        var fullscreen = _fullscreenTicks >= 2;
        if (!horizontal || autoHidden || fullscreen)
        {
            if (Visible) Hide();
            return;
        }

        EnsureOwnedByTaskbar();
        var height = tb.Bottom - tb.Top;
        if (height != _taskbarHeight)
        {
            _taskbarHeight = height; // e.g. after a DPI or taskbar-size change
            Render();
        }
        var notify = FindWindowEx(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        var rightEdge = notify != IntPtr.Zero && GetWindowRect(notify, out var nr) ? nr.Left : tb.Right - Scale(300);
        MeasureTaskbarContent(rightEdge);

        // Only use the free space between the taskbar's own items (Start, app buttons) and the tray.
        var maxWidth = _contentRight is { } cr ? rightEdge - Scale(6) - (cr + Scale(8)) : int.MaxValue;
        if (maxWidth != _maxWidth || _size.IsEmpty)
        {
            _maxWidth = maxWidth;
            Render();
        }
        if (_tooWide)
        {
            if (Visible) Hide(); // a full taskbar: no room even for the count. The tray icon still shows it.
            return;
        }

        var x = rightEdge - _size.Width - Scale(6);
        var y = tb.Top + (height - _size.Height) / 2;

        if (Left != x || Top != y || !Visible)
        {
            Location = new Point(x, y);
            if (!Visible) ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
            Render();
        }
    }

    // Where the taskbar's app buttons end, measured off the UI thread (UI Automation is cross-process).
    private volatile object? _contentRightBox; // boxed int?, written by the background task
    private int? _contentRight => _contentRightBox as int?;
    private bool _measuring;
    private DateTime _lastMeasure = DateTime.MinValue;
    private int _maxWidth = int.MaxValue;
    private bool _tooWide;

    private void MeasureTaskbarContent(int trayLeft)
    {
        if (_measuring || DateTime.Now - _lastMeasure < TimeSpan.FromSeconds(2)) return;
        _measuring = true;
        _lastMeasure = DateTime.Now;
        var taskbar = _taskbar;
        Task.Run(() =>
        {
            var right = TaskbarLayout.ContentRight(taskbar, trayLeft);
            if (right is not null) _contentRightBox = right; // keep the last good value on failure
            _measuring = false;
        });
    }

    private int Scale(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    /// <summary>Hover text that spells out what the faces, the number and the dot mean.</summary>
    private string Describe()
    {
        if (_snapshot is not { } s) return _hasError ? "GhTray: couldn't load. Click for details." : "GhTray: loading…";
        var items = s.ActiveCount;
        var lines = new List<string>
        {
            s.Title,
            $"{items} item{(items == 1 ? "" : "s")} in progress or review · {s.ActivePeople} {(s.ActivePeople == 1 ? "person" : "people")}",
        };
        if (s.Ci is { } ci)
            lines.Add($"{ci.DefaultBranch}: " + ci.MainState switch
            {
                CheckState.Success => "checks passing",
                CheckState.Failure => "checks failing",
                CheckState.Pending => "checks running",
                _ => "no checks",
            });
        if (s.Reviews.Count > 0) lines.Add($"{s.Reviews.Count} review{(s.Reviews.Count == 1 ? "" : "s")} waiting on you");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// True for games, videos and presentations, where the pill shouldn't float on top.
    /// Windows also reports "busy" while a screenshot overlay is up (PrtScn), so for that state we
    /// additionally require a foreground window that covers the whole screen and isn't a capture tool.
    /// </summary>
    private bool IsFullscreenAppActive(Rectangle screen)
    {
        var fg = GetForegroundWindow();
        if (ScreenCapture.IsCaptureWindow(fg) || ScreenCapture.RecentlyActive(TimeSpan.FromSeconds(4))) return false;
        if (SHQueryUserNotificationState(out var qs) != 0) return false;
        if (qs is 3 or 4) return true; // QUNS_RUNNING_D3D_FULL_SCREEN, QUNS_PRESENTATION_MODE
        if (qs != 2) return false;     // QUNS_BUSY
        // the desktop window also covers the whole screen; it's never a full-screen app
        if (fg == IntPtr.Zero || fg == Handle || ScreenCapture.IsShellWindow(fg)) return false;
        return GetWindowRect(fg, out var r)
               && r.Left <= screen.Left && r.Top <= screen.Top && r.Right >= screen.Right && r.Bottom >= screen.Bottom;
    }

    // ================================================================ drawing

    private void Render()
    {
        if (IsDisposed || !IsHandleCreated) return;

        // Styled like a Windows 11 taskbar button: same height (taskbar - 8px), small corner radius,
        // a faint translucent fill that brightens on hover, stacked faces with transparent cut-out rings,
        // a semibold count, and CI as a small coloured icon.
        var light = SystemUsesLightTheme();
        var h = Math.Max(Scale(28), (_taskbarHeight > 0 ? _taskbarHeight : Scale(48)) - 2 * Scale(4));
        var face = Math.Min(Scale(24), h - Scale(8)); // same size as native taskbar icons
        var pad = (h - face) / 2;
        var ring = Math.Max(2, Scale(2));
        var overlap = -Scale(5); // negative = a gap: faces sit side by side, not stacked
        var gap = Scale(7);

        var people = _snapshot?.People ?? [];
        var shown = people.Where(p => !p.IsUnassigned && p.Items.Count > 0).Take(MaxFaces).ToList();
        if (shown.Count == 0) shown = people.Where(p => !p.IsUnassigned).Take(MaxFaces).ToList();
        var count = _snapshot is null ? (_hasError ? "!" : "…") : _snapshot.ActiveCount.ToString();

        using var countFont = new Font("Segoe UI Semibold", Scale(14), FontStyle.Regular, GraphicsUnit.Pixel);
        // The count is drawn as an outline path and centred on its real glyph bounds: centring by the font's
        // line box leaves digits visibly off-centre (Segoe UI has extra space above and below).
        using var countPath = new GraphicsPath();
        countPath.AddString(count, countFont.FontFamily, (int)FontStyle.Regular, countFont.Size, PointF.Empty, StringFormat.GenericTypographic);
        var glyphs = countPath.GetBounds();
        var textWidth = glyphs.Width;
        var ci = Scale(9);
        var left = Scale(10);
        int WidthFor(int faces)
        {
            var fw = faces == 0 ? 0 : face + (faces - 1) * (face - overlap);
            return (int)Math.Ceiling(left + fw + (fw > 0 ? gap : 0) + textWidth + gap + ci + Scale(11));
        }
        // Not enough free space on the taskbar: drop faces from the end, then give up (Reposition hides us).
        while (shown.Count > 0 && WidthFor(shown.Count) > _maxWidth)
            shown.RemoveAt(shown.Count - 1);
        _tooWide = WidthFor(shown.Count) > _maxWidth;
        var facesWidth = shown.Count == 0 ? 0 : face + (shown.Count - 1) * (face - overlap);
        var width = WidthFor(shown.Count);
        _size = new Size(width, h);

        using var bmp = new Bitmap(width, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias; // ClearType can't blend onto a transparent bitmap
            g.Clear(Color.Transparent);

            // Invisible until hovered, like native taskbar buttons. Alpha 1 rather than 0: fully
            // transparent pixels of a layered window don't receive clicks.
            var bg = light
                ? Color.FromArgb(_hover ? 22 : 1, 0, 0, 0)
                : Color.FromArgb(_hover ? 26 : 1, 255, 255, 255);
            using (var path = PillControl.Rounded(new RectangleF(0.5f, 0.5f, width - 1, h - 1), Scale(6)))
            using (var b = new SolidBrush(bg))
                g.FillPath(b, path);

            // Faces side by side, each with its status dot (which punches a transparent ring into the face).
            for (var i = shown.Count - 1; i >= 0; i--)
            {
                var r = new RectangleF(left + i * (face - overlap), pad, face, face);
                Avatars.DrawFace(g, r, shown[i].Login, shown[i].AvatarUrl);

                // status dot, same colours as the flyout (in progress / in review / blocked / idle)
                var d = face * 0.38f;
                var dot = new RectangleF(r.Right - d * 0.8f, r.Bottom - d * 0.8f, d, d);
                g.CompositingMode = CompositingMode.SourceCopy;
                using (var clear = new SolidBrush(Color.Transparent))
                    g.FillEllipse(clear, RectangleF.Inflate(dot, ring * 0.75f, ring * 0.75f));
                g.CompositingMode = CompositingMode.SourceOver;
                using (var b = new SolidBrush(Avatars.StatusColor(shown[i].Status)))
                    g.FillEllipse(b, dot);
            }

            var tx = left + facesWidth + (facesWidth > 0 ? gap : 0);
            using (var fg = new SolidBrush(light ? Color.FromArgb(28, 28, 28) : Color.FromArgb(240, 240, 240)))
            using (var m = new Matrix())
            {
                m.Translate(tx - glyphs.X, (h - glyphs.Height) / 2f - glyphs.Y);
                countPath.Transform(m);
                g.FillPath(fg, countPath);
            }

            // CI on the default branch: green passing, red failing, amber running, grey no checks / can't load
            var state = _snapshot?.Ci?.MainState ?? CheckState.None;
            using (var b = new SolidBrush(_hasError ? Color.FromArgb(210, 153, 34) : Avatars.CheckColor(state)))
                g.FillEllipse(b, tx + textWidth + gap, (h - ci) / 2f, ci, ci);
        }

        Size = _size;
        Push(bmp);
    }

    private void Push(Bitmap bmp)
    {
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(memDc, hBitmap);
        try
        {
            var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new POINT();
            var dst = new POINT { x = Left, y = Top };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
        }
        catch
        {
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tip.Dispose();
        }
        base.Dispose(disposing);
    }

    // ================================================================ interop

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr h, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref POINT pptDst, ref SIZE psize, IntPtr src, ref POINT pptSrc, int key, ref BLENDFUNCTION blend, int flags);
}
