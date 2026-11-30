using System.Drawing.Drawing2D;

namespace GhTray;

/// <summary>Row of round faces with status dots. Hovering or clicking a face selects it.</summary>
public sealed class AvatarStrip : Control
{
    private IReadOnlyList<Person> _people = [];
    private int _selected;
    private readonly ToolTip _tip = new() { InitialDelay = 400 };
    private int _tipIndex = -1;

    public event Action<int>? SelectionChanged;
    public event Action<int>? FaceClicked;

    public int FaceSize { get; set; } = 38;
    public int Gap { get; set; } = 10;

    public AvatarStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    public void SetPeople(IReadOnlyList<Person> people, int selected)
    {
        _people = people;
        _selected = selected;
        Height = PreferredHeightFor(Width);
        Invalidate();
    }

    public int Selected
    {
        get => _selected;
        set { if (_selected != value) { _selected = value; Invalidate(); } }
    }

    private int PerRow(int width) => Math.Max(1, (width + Gap) / (FaceSize + Gap));

    public int PreferredHeightFor(int width)
    {
        if (_people.Count == 0) return 0;
        var rows = (_people.Count + PerRow(width) - 1) / PerRow(width);
        return rows * (FaceSize + Gap) - Gap + 6;
    }

    private Rectangle FaceRect(int i)
    {
        var per = PerRow(Width);
        return new Rectangle(3 + i % per * (FaceSize + Gap), 3 + i / per * (FaceSize + Gap), FaceSize, FaceSize);
    }

    private int HitTest(Point p)
    {
        for (var i = 0; i < _people.Count; i++)
            if (FaceRect(i).Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var i = HitTest(e.Location);
        if (i >= 0 && i != _selected)
        {
            _selected = i;
            Invalidate();
            SelectionChanged?.Invoke(i);
        }
        if (i != _tipIndex)
        {
            _tipIndex = i;
            _tip.SetToolTip(this, i >= 0 ? _people[i].Login : "");
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var i = HitTest(e.Location);
        if (i >= 0) FaceClicked?.Invoke(i);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var ring = Math.Max(2f, FaceSize / 18f);

        for (var i = 0; i < _people.Count; i++)
        {
            var p = _people[i];
            var r = FaceRect(i);
            Avatars.DrawFace(g, new RectangleF(r.X + ring, r.Y + ring, r.Width - 2 * ring, r.Height - 2 * ring), p.Login, p.AvatarUrl, p.IsUnassigned);

            if (i == _selected)
                using (var pen = new Pen(Color.FromArgb(106, 169, 255), ring))
                    g.DrawEllipse(pen, r.X + ring / 2, r.Y + ring / 2, r.Width - ring, r.Height - ring);

            if (p.IsUnassigned) continue;
            var d = FaceSize * 0.34f;
            var dot = new RectangleF(r.Right - d, r.Bottom - d, d, d);
            using (var b = new SolidBrush(BackColor)) g.FillEllipse(b, RectangleF.Inflate(dot, ring * 0.8f, ring * 0.8f));
            using (var b = new SolidBrush(Avatars.StatusColor(p.Status))) g.FillEllipse(b, dot);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>One line: optional coloured dot, ellipsised text, optional right-aligned text, optional link.</summary>
public sealed class RowControl : Control
{
    private bool _hover;

    public Color? Dot { get; set; }
    public Color TextColor { get; set; }
    public string RightText { get; set; } = "";
    public Color RightColor { get; set; }
    public string? Url { get; set; }
    public bool Bold { get; set; }

    public RowControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); if (Url is not null) { _hover = true; Cursor = Cursors.Hand; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnMouseClick(MouseEventArgs e) { base.OnMouseClick(e); if (e.Button == MouseButtons.Left) Shell.Open(Url); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        var x = 0;
        if (Dot is { } dc)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var d = Font.Height * 0.55f;
            using var b = new SolidBrush(dc);
            g.FillEllipse(b, 1, (Height - d) / 2f, d, d);
            x = (int)(d + Font.Height * 0.55f);
        }

        var rightWidth = 0;
        if (RightText.Length > 0)
        {
            rightWidth = TextRenderer.MeasureText(g, RightText, Font).Width;
            TextRenderer.DrawText(g, RightText, Font, new Rectangle(Width - rightWidth, 0, rightWidth, Height), RightColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
            rightWidth += 8;
        }

        var style = Font.Style | (Bold ? FontStyle.Bold : 0) | (_hover && Url is not null ? FontStyle.Underline : 0);
        using var font = style != Font.Style ? new Font(Font, style) : null;
        var flags = Wrap
            ? TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl
            : TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        var top = Wrap ? 2 : 0;
        TextRenderer.DrawText(g, Text, font ?? Font, new Rectangle(x, top, Math.Max(0, Width - x - rightWidth), Height - top), TextColor, flags);
    }

    /// <summary>Wrap onto as many lines as the height allows (last one ellipsised) instead of one line.</summary>
    public bool Wrap { get; set; }
}

/// <summary>Small rounded badge, e.g. "In progress · 2d".</summary>
public sealed class PillControl : Control
{
    public Color Fill { get; set; }

    public PillControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    public Size Measure()
    {
        var s = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding);
        return new Size(s.Width + Font.Height, s.Height + Font.Height / 3);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        // Corners take the colour of whatever the pill sits on (set BackColor to it). Using the parent
        // control's colour here gave a dark ring when the pill sat on the hover card.
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Rounded(new RectangleF(0, 0, Width - 1, Height - 1), (Height - 1) / 2f))
        using (var b = new SolidBrush(Fill))
            g.FillPath(b, path);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// <summary>Panel with rounded corners painted in <see cref="Fill"/>.</summary>
public sealed class CardPanel : Panel
{
    public Color Fill { get; set; }
    public int Radius { get; set; } = 8;

    public CardPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = PillControl.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), Radius);
        using var b = new SolidBrush(Fill);
        g.FillPath(b, path);
    }
}

public static class Shell
{
    public static void Open(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // no default browser registered
        }
    }
}
