using Microsoft.Win32;

namespace GhTray;

public sealed record Theme(Color Back, Color HeaderBack, Color Fore, Color Muted, Color Link, Color Error, Color Border)
{
    public static readonly Theme Dark = new(
        Back: Color.FromArgb(32, 32, 32),
        HeaderBack: Color.FromArgb(44, 44, 44),
        Fore: Color.FromArgb(240, 240, 240),
        Muted: Color.FromArgb(160, 160, 160),
        Link: Color.FromArgb(110, 170, 255),
        Error: Color.FromArgb(255, 120, 110),
        Border: Color.FromArgb(70, 70, 70));

    public static readonly Theme Light = new(
        Back: Color.FromArgb(250, 250, 250),
        HeaderBack: Color.FromArgb(236, 236, 236),
        Fore: Color.FromArgb(25, 25, 25),
        Muted: Color.FromArgb(100, 100, 100),
        Link: Color.FromArgb(0, 95, 200),
        Error: Color.FromArgb(190, 30, 30),
        Border: Color.FromArgb(200, 200, 200));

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
}
