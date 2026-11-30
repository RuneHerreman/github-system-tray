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

    public void SetData(Snapshot? snapshot, bool hasError)
    {
        _snapshot = snapshot;
        _hasError = hasError;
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
        var fullscreen = SHQueryUserNotificationState(out var qs) == 0 && qs is 2 or 3 or 4; // busy / D3D fullscreen / presentation
        if (!horizontal || autoHidden || fullscreen)
        {
            if (Visible) Hide();
            return;
        }

        if (_size.IsEmpty) Render();
        var height = tb.Bottom - tb.Top;
        var notify = FindWindowEx(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        var rightEdge = notify != IntPtr.Zero && GetWindowRect(notify, out var nr) ? nr.Left : tb.Right - Scale(300);
        var x = rightEdge - _size.Width - Scale(6);
        var y = tb.Top + (height - _size.Height) / 2;

        if (Left != x || Top != y || !Visible)
        {
            Location = new Point(x, y);
            if (!Visible) ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
            Render();
        }
    }

    private int Scale(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    // ================================================================ drawing

    private void Render()
    {
        if (IsDisposed || !IsHandleCreated) return;

        var light = SystemUsesLightTheme();
        var h = Scale(30);
        var pad = Scale(4);
        var face = h - 2 * pad;
        var overlap = (int)(face * 0.32);

        var people = _snapshot?.People ?? [];
        var shown = people.Where(p => !p.IsUnassigned && p.Items.Count > 0).Take(MaxFaces).ToList();
        if (shown.Count == 0) shown = people.Where(p => !p.IsUnassigned).Take(MaxFaces).ToList();
        var count = _snapshot is null ? (_hasError ? "!" : "…") : _snapshot.ActiveCount.ToString();

        using var font = new Font("Segoe UI", h * 0.42f, FontStyle.Regular, GraphicsUnit.Pixel);
        var textWidth = (int)Math.Ceiling(TextRenderer.MeasureText(count, font, Size.Empty, TextFormatFlags.NoPadding).Width * 1.05);
        var dot = Scale(8);
        var facesWidth = shown.Count == 0 ? 0 : face + (shown.Count - 1) * (face - overlap);
        var width = pad + facesWidth + (facesWidth > 0 ? Scale(8) : Scale(6)) + textWidth + Scale(8) + dot + Scale(10);
        _size = new Size(width, h);

        using var bmp = new Bitmap(width, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            var bg = light
                ? Color.FromArgb(_hover ? 250 : 225, _hover ? 255 : 250, _hover ? 255 : 250, _hover ? 255 : 250)
                : Color.FromArgb(_hover ? 250 : 230, _hover ? 58 : 45, _hover ? 58 : 45, _hover ? 58 : 45);
            using (var path = PillControl.Rounded(new RectangleF(0, 0, width - 1, h - 1), (h - 1) / 2f))
            using (var b = new SolidBrush(bg))
                g.FillPath(b, path);

            // faces, drawn right-to-left so the first one sits on top
            for (var i = shown.Count - 1; i >= 0; i--)
            {
                var fx = pad + i * (face - overlap);
                var ring = Scale(2);
                using (var b = new SolidBrush(bg)) g.FillEllipse(b, fx - ring / 2f, pad - ring / 2f, face + ring, face + ring);
                Avatars.DrawFace(g, new RectangleF(fx + ring / 2f, pad + ring / 2f, face - ring, face - ring), shown[i].Login, shown[i].AvatarUrl);
            }

            var tx = pad + facesWidth + (facesWidth > 0 ? Scale(8) : Scale(6));
            using (var fg = new SolidBrush(light ? Color.FromArgb(25, 25, 25) : Color.FromArgb(235, 235, 235)))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                g.DrawString(count, font, fg, new RectangleF(tx, 0, textWidth + Scale(4), h), sf);

            var ciColor = _hasError ? Color.FromArgb(248, 81, 73) : Avatars.CheckColor(_snapshot?.Ci?.MainState ?? CheckState.None);
            using (var b = new SolidBrush(ciColor))
                g.FillEllipse(b, tx + textWidth + Scale(8), (h - dot) / 2f, dot, dot);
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
        if (disposing) _timer.Dispose();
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
