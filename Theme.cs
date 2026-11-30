using Microsoft.Win32;

namespace GhTray;

public sealed record Theme(Color Back, Color Card, Color Fore, Color Muted, Color Link, Color Error, Color Border, Color Divider, Color Hover)
{
    public static readonly Theme Dark = new(
        Back: Color.FromArgb(32, 32, 32),
        Card: Color.FromArgb(43, 43, 43),
        Fore: Color.FromArgb(240, 240, 240),
        Muted: Color.FromArgb(160, 160, 160),
        Link: Color.FromArgb(106, 169, 255),
        Error: Color.FromArgb(255, 123, 114),
        Border: Color.FromArgb(58, 58, 58),
        Divider: Color.FromArgb(58, 58, 58),
        Hover: Color.FromArgb(56, 56, 56));

    public static readonly Theme Light = new(
        Back: Color.FromArgb(249, 249, 249),
        Card: Color.FromArgb(238, 238, 238),
        Fore: Color.FromArgb(25, 25, 25),
        Muted: Color.FromArgb(96, 96, 96),
        Link: Color.FromArgb(0, 95, 200),
        Error: Color.FromArgb(190, 30, 30),
        Border: Color.FromArgb(200, 200, 200),
        Divider: Color.FromArgb(218, 218, 218),
        Hover: Color.FromArgb(228, 228, 228));

    public bool IsDark => this == Dark;

    /// <summary>Follows the Windows app theme; dark if the setting can't be read.</summary>
    public static Theme Current()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0 ? Light : Dark;
        }
        catch
        {
            return Dark;
        }
    }

    /// <summary>Tinted badge background + text for a status colour.</summary>
    public (Color Back, Color Fore) Badge(Color accent) => IsDark
        ? (Blend(accent, Card, 0.22f), Blend(accent, Color.White, 0.75f))
        : (Blend(accent, Card, 0.18f), Blend(accent, Color.Black, 0.7f));

    private static Color Blend(Color a, Color b, float amountOfA) => Color.FromArgb(
        (int)(a.R * amountOfA + b.R * (1 - amountOfA)),
        (int)(a.G * amountOfA + b.G * (1 - amountOfA)),
        (int)(a.B * amountOfA + b.B * (1 - amountOfA)));
}
