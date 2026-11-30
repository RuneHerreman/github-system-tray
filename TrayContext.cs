using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GhTray;

public sealed class TrayContext : ApplicationContext
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "GhTray";

    private readonly NotifyIcon _tray;
    private readonly PopupForm _popup;
    private readonly System.Windows.Forms.Timer _pollTimer = new();
    private readonly System.Windows.Forms.Timer _configDebounce = new() { Interval = 700 };
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _openBoardItem;
    private FileSystemWatcher? _watcher;

    private Snapshot? _last;
    private string? _error;
    private bool _busy;
    private IntPtr _iconHandle;

    public TrayContext()
    {
        _popup = new PopupForm();
        _ = _popup.Handle; // create the window now so the WinForms sync context exists

        _openBoardItem = new ToolStripMenuItem("Open project in browser", null, (_, _) => PopupForm.OpenUrl(_last?.BoardUrl)) { Enabled = false };
        _startupItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup()) { Checked = IsStartupEnabled() };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Refresh now", null, async (_, _) => await RefreshAsync());
        menu.Items.Add(_openBoardItem);
        menu.Items.Add("Edit config", null, (_, _) => EditConfig());
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _tray = new NotifyIcon { ContextMenuStrip = menu, Text = "GitHub: loading…", Visible = true };
        _tray.MouseClick += OnTrayClick;
        SetIcon(null);

        _pollTimer.Interval = 5 * 60_000;
        _pollTimer.Tick += async (_, _) => await RefreshAsync();
        _pollTimer.Start();

        _configDebounce.Tick += async (_, _) =>
        {
            _configDebounce.Stop();
            await RefreshAsync();
        };
        WatchConfig();

        _ = RefreshAsync();
    }

    // ------------------------------------------------------------ refresh

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var cfg = AppConfig.Load(); // re-read every time so edits apply without restart
            _pollTimer.Interval = cfg.PollMinutes * 60_000;

            var (token, _) = await GitHubClient.ResolveTokenAsync(cfg);
            _last = await new GitHubClient(token).FetchAsync(cfg);
            _error = null;
        }
        catch (Exception ex) when (ex is ConfigException or GitHubException)
        {
            _error = ex.Message;
        }
        catch (Exception ex)
        {
            _error = $"Unexpected error: {ex.Message}";
        }
        finally
        {
            _busy = false;
            UpdateUi();
        }
    }

    private void UpdateUi()
    {
        var title = _last?.Title ?? "GitHub";
        var tip = _last is null ? title : $"{title}: {_last.ActiveCount} in progress";
        if (_error is not null) tip += $"\n⚠ {_error}";
        _tray.Text = tip.Length > 127 ? tip[..126] + "…" : tip; // NotifyIcon limit

        _openBoardItem.Enabled = !string.IsNullOrEmpty(_last?.BoardUrl);
        _openBoardItem.Text = _last?.BoardUrl?.Contains("/projects/") == true ? "Open project in browser" : "Open repository in browser";
        SetIcon(_last?.ActiveCount);
        _popup.SetData(_last, _error);
    }

    // ------------------------------------------------------------ tray icon

    private void OnTrayClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_popup.Visible)
        {
            _popup.HidePopup();
            return;
        }
        // Clicking the icon while the popup is open first deactivates (= hides) it;
        // don't immediately re-open it on that same click.
        if ((DateTime.Now - _popup.LastHidden).TotalMilliseconds < 300) return;
        _popup.ShowAnchored();
    }

    /// <summary>Round badge with the active count. Grey = 0 / not loaded, red outline = last fetch failed.</summary>
    private void SetIcon(int? count)
    {
        var size = SystemInformation.SmallIconSize;
        using var bmp = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            var fill = count is > 0 ? Color.FromArgb(35, 134, 54) : Color.FromArgb(110, 118, 129);
            var rect = new RectangleF(0.5f, 0.5f, size.Width - 1.5f, size.Height - 1.5f);
            using (var brush = new SolidBrush(fill)) g.FillEllipse(brush, rect);
            if (_error is not null)
            {
                using var pen = new Pen(Color.FromArgb(248, 81, 73), Math.Max(1.5f, size.Width / 10f));
                g.DrawEllipse(pen, rect);
            }

            var text = _error is not null && count is null ? "!" : count is null ? "…" : count > 99 ? "99" : count.Value.ToString();
            var fontSize = size.Height * (text.Length >= 2 ? 0.52f : 0.66f);
            using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, font, Brushes.White, new RectangleF(0, 0.5f, size.Width, size.Height), sf);
        }

        var old = _iconHandle;
        _iconHandle = bmp.GetHicon();
        var oldIcon = _tray.Icon;
        _tray.Icon = Icon.FromHandle(_iconHandle);
        oldIcon?.Dispose();
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    // ------------------------------------------------------------ config

    private void EditConfig()
    {
        try
        {
            if (!File.Exists(AppConfig.FilePath))
                File.WriteAllText(AppConfig.FilePath, AppConfig.ExampleText());
            System.Diagnostics.Process.Start("notepad.exe", $"\"{AppConfig.FilePath}\"");
        }
        catch (Exception ex)
        {
            _error = $"Couldn't open config: {ex.Message}";
            UpdateUi();
        }
    }

    private void WatchConfig()
    {
        try
        {
            _watcher = new FileSystemWatcher(AppContext.BaseDirectory, "config.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                SynchronizingObject = _popup, // raise events on the UI thread
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler restart = (_, _) => { _configDebounce.Stop(); _configDebounce.Start(); };
            _watcher.Changed += restart;
            _watcher.Created += restart;
            _watcher.Renamed += (_, _) => { _configDebounce.Stop(); _configDebounce.Start(); };
        }
        catch
        {
            // Not fatal: config still reloads on each poll / Refresh now.
        }
    }

    // ------------------------------------------------------------ startup

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) is string;
    }

    private void ToggleStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (IsStartupEnabled())
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            else
                key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\"");
        }
        catch (Exception ex)
        {
            _error = $"Couldn't change startup setting: {ex.Message}";
            UpdateUi();
        }
        _startupItem.Checked = IsStartupEnabled();
    }

    // ------------------------------------------------------------ shutdown

    protected override void ExitThreadCore()
    {
        _tray.Visible = false; // otherwise a ghost icon lingers until hovered
        _pollTimer.Stop();
        _watcher?.Dispose();
        _popup.Close();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _pollTimer.Dispose();
            _configDebounce.Dispose();
            _popup.Dispose();
            if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
        }
        base.Dispose(disposing);
    }
}
