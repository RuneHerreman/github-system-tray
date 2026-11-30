using System.Drawing.Drawing2D;

namespace GhTray;

public enum TrayIconState { Loading, Error, Success, Failure, Pending, None }

/// <summary>
/// The tray icon: the pipeline status of the default branch, in GitHub's colours.
/// ✓ passing (green), ✕ failing (red), ⋯ running (amber), – no checks (grey), ! can't load (grey), ring = loading.
/// Symbols are drawn as strokes, not text, so they stay sharp at 16 px.
/// </summary>
public static class TrayIcon
{
    private static readonly Color Green = Color.FromArgb(31, 136, 61);
    private static readonly Color Red = Color.FromArgb(207, 34, 46);
    private static readonly Color Amber = Color.FromArgb(191, 135, 0);
    private static readonly Color Grey = Color.FromArgb(110, 118, 129);

    public static Bitmap Draw(TrayIconState state, int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = size;
        var circle = new RectangleF(0.5f, 0.5f, s - 1f, s - 1f);
        var stroke = Math.Max(1.6f, s / 8f);
        PointF P(float x, float y) => new(x * s, y * s);

        if (state == TrayIconState.Loading)
        {
            using var ring = new Pen(Grey, stroke);
            var inset = stroke / 2 + 0.5f;
            g.DrawEllipse(ring, inset, inset, s - 2 * inset, s - 2 * inset);
            return bmp;
        }

        var fill = state switch
        {
            TrayIconState.Success => Green,
            TrayIconState.Failure => Red,
            TrayIconState.Pending => Amber,
            _ => Grey,
        };
        using (var b = new SolidBrush(fill)) g.FillEllipse(b, circle);

        using var pen = new Pen(Color.White, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var white = new SolidBrush(Color.White);
        void Dot(float x, float y, float r) => g.FillEllipse(white, x * s - r * s, y * s - r * s, 2 * r * s, 2 * r * s);

        switch (state)
        {
            case TrayIconState.Success:
                g.DrawLines(pen, [P(0.28f, 0.52f), P(0.44f, 0.68f), P(0.73f, 0.36f)]);
                break;
            case TrayIconState.Failure:
                g.DrawLine(pen, P(0.34f, 0.34f), P(0.66f, 0.66f));
                g.DrawLine(pen, P(0.66f, 0.34f), P(0.34f, 0.66f));
                break;
            case TrayIconState.Pending:
                Dot(0.28f, 0.5f, 0.075f);
                Dot(0.5f, 0.5f, 0.075f);
                Dot(0.72f, 0.5f, 0.075f);
                break;
            case TrayIconState.None:
                g.DrawLine(pen, P(0.32f, 0.5f), P(0.68f, 0.5f));
                break;
            case TrayIconState.Error:
                g.DrawLine(pen, P(0.5f, 0.26f), P(0.5f, 0.56f));
                Dot(0.5f, 0.74f, 0.075f);
                break;
        }
        return bmp;
    }
}
