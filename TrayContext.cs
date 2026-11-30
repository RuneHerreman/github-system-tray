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
    private readonly AppState _state = AppState.Load();
    private readonly System.Windows.Forms.Timer _pollTimer = new();
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 700 };
    private readonly System.Windows.Forms.Timer _pillGuard = new() { Interval = 2000 };
    private readonly ToolStripMenuItem _startupItem, _openBoardItem, _folderItem, _clearFolderItem, _pillItem, _viewMenu;
    private FileSystemWatcher? _configWatcher, _headWatcher;
    private TaskbarPill? _pill;
    private SettingsForm? _settings;

    // fast change detection between full refreshes
    private readonly System.Windows.Forms.Timer _changeTimer = new() { Interval = 15_000 };
    private GitHubClient? _client;
    private ChangeTracker _tracker = new();
    private string? _trackerKey;
    private bool _checking;

    private Snapshot? _last;
    private string? _error;
    private bool _busy, _refreshQueued;
    private IntPtr _iconHandle;
    private RepoFolderInfo? _folder;

    // notification memory (null = first successful poll, which only seeds it)
    private CiInfo? _lastCi;
    private HashSet<string>? _knownReviews;
    private string? _toastUrl;

    public TrayContext()
    {
        _popup = new PopupForm();
        _ = _popup.Handle; // creates the window now, so the WinForms sync context exists
        _popup.RefreshRequested += () => _ = RefreshAsync();

        _openBoardItem = new ToolStripMenuItem("Open in browser", null, (_, _) => Shell.Open(_last?.BoardUrl)) { Enabled = false };
        _viewMenu = new ToolStripMenuItem("View");
        _folderItem = new ToolStripMenuItem("Choose repo folder…", null, (_, _) => ChooseFolder());
        _clearFolderItem = new ToolStripMenuItem("Forget repo folder", null, (_, _) => SetFolder(null));
        _pillItem = new ToolStripMenuItem("Show on taskbar", null, (_, _) => TogglePill()) { Checked = _state.ShowPill };
        _startupItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup()) { Checked = IsStartupEnabled() };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Refresh now", null, (_, _) => _ = RefreshAsync());
        menu.Items.Add(_openBoardItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_viewMenu);
        menu.Items.Add("Settings…", null, (_, _) => OpenSettings());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_folderItem);
        menu.Items.Add(_clearFolderItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pillItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => UpdateMenu();

        _tray = new NotifyIcon { ContextMenuStrip = menu, Text = "GitHub: loading…", Visible = true };
        _tray.MouseClick += OnTrayClick;
        _tray.BalloonTipClicked += (_, _) => Shell.Open(_toastUrl);
        SetIcon();

        _pollTimer.Interval = 3 * 60_000;
        _pollTimer.Tick += (_, _) => _ = RefreshAsync();
        _pollTimer.Start();

        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = RefreshAsync(); };
        _changeTimer.Tick += async (_, _) => await CheckForChangesAsync();
        _changeTimer.Start();
        _pillGuard.Tick += (_, _) => EnsurePill();
        _pillGuard.Start();

        WatchConfig();
        EnsurePill();
        _ = RefreshAsync();

        // First run: nothing configured yet, so go straight to picking a repo or board.
        if (!File.Exists(AppConfig.FilePath) && _state.RepoFolder is null)
            _popup.BeginInvoke(OpenSettings);
    }

    // ================================================================ refresh

    private async Task RefreshAsync()
    {
        if (_busy) { _refreshQueued = true; return; }
        _busy = true;
        try
        {
            _folder = await RepoFolder.DetectAsync(_state.RepoFolder);
            WatchHead();
            string? folderWarning = _state.RepoFolder is not null && _folder is null
                ? $"{Path.GetFileName(_state.RepoFolder)} has no GitHub 'origin' remote."
                : null;

            var cfg = AppConfig.Load(_folder?.Repo, _state.ActiveView); // re-read every time so edits apply without restart
            _pollTimer.Interval = cfg.PollMinutes * 60_000;

            var client = new GitHubClient(cfg);
            var snap = await client.FetchAsync(_folder);
            _client = client;
            var key = $"{cfg.Name}|{cfg.Account}|{cfg.Project?.Owner}#{cfg.Project?.Number}|{string.Join(",", cfg.Repos?.Names ?? [])}";
            if (key != _trackerKey)
            {
                _tracker = new ChangeTracker(); // different sources: start fresh (the next check only records state)
                _trackerKey = key;
            }
            Notify(cfg, snap);
            _last = snap;
            // Partial failures (one repo or the board unreachable) show as a warning over the data that did load.
            var problems = snap.Warnings.Prepend(folderWarning).OfType<string>().ToList();
            _error = problems.Count switch
            {
                0 => null,
                1 => problems[0],
                _ => $"{problems[0]} (+{problems.Count - 1} more)",
            };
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

        if (_refreshQueued)
        {
            _refreshQueued = false;
            _ = RefreshAsync();
        }
    }

    /// <summary>Every 15 s: ask GitHub (cheaply) whether anything changed, and only then do a full refresh.</summary>
    private async Task CheckForChangesAsync()
    {
        if (_busy || _checking || _client is null) return;
        _checking = true;
        try
        {
            if (await _client.HasChangesAsync(_tracker)) await RefreshAsync();
        }
        catch
        {
            // the regular refresh reports problems
        }
        finally
        {
            _checking = false;
        }
    }

    private void UpdateUi()
    {
        var title = _last?.Title ?? "GitHub";
        var tip = _last is null ? title : $"{title}: {_last.ActiveCount} in progress";
        if (_last?.Ci is { } ci) tip += $"\n{ci.DefaultBranch}: {ci.MainState switch { CheckState.Success => "passing", CheckState.Failure => "failing", CheckState.Pending => "running", _ => "no checks" }}";
        if (_last is { Reviews.Count: > 0 } s) tip += $"\n{s.Reviews.Count} review{(s.Reviews.Count == 1 ? "" : "s")} waiting on you";
        if (_error is not null) tip += $"\n⚠ {_error}";
        _tray.Text = tip.Length > 127 ? tip[..126] + "…" : tip; // NotifyIcon limit

        SetIcon();
        _popup.SetData(_last, _error);
        _pill?.SetData(_last, _error is not null && _last is null);
    }

    private void UpdateMenu()
    {
        BuildViewMenu();
        _openBoardItem.Enabled = !string.IsNullOrEmpty(_last?.BoardUrl);
        _openBoardItem.Text = _last?.BoardUrl?.Contains("/projects/") == true ? "Open project in browser" : "Open repository in browser";
        _folderItem.Text = _state.RepoFolder is { } f
            ? $"Repo folder: {Path.GetFileName(f.TrimEnd('\\', '/'))}{(_folder?.Branch is { } b ? $" ({b})" : "")}…"
            : "Choose repo folder…";
        _clearFolderItem.Visible = _state.RepoFolder is not null;
        _pillItem.Checked = _state.ShowPill;
        _pillItem.Enabled = TaskbarPill.TaskbarAvailable;
    }

    // ================================================================ notifications

    private void Notify(AppConfig cfg, Snapshot snap)
    {
        // main went red
        if (snap.Ci is { } ci)
        {
            if (cfg.Notifications.MainFailed && _lastCi is { } prev && prev.Repo == ci.Repo
                && prev.MainState != CheckState.Failure && ci.MainState == CheckState.Failure)
            {
                var who = ci.MainAuthor is null ? "" : $" by {ci.MainAuthor}";
                var failedRun = ci.Runs.FirstOrDefault(r => r.Branch == ci.DefaultBranch && r.State == CheckState.Failure);
                Toast($"{ci.Repo}: {ci.DefaultBranch} is failing", $"{ci.MainSha?[..7]}{who}: {ci.MainHeadline}", failedRun?.Url ?? ci.ActionsUrl, ToolTipIcon.Error);
            }
            _lastCi = ci;
        }

        // review requested
        var current = snap.Reviews.Select(r => r.Url).ToHashSet();
        if (_knownReviews is not null && cfg.Notifications.ReviewRequested)
        {
            var fresh = snap.Reviews.Where(r => !_knownReviews.Contains(r.Url)).ToList();
            if (fresh.Count == 1)
                Toast("Review requested", $"{fresh[0].Repo}#{fresh[0].Number} {fresh[0].Title}{(fresh[0].Author is { } a ? $" (by {a})" : "")}", fresh[0].Url, ToolTipIcon.Info);
            else if (fresh.Count > 1)
                Toast($"{fresh.Count} new review requests", string.Join("\n", fresh.Take(3).Select(r => $"{r.Repo}#{r.Number} {r.Title}")),
                    "https://github.com/pulls/review-requested", ToolTipIcon.Info);
        }
        _knownReviews = current;
    }

    private void Toast(string title, string text, string? url, ToolTipIcon icon)
    {
        _toastUrl = url;
        _tray.ShowBalloonTip(8000, title, text.Length > 200 ? text[..199] + "…" : text, icon);
    }

    // ================================================================ tray icon + pill

    private void OnTrayClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) TogglePopup(null);
    }

    private void TogglePopup(Point? anchor)
    {
        if (_popup.Visible)
        {
            _popup.HidePopup();
            return;
        }
        // Clicking the icon while the popup is open first deactivates (= hides) it;
        // don't immediately re-open it on that same click.
        if ((DateTime.Now - _popup.LastHidden).TotalMilliseconds < 300) return;
        // Let Explorer finish handling the click (it re-focuses the taskbar on mouse-up) before we take focus.
        _ = ShowSoonAsync(anchor);
    }

    private async Task ShowSoonAsync(Point? anchor)
    {
        await Task.Delay(80);
        if (!_popup.Visible) _popup.ShowAnchored(anchor);
    }

    private void TogglePill()
    {
        _state.ShowPill = !_state.ShowPill;
        _state.Save();
        EnsurePill();
    }

    /// <summary>Creates or removes the pill. Also recreates it after Explorer restarts (the taskbar window changes).</summary>
    private void EnsurePill()
    {
        var want = _state.ShowPill && TaskbarPill.TaskbarAvailable;
        var stale = _pill is not null && (_pill.IsDisposed || !_pill.IsHandleCreated || _pill.OwnerTaskbar != FindTaskbar());
        if (_pill is not null && (!want || stale))
        {
            if (!_pill.IsDisposed) _pill.Dispose();
            _pill = null;
        }
        if (want && _pill is null)
        {
            _pill = new TaskbarPill();
            _pill.Clicked += anchor => TogglePopup(anchor);
            _pill.Start();
            _pill.SetData(_last, _error is not null && _last is null);
        }
    }

    /// <summary>Round badge: green with the count when something is active, grey at 0. The ring is CI on the default branch.</summary>
    private void SetIcon()
    {
        var count = _last?.ActiveCount;
        var size = SystemInformation.SmallIconSize;
        using var bmp = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            var ringWidth = Math.Max(1.5f, size.Width / 8f);
            var outer = new RectangleF(0.5f, 0.5f, size.Width - 1.5f, size.Height - 1.5f);
            var fill = count is > 0 ? Color.FromArgb(35, 134, 54) : Color.FromArgb(87, 96, 106);
            using (var brush = new SolidBrush(fill)) g.FillEllipse(brush, outer);

            Color? ring = _error is not null && _last is null ? Color.FromArgb(248, 81, 73)
                : _last?.Ci is { } ci ? Avatars.CheckColor(ci.MainState)
                : null;
            if (ring is { } rc)
            {
                using var pen = new Pen(rc, ringWidth);
                var inset = ringWidth / 2;
                g.DrawEllipse(pen, outer.X + inset, outer.Y + inset, outer.Width - 2 * inset, outer.Height - 2 * inset);
            }

            var text = count is null ? (_error is not null ? "!" : "…") : count > 99 ? "99" : count.Value.ToString();
            var fontSize = size.Height * (text.Length >= 2 ? 0.46f : 0.6f);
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

    // ================================================================ repo folder

    private void ChooseFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose a local clone of a GitHub repository",
            UseDescriptionForTitle = true,
            InitialDirectory = _state.RepoFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        if (dlg.ShowDialog() == DialogResult.OK) SetFolder(dlg.SelectedPath);
    }

    private void SetFolder(string? folder)
    {
        _state.RepoFolder = folder;
        _state.Save();
        _lastCi = null; // different repo: don't toast about the switch
        _ = RefreshAsync();
    }

    /// <summary>Refresh soon after `git checkout` in the repo folder, so "your branch" follows along.</summary>
    private void WatchHead()
    {
        var gitDir = _folder is null ? null : Path.Combine(_folder.Folder, ".git");
        if (_headWatcher?.Path == gitDir) return;
        _headWatcher?.Dispose();
        _headWatcher = null;
        if (gitDir is null || !Directory.Exists(gitDir)) return; // worktrees (.git file) just refresh on the poll
        try
        {
            _headWatcher = new FileSystemWatcher(gitDir, "HEAD") { SynchronizingObject = _popup, EnableRaisingEvents = true };
            _headWatcher.Changed += (_, _) => Debounce();
            _headWatcher.Created += (_, _) => Debounce();
        }
        catch
        {
            _headWatcher = null;
        }
    }

    // ================================================================ config

    private void OpenSettings()
    {
        _popup.HidePopup();
        if (_settings is { IsDisposed: false })
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsForm(_last is null ? _state.ActiveView : _state.ActiveView ?? CurrentViewName());
        _settings.Saved += view =>
        {
            _state.ActiveView = view; // the view you were editing becomes the one shown
            _state.Save();
            _lastCi = null;
            _knownReviews = null; // don't toast everything that's already waiting in the new view
            _ = RefreshAsync();
        };
        _settings.FormClosed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private string? CurrentViewName()
    {
        try { return AppConfig.ReadFile()?.Views.FirstOrDefault()?.Name; }
        catch (ConfigException) { return null; }
    }

    /// <summary>Fills the View submenu from config.json each time the menu opens.</summary>
    private void BuildViewMenu()
    {
        _viewMenu.DropDownItems.Clear();
        List<ViewConfig> views;
        try { views = AppConfig.ReadFile()?.Views ?? []; }
        catch (ConfigException) { views = []; }

        _viewMenu.Visible = views.Count > 0;
        if (views.Count == 0) return;
        var active = views.FirstOrDefault(v => v.Name.Equals(_state.ActiveView, StringComparison.OrdinalIgnoreCase)) ?? views[0];
        _viewMenu.Text = $"View: {active.Name}";
        foreach (var v in views)
        {
            var item = new ToolStripMenuItem(v.Name) { Checked = v == active };
            if (v.Account is { Length: > 0 } acc) item.ShortcutKeyDisplayString = acc;
            item.Click += (_, _) =>
            {
                if (v == active) return;
                _state.ActiveView = v.Name;
                _state.Save();
                _lastCi = null;
                _knownReviews = null;
                _last = null; // don't keep showing the other view's faces while loading
                UpdateUi();
                _ = RefreshAsync();
            };
            _viewMenu.DropDownItems.Add(item);
        }
    }

    private void WatchConfig()
    {
        try
        {
            _configWatcher = new FileSystemWatcher(AppContext.BaseDirectory, "config.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                SynchronizingObject = _popup, // raise events on the UI thread
                EnableRaisingEvents = true,
            };
            _configWatcher.Changed += (_, _) => Debounce();
            _configWatcher.Created += (_, _) => Debounce();
            _configWatcher.Renamed += (_, _) => Debounce();
        }
        catch
        {
            // Not fatal: config still reloads on each poll / Refresh now.
        }
    }

    private void Debounce()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    // ================================================================ startup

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

    // ================================================================ shutdown

    protected override void ExitThreadCore()
    {
        _tray.Visible = false; // otherwise a ghost icon lingers until hovered
        _pollTimer.Stop();
        _changeTimer.Stop();
        _pillGuard.Stop();
        _configWatcher?.Dispose();
        _headWatcher?.Dispose();
        _pill?.Dispose();
        _popup.Close();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _pollTimer.Dispose();
            _changeTimer.Dispose();
            _debounce.Dispose();
            _pillGuard.Dispose();
            _popup.Dispose();
            if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
        }
        base.Dispose(disposing);
    }

    private static IntPtr FindTaskbar() => FindWindow("Shell_TrayWnd", null);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? name);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
}
