using System.Windows.Automation;

namespace GhTray;

/// <summary>
/// Where the taskbar's own content ends. On Windows 11 the app buttons are XAML, not windows, so their
/// positions are only visible through UI Automation. With a centred taskbar and many apps open, the
/// buttons can reach the notification area, and the pill must not cover them.
/// </summary>
public static class TaskbarLayout
{
    /// <summary>
    /// The right edge (screen pixels) of the last taskbar item left of <paramref name="trayLeft"/>
    /// (Start, Search, Widgets, app buttons), or null if it can't be read.
    /// Takes ~50 ms (cross-process), so call it off the UI thread.
    /// </summary>
    public static int? ContentRight(IntPtr taskbar, int trayLeft)
    {
        try
        {
            var root = AutomationElement.FromHandle(taskbar);
            var buttons = root.FindAll(TreeScope.Descendants,
                new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem)));
            var right = int.MinValue;
            foreach (AutomationElement b in buttons)
            {
                var cls = b.Current.ClassName ?? "";
                if (cls.StartsWith("SystemTray.", StringComparison.Ordinal)) continue; // notification area
                var r = b.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0 || double.IsInfinity(r.Right)) continue;
                if (r.Right > trayLeft) continue;
                right = Math.Max(right, (int)Math.Ceiling(r.Right));
            }
            return right == int.MinValue ? null : right;
        }
        catch
        {
            return null; // Explorer restarting, access denied, etc.: keep the previous layout
        }
    }
}
