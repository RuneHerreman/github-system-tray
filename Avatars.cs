using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace GhTray;

/// <summary>Downloads avatars once per run and draws round faces (with initials as a fallback).</summary>
public static class Avatars
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Dictionary<string, Image?> Cache = new();
    private static readonly HashSet<string> Loading = [];

    /// <summary>Raised on the UI thread when a new avatar image arrives.</summary>
    public static event Action? Loaded;

    private static readonly Color[] Palette =
    [
        Color.FromArgb(60, 52, 137), Color.FromArgb(8, 80, 65), Color.FromArgb(113, 43, 19),
        Color.FromArgb(114, 36, 62), Color.FromArgb(12, 68, 124), Color.FromArgb(99, 56, 6),
    ];

    public static Image? Get(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (Cache.TryGetValue(url, out var img)) return img;
        if (Loading.Add(url)) _ = LoadAsync(url);
        return null;
    }

    private static async Task LoadAsync(string url)
    {
        Image? img = null;
        try
        {
            var sized = url + (url.Contains('?') ? "&" : "?") + "s=96";
            var bytes = await Http.GetByteArrayAsync(sized);
            using var ms = new MemoryStream(bytes);
            using var raw = Image.FromStream(ms);
            img = new Bitmap(raw); // detach from the stream
        }
        catch
        {
            // keep initials
        }
        Cache[url] = img; // continuation runs on the UI thread (WinForms sync context)
        Loading.Remove(url);
        if (img is not null) Loaded?.Invoke();
    }

    public static void DrawFace(Graphics g, RectangleF r, string login, string? avatarUrl, bool unassigned = false)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var img = unassigned ? null : Get(avatarUrl);
        if (img is not null)
        {
            using var path = new GraphicsPath();
            path.AddEllipse(r);
            var state = g.Save();
            g.SetClip(path);
            g.DrawImage(img, r);
            g.Restore(state);
            return;
        }

        var color = unassigned ? Color.FromArgb(68, 68, 65) : Palette[(int)((uint)login.GetHashCode() % Palette.Length)];
        // string.GetHashCode is randomised per process; that's fine, colours only need to be stable within a run.
        using (var b = new SolidBrush(color)) g.FillEllipse(b, r);

        var text = unassigned ? "?" : Initials(login);
        using var font = new Font("Segoe UI", r.Height * 0.36f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var fg = new SolidBrush(Color.FromArgb(235, 235, 235));
        g.DrawString(text, font, fg, r, sf);
    }

    private static string Initials(string login)
    {
        var parts = login.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        return login.Length >= 2 ? login[..2].ToUpperInvariant() : login.ToUpperInvariant();
    }

    public static Color StatusColor(WorkStatus s) => s switch
    {
        WorkStatus.InProgress => Color.FromArgb(63, 185, 80),
        WorkStatus.InReview => Color.FromArgb(163, 113, 247),
        WorkStatus.Blocked => Color.FromArgb(248, 81, 73),
        _ => Color.FromArgb(110, 118, 129),
    };

    public static Color CheckColor(CheckState s) => s switch
    {
        CheckState.Success => Color.FromArgb(63, 185, 80),
        CheckState.Failure => Color.FromArgb(248, 81, 73),
        CheckState.Pending => Color.FromArgb(227, 179, 65),
        _ => Color.FromArgb(110, 118, 129),
    };

    public static string StatusText(WorkStatus s) => s switch
    {
        WorkStatus.InProgress => "In progress",
        WorkStatus.InReview => "In review",
        WorkStatus.Blocked => "Blocked",
        _ => "Nothing active",
    };
}
