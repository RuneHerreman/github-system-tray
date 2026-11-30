using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GhTray;

/// <summary>
/// Recognises screenshot tools (PrtScn / Win+Shift+S overlays and friends), so GhTray doesn't treat them as
/// "you clicked elsewhere" (closing the flyout) or as a full-screen app (hiding the pill).
/// Finishing a snip passes focus through several windows (overlay closing, "snip saved" notification,
/// the desktop), so callers also get a short grace period after a capture tool was last seen.
/// </summary>
public static class ScreenCapture
{
    private static readonly HashSet<string> Tools = new(StringComparer.OrdinalIgnoreCase)
    {
        "SnippingTool", "ScreenClippingHost", "ScreenSketch", "ShareX", "Greenshot", "Lightshot",
        "Snagit32", "SnagitCapture", "Flameshot", "PicPick",
    };

    /// <summary>Windows of the shell itself: never a "full-screen app", never a reason to close.</summary>
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
    };

    private static int _lastPid;
    private static bool _lastResult;
    private static DateTime _lastSeen = DateTime.MinValue;

    /// <summary>Is this window a screenshot tool's? Also records "a capture tool was just active".</summary>
    public static bool IsCaptureWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        bool result;
        if (pid == _lastPid)
        {
            result = _lastResult;
        }
        else
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                result = Tools.Contains(p.ProcessName);
            }
            catch
            {
                result = false;
            }
            (_lastPid, _lastResult) = (pid, result);
        }
        if (result) _lastSeen = DateTime.Now;
        return result;
    }

    /// <summary>True for a few seconds after a capture tool was in the foreground.</summary>
    public static bool RecentlyActive(TimeSpan window) => DateTime.Now - _lastSeen < window;

    public static bool IsShellWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return true;
        var sb = new StringBuilder(128);
        GetClassName(hwnd, sb, sb.Capacity);
        return ShellClasses.Contains(sb.ToString());
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
}
