using Microsoft.Win32;

namespace GhTray;

/// <summary>
/// Flyout colours. Status colours have one meaning each: Fail = failing / blocked / changes requested,
/// Run = running (nothing else), Review = waiting on a review, Ok = passing / in progress.
/// </summary>
public sealed record Theme(Color Back, Color Fore, Color Muted, Color Link, Color Border, Color Divider, Color Hover,
    Color Ok, Color Fail, Color Run, Color Review, Color AlertBack, Color Skeleton, Color Focus)
{
    public static readonly Theme Dark = new(
        Back: Color.FromArgb(32, 32, 32),
        Fore: Color.FromArgb(240, 240, 240),
        Muted: Color.FromArgb(160, 160, 160),
        Link: Color.FromArgb(106, 169, 255),
        Border: Color.FromArgb(58, 58, 58),
        Divider: Color.FromArgb(58, 58, 58),
        Hover: Color.FromArgb(45, 45, 45),
        Ok: Color.FromArgb(63, 185, 80),
        Fail: Color.FromArgb(248, 81, 73),
        Run: Color.FromArgb(210, 153, 34),
        Review: Color.FromArgb(163, 113, 247),
        AlertBack: Color.FromArgb(62, 37, 36),
        Skeleton: Color.FromArgb(48, 48, 48),
        Focus: Color.FromArgb(240, 240, 240));

    public static readonly Theme Light = new(
        Back: Color.FromArgb(249, 249, 249),
        Fore: Color.FromArgb(25, 25, 25),
        Muted: Color.FromArgb(95, 95, 95),
        Link: Color.FromArgb(0, 95, 200),
        Border: Color.FromArgb(200, 200, 200),
        Divider: Color.FromArgb(218, 218, 218),
        Hover: Color.FromArgb(236, 236, 236),
        Ok: Color.FromArgb(26, 127, 55),
        Fail: Color.FromArgb(207, 34, 46),
        Run: Color.FromArgb(154, 103, 0),
        Review: Color.FromArgb(130, 80, 223),
        AlertBack: Color.FromArgb(255, 235, 233),
        Skeleton: Color.FromArgb(232, 232, 232),
        Focus: Color.FromArgb(25, 25, 25));

    public bool IsDark => this == Dark;

    /// <summary>Set to force a theme (screenshots); null follows Windows.</summary>
    public static Theme? Forced { get; set; }

    /// <summary>Follows the Windows app theme; dark if the setting can't be read.</summary>
    public static Theme Current()
    {
        if (Forced is not null) return Forced;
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

    public Color Check(CheckState s) => s switch
    {
        CheckState.Success => Ok,
        CheckState.Failure => Fail,
        CheckState.Pending => Run,
        _ => Muted,
    };

    public Color Status(WorkStatus s) => s switch
    {
        WorkStatus.InProgress => Ok,
        WorkStatus.InReview => Review,
        WorkStatus.Blocked => Fail,
        _ => Muted,
    };
}

/// <summary>Segoe Fluent Icons (Windows 11) or Segoe MDL2 Assets (Windows 10): same code points for these glyphs.</summary>
public static class Glyphs
{
    public static readonly string Family =
        FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    public const char
        Pin = '\uE718',
        Pinned = '\uE840',
        Settings = '\uE713',
        Refresh = '\uE72C',
        Warning = '\uE7BA',
        Eye = '\uE7B3',
        Edit = '\uE70F',
        Check = '\uE73E',
        Cross = '\uE711',
        Sync = '\uE895',
        Clock = '\uE823',
        People = '\uE716',
        ChevronDown = '\uE70D',
        ChevronRight = '\uE76C',
        ChevronUp = '\uE70E',
        Lock = '\uE72E',
        Deploy = '\uE898';
}
