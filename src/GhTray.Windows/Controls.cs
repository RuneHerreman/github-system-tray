using System.Drawing.Drawing2D;

namespace GhTray;

/// <summary>Sizes and fonts shared by the flyout's controls, already scaled for the current DPI.</summary>
public sealed class Metrics(Func<int, int> s, Font body)
{
    public Func<int, int> S { get; } = s;
    public Font Body { get; } = body;
    public Font Small { get; } = new(body.FontFamily, 8.25f);
    public Font Strong { get; } = new("Segoe UI Semibold", 9f);
    public Font Title { get; } = new("Segoe UI Semibold", 11f);
    public Font Glyph { get; } = new(Glyphs.Family, 10.5f);
    public Font SmallGlyph { get; } = new(Glyphs.Family, 7.5f);

    /// <summary>The hover fill reaches this far past the text column on both sides.</summary>
    public int Bleed => S(6);
    public int Lead => S(26);
    public int Gap => S(10);
}

/// <summary>Base for custom-painted rows: hover tracking, theme, rounded fills.</summary>
public abstract class PaintedControl : Control
{
    protected bool Hover;

    protected PaintedControl(Metrics m, Theme theme)
    {
        M = m;
        Theme = theme;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false); // the form handles the keyboard
        BackColor = theme.Back;
    }

    public Metrics M { get; }
    public Theme Theme { get; }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hover = false; Cursor = Cursors.Default; Invalidate(); }

    protected static void FillRounded(Graphics g, Rectangle r, int radius, Color c)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Rounded(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }

    protected static void DrawText(Graphics g, string text, Font f, Rectangle r, Color c, TextFormatFlags extra = 0) =>
        TextRenderer.DrawText(g, text, f, r, c,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | extra);

    protected static int Measure(Graphics g, string text, Font f) =>
        text.Length == 0 ? 0 : TextRenderer.MeasureText(g, text, f, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;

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

/// <summary>
/// One row of the flyout, laid out on three columns:
///   [lead: avatar or glyph] [line 1 / line 2 (+N more ˅)] [status: dot or glyph + text]
/// The whole row opens <see cref="Url"/>; "+N more" toggles the person's other items instead.
/// </summary>
public sealed class ItemRow(Metrics m, Theme theme) : PaintedControl(m, theme)
{
    // lead column
    public string? AvatarLogin { get; set; }
    public string? AvatarUrl { get; set; }
    public bool Unassigned { get; set; }
    public char? Glyph { get; set; }
    public Color GlyphColor { get; set; }
    public bool Child { get; set; } // nested item: a small status dot instead of the lead column

    // text column
    public string Line1 { get; set; } = "";
    public string? Bold { get; set; }   // bold prefix on one-line rows: "Lena  Tree diff for status"
    public string? Line2 { get; set; }
    public Color? Line1Color { get; set; }
    public string? Expander { get; set; }
    public bool Expanded { get; set; }
    public event Action? ExpandClicked;

    // status column
    public string Status { get; set; } = "";
    public Color? StatusColor { get; set; }
    public Color? StatusDot { get; set; }
    public char? StatusGlyph { get; set; }

    public string? Url { get; set; }
    public Color? Tint { get; set; }
    public bool KeyFocus { get; set; }

    private Rectangle _titleRect;
    private bool _overTitle;

    /// <summary>On a row that expands, only the title opens <see cref="Url"/>; the rest of the row toggles the list.</summary>
    private bool OpensAt(Point p) => Expander is null || Url is not null && _titleRect.Contains(p);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = Url is not null || Expander is not null ? Cursors.Hand : Cursors.Default;
        var over = Expander is not null && Url is not null && _titleRect.Contains(e.Location);
        if (over != _overTitle) { _overTitle = over; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { _overTitle = false; base.OnMouseLeave(e); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        if (OpensAt(e.Location)) Shell.Open(Url);
        else ExpandClicked?.Invoke();
    }

    /// <summary>Keyboard Enter: open the row, or expand it when it has nothing to open.</summary>
    public void Activate()
    {
        if (Url is null && Expander is not null) ExpandClicked?.Invoke();
        else Shell.Open(Url);
    }

    public bool CanExpand => Expander is not null;
    public void Toggle() => ExpandClicked?.Invoke();

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var S = M.S;
        g.Clear(Theme.Back);
        var fill = Tint ?? (Hover && (Url is not null || Expander is not null) ? Theme.Hover : (Color?)null);
        if (fill is { } f) FillRounded(g, new Rectangle(0, 0, Width - 1, Height - 1), S(4), f);
        if (KeyFocus)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Theme.Focus, S(2));
            using var path = Rounded(new RectangleF(S(1), S(1), Width - S(2) - 1, Height - S(2) - 1), S(4));
            g.DrawPath(pen, path);
        }

        var x0 = M.Bleed;
        var right = Width - M.Bleed;
        var textX = x0 + M.Lead + M.Gap;

        // lead
        var lead = new Rectangle(x0, (Height - M.Lead) / 2, M.Lead, M.Lead);
        if (Child)
        {
            var d = S(8);
            using var b = new SolidBrush(GlyphColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(b, textX, (Height - d) / 2f, d, d);
            textX += d + S(8);
        }
        else if (AvatarLogin is not null)
        {
            var size = Line2 is null ? S(20) : M.Lead;
            Avatars.DrawFace(g, new RectangleF(lead.X + (M.Lead - size) / 2f, (Height - size) / 2f, size, size), AvatarLogin, AvatarUrl, Unassigned);
        }
        else if (Glyph is { } gl)
        {
            DrawText(g, gl.ToString(), M.Glyph, lead, GlyphColor, TextFormatFlags.HorizontalCenter);
        }

        // status (right-aligned)
        if (Status.Length > 0 || StatusDot is not null || StatusGlyph is not null)
        {
            var color = StatusColor ?? Theme.Muted;
            var w = Measure(g, Status, M.Small);
            DrawText(g, Status, M.Small, new Rectangle(right - w, 0, w, Height), color);
            var mark = right - w - (Status.Length > 0 ? S(6) : 0);
            if (StatusDot is { } dot)
            {
                var d = S(8);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var b = new SolidBrush(dot);
                g.FillEllipse(b, mark - d, (Height - d) / 2f, d, d);
                mark -= d;
            }
            else if (StatusGlyph is { } sg)
            {
                var gw = Measure(g, sg.ToString(), M.SmallGlyph);
                DrawText(g, sg.ToString(), M.SmallGlyph, new Rectangle(mark - gw, 0, gw, Height), color);
                mark -= gw;
            }
            right = mark - S(10);
        }

        // text
        var avail = Math.Max(0, right - textX);
        var l1Color = Line1Color ?? Theme.Fore;
        var l1Font = Child ? M.Small : M.Body;
        if (Line2 is null)
        {
            var x = textX;
            if (Bold is not null)
            {
                var bw = Math.Min(Measure(g, Bold, M.Strong), avail);
                DrawText(g, Bold, M.Strong, new Rectangle(x, 0, bw, Height), l1Color);
                x += bw + S(6);
            }
            var expW = ExpanderWidth(g);
            var w = Math.Max(0, Math.Min(Measure(g, Line1, l1Font) + 1, textX + avail - x - expW));
            DrawTitle(g, Line1, l1Font, new Rectangle(x, 0, w, Height), l1Color);
            DrawExpander(g, x + w + S(6), 0, Height);
            return;
        }

        var h1 = M.Body.Height;
        var h2 = M.Small.Height;
        var top = (Height - h1 - h2 - S(2)) / 2;
        DrawTitle(g, Line1, M.Body, new Rectangle(textX, top, Math.Min(avail, Measure(g, Line1, M.Body) + 1), h1), l1Color);
        var y2 = top + h1 + S(2);
        var ew = ExpanderWidth(g);
        var lw = Math.Max(0, Math.Min(Measure(g, Line2, M.Small) + 1, avail - ew));
        DrawText(g, Line2, M.Small, new Rectangle(textX, y2, lw, h2), Theme.Muted);
        DrawExpander(g, textX + lw + (Line2.Length > 0 ? S(4) : 0), y2, h2);
    }

    private void DrawTitle(Graphics g, string text, Font font, Rectangle r, Color color)
    {
        _titleRect = Rectangle.Inflate(r, 0, M.S(2));
        if (!_overTitle) { DrawText(g, text, font, r, color); return; }
        using var u = new Font(font, FontStyle.Underline);
        DrawText(g, text, u, r, color);
    }

    private int ExpanderWidth(Graphics g) =>
        Expander is null ? 0 : Measure(g, Expander, M.Small) + M.S(14) + M.S(6);

    private void DrawExpander(Graphics g, int x, int y, int h)
    {
        if (Expander is null) return;
        var tw = Measure(g, Expander, M.Small);
        DrawText(g, Expander, M.Small, new Rectangle(x, y, tw, h), Theme.Muted);
        var chev = (Expanded ? Glyphs.ChevronUp : Glyphs.ChevronDown).ToString();
        DrawText(g, chev, M.SmallGlyph, new Rectangle(x + tw + M.S(4), y, M.S(12), h), Theme.Muted);
    }
}

/// <summary>Section label on the left; optionally a commit strip and a link on the right.</summary>
public sealed class SectionHeader(Metrics m, Theme theme) : PaintedControl(m, theme)
{
    public IReadOnlyList<CheckState>? Strip { get; set; }
    public string? LinkText { get; set; }
    public string? LinkUrl { get; set; }
    private Rectangle _link;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var over = _link.Contains(e.Location);
        Cursor = over ? Cursors.Hand : Cursors.Default;
        if (over != Hover) { Hover = over; Invalidate(); }
    }

    protected override void OnMouseEnter(EventArgs e) { } // hover is tracked over the link only
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && _link.Contains(e.Location)) Shell.Open(LinkUrl);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var S = M.S;
        g.Clear(Theme.Back);
        DrawText(g, Text, M.Small, new Rectangle(0, 0, Width / 2, Height), Theme.Muted);
        var right = Width;
        if (LinkText is not null)
        {
            using var f = Hover ? new Font(M.Small, FontStyle.Underline) : null;
            var w = Measure(g, LinkText, M.Small);
            _link = new Rectangle(right - w, 0, w, Height);
            DrawText(g, LinkText, f ?? M.Small, _link, Theme.Link);
            right -= w + S(10);
        }
        if (Strip is { Count: > 0 } strip)
        {
            int bw = S(5), gap = S(2), bh = S(10);
            var x = right - strip.Count * (bw + gap) + gap;
            foreach (var st in strip)
            {
                using var b = new SolidBrush(st == CheckState.None ? Theme.Skeleton : Theme.Check(st));
                g.FillRectangle(b, x, (Height - bh) / 2, bw, bh);
                x += bw + gap;
            }
        }
    }
}

/// <summary>Icon button (glyph only), or a text button with a glyph before or after the text.</summary>
public sealed class GlyphButton(Metrics m, Theme theme) : PaintedControl(m, theme)
{
    public char Glyph { get; set; }
    public Color GlyphColor { get; set; }
    public Color TextColor { get; set; }
    public bool GlyphAfter { get; set; }
    public bool Filled { get; set; } // call to action: accent fill

    public Size Preferred()
    {
        using var g = CreateGraphics();
        var S = M.S;
        if (Text.Length == 0) return new Size(S(28), S(28));
        if (Filled) return new Size(Measure(g, Text, M.Strong) + S(28), S(30));
        return new Size(Measure(g, Text, M.Small) + Measure(g, Glyph.ToString(), M.SmallGlyph) + S(6) + S(12), S(22));
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Cursor = Cursors.Hand; }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var S = M.S;
        g.Clear(Theme.Back);
        if (Filled)
        {
            FillRounded(g, new Rectangle(0, 0, Width - 1, Height - 1), S(4), Hover ? ControlPaint.Light(Theme.Link, 0.1f) : Theme.Link);
            DrawText(g, Text, M.Strong, ClientRectangle, Theme.IsDark ? Color.Black : Color.White, TextFormatFlags.HorizontalCenter);
            return;
        }
        if (Hover) FillRounded(g, new Rectangle(0, 0, Width - 1, Height - 1), S(4), Theme.Hover);
        if (Text.Length == 0)
        {
            DrawText(g, Glyph.ToString(), M.Glyph, ClientRectangle, GlyphColor, TextFormatFlags.HorizontalCenter);
            return;
        }
        var gs = Glyph.ToString();
        var gw = Measure(g, gs, M.SmallGlyph);
        var tw = Measure(g, Text, M.Small);
        var x = S(6);
        if (GlyphAfter)
        {
            DrawText(g, Text, M.Small, new Rectangle(x, 0, tw, Height), TextColor);
            DrawText(g, gs, M.SmallGlyph, new Rectangle(x + tw + S(5), 0, gw + 1, Height), GlyphColor);
        }
        else
        {
            DrawText(g, gs, M.SmallGlyph, new Rectangle(x, 0, gw + 1, Height), GlyphColor);
            DrawText(g, Text, M.Small, new Rectangle(x + gw + S(6), 0, tw + 1, Height), TextColor);
        }
    }
}

/// <summary>A line of small text pieces; pieces with a URL are links ("owner · Board").</summary>
public sealed class LinkLine(Metrics m, Theme theme) : PaintedControl(m, theme)
{
    public List<(string Text, string? Url)> Pieces { get; } = [];
    public Font? TextFont { get; set; }     // default: the small font
    public Color? PlainColor { get; set; }  // colour of pieces without a link; default: muted
    private readonly List<(Rectangle Rect, string Url)> _hits = [];
    private string? _hot;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hot = _hits.FirstOrDefault(h => h.Rect.Contains(e.Location)).Url;
        Cursor = hot is null ? Cursors.Default : Cursors.Hand;
        if (hot != _hot) { _hot = hot; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = null; Invalidate(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left) Shell.Open(_hits.FirstOrDefault(h => h.Rect.Contains(e.Location)).Url);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Back);
        _hits.Clear();
        var x = 0;
        for (var i = 0; i < Pieces.Count; i++)
        {
            if (i > 0)
            {
                var sep = " · ";
                var sw = Measure(g, sep, M.Small);
                DrawText(g, sep, M.Small, new Rectangle(x, 0, sw, Height), Theme.Muted);
                x += sw;
            }
            var (text, url) = Pieces[i];
            var font = TextFont ?? M.Small;
            var w = Math.Min(Measure(g, text, font) + 1, Math.Max(0, Width - x));
            var r = new Rectangle(x, 0, w, Height);
            using var u = url is not null && url == _hot ? new Font(font, FontStyle.Underline) : null;
            DrawText(g, text, u ?? font, r, url is null ? PlainColor ?? Theme.Muted : Theme.Link);
            if (url is not null) _hits.Add((r, url));
            x += w;
        }
    }
}

/// <summary>Grey placeholder in the shape of a two-line row, shown before the first data arrives.</summary>
public sealed class SkeletonRow(Metrics m, Theme theme, float line1, float line2) : PaintedControl(m, theme)
{
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var S = M.S;
        g.Clear(Theme.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var b = new SolidBrush(Theme.Skeleton);
        g.FillEllipse(b, M.Bleed, (Height - M.Lead) / 2, M.Lead, M.Lead);
        var x = M.Bleed + M.Lead + M.Gap;
        var w = Width - x - M.Bleed;
        FillRounded(g, new Rectangle(x, Height / 2 - S(10), (int)(w * line1), S(9)), S(3), Theme.Skeleton);
        FillRounded(g, new Rectangle(x, Height / 2 + S(3), (int)(w * line2), S(7)), S(3), Theme.Skeleton);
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
