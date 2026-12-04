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
    private readonly ToolStripMenuItem _startupItem, _openBoardItem, _folderItem, _clearFolderItem, _viewMenu;
    private FileSystemWatcher? _configWatcher, _headWatcher;
    private SettingsForm? _settings;

    // fast change detection between full refreshes
    private readonly System.Windows.Forms.Timer _changeTimer = new() { Interval = 15_000 };
    private GitHubClient? _client;
    private ChangeTracker _tracker = new();
    private string? _trackerKey;
    private bool _checking;

    private Snapshot? _last;
    private string? _error;
    private bool _refreshFailed;      // the last refresh threw: _last (if any) is older data
    private DateTime? _lastSuccess;
    private bool _busy, _refreshQueued;
    private IntPtr _iconHandle;
    private RepoFolderInfo? _folder;

    // notification memory (null = first successful poll, which only seeds it)
    private readonly Notifier _notifier = new();
    private string? _toastUrl;

    public TrayContext()
    {
        _popup = new PopupForm();
        _ = _popup.Handle; // creates the window now, so the WinForms sync context exists
        _popup.RefreshRequested += () => _ = RefreshAsync();
        _popup.SettingsRequested += OpenSettings;
        _popup.SignInRequested += SignIn;
        _popup.ViewMenuRequested += ShowViewMenu;

        _openBoardItem = new ToolStripMenuItem("Open in browser", null, (_, _) => Shell.Open(_last?.BoardUrl)) { Enabled = false };
        _viewMenu = new ToolStripMenuItem("View");
        _folderItem = new ToolStripMenuItem("Choose repo folder…", null, (_, _) => ChooseFolder());
        _clearFolderItem = new ToolStripMenuItem("Forget repo folder", null, (_, _) => SetFolder(null));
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
        WatchConfig();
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
            _refreshFailed = false;
            _lastSuccess = DateTime.Now;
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
            _refreshFailed = true;
        }
        catch (Exception ex)
        {
            _error = $"Unexpected error: {ex.Message}";
            _refreshFailed = true;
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
        // The icon shows the pipeline; the tooltip spells out the rest.
        var lines = new List<string> { _last?.Title ?? "GhTray" };
        if (_last?.Ci is { } ci)
            lines.Add($"{ci.DefaultBranch}: " + ci.MainState switch
            {
                CheckState.Success => "checks passing",
                CheckState.Failure => "checks failing",
                CheckState.Pending => "checks running",
                _ => "no checks",
            });
        if (_last is { } s)
        {
            lines.Add($"{s.ActiveCount} item{(s.ActiveCount == 1 ? "" : "s")} active · {s.ActivePeople} {(s.ActivePeople == 1 ? "person" : "people")}");
            var needs = s.NeedsYou.Count;
            if (needs > 0) lines.Add($"{needs} thing{(needs == 1 ? "" : "s")} need{(needs == 1 ? "s" : "")} you");
        }
        else if (_error is null)
        {
            lines.Add("Loading…");
        }
        if (_error is not null) lines.Add($"⚠ {_error}");
        var tip = string.Join("\n", lines);
        _tray.Text = tip.Length > 127 ? tip[..126] + "…" : tip; // NotifyIcon limit

        SetIcon();
        _popup.ViewName = ActiveView()?.Name;
        _popup.SetData(_last, _error, _refreshFailed, _lastSuccess);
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
    }

    // ================================================================ notifications

    private void Notify(AppConfig cfg, Snapshot snap)
    {
        // Only the latest toast is shown: Windows balloon tips replace each other anyway.
        foreach (var t in _notifier.Check(cfg, snap))
            Toast(t.Title, t.Text, t.Url, t.IsError ? ToolTipIcon.Error : ToolTipIcon.Info);
    }

    private void Toast(string title, string text, string? url, ToolTipIcon icon)
    {
        _toastUrl = url;
        _tray.ShowBalloonTip(8000, title, text.Length > 200 ? text[..199] + "…" : text, icon);
    }

    // ================================================================ tray icon

    private void OnTrayClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) TogglePopup();
    }

    private void TogglePopup()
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
        _ = ShowSoonAsync();
    }

    private async Task ShowSoonAsync()
    {
        await Task.Delay(80);
        if (!_popup.Visible) _popup.ShowAnchored();
    }

    /// <summary>The icon is the pipeline status of the default branch (see <see cref="TrayIcon"/>).</summary>
    private void SetIcon()
    {
        var state = _last is null
            ? (_error is not null ? TrayIconState.Error : TrayIconState.Loading)
            : _last.Ci?.MainState switch
            {
                CheckState.Success => TrayIconState.Success,
                CheckState.Failure => TrayIconState.Failure,
                CheckState.Pending => TrayIconState.Pending,
                _ => TrayIconState.None,
            };
        using var bmp = TrayIcon.Draw(state, SystemInformation.SmallIconSize.Width);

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
        _notifier.Reset(); // different repo: don't toast about the switch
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
            _notifier.Reset(); // don't announce what's already waiting in the new view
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

    private static List<ViewConfig> Views()
    {
        try { return AppConfig.ReadFile()?.Views ?? []; }
        catch (ConfigException) { return []; }
    }

    private ViewConfig? ActiveView()
    {
        var views = Views();
        return views.FirstOrDefault(v => v.Name.Equals(_state.ActiveView, StringComparison.OrdinalIgnoreCase)) ?? views.FirstOrDefault();
    }

    /// <summary>One menu item per view in config.json, the active one checked.</summary>
    private List<ToolStripMenuItem> ViewItems()
    {
        var active = ActiveView();
        return Views().Select(v =>
        {
            var item = new ToolStripMenuItem(v.Name) { Checked = v.Name == active?.Name };
            if (v.Account is { Length: > 0 } acc) item.ShortcutKeyDisplayString = acc;
            item.Click += (_, _) => SwitchView(v.Name);
            return item;
        }).ToList();
    }

    private void SwitchView(string name)
    {
        if (name == ActiveView()?.Name) return;
        _state.ActiveView = name;
        _state.Save();
        _notifier.Reset(); // don't announce what's already waiting in the new view
        _last = null; // don't keep showing the other view's people while loading
        _error = null;
        _refreshFailed = false;
        UpdateUi();
        _ = RefreshAsync();
    }

    /// <summary>Fills the View submenu from config.json each time the menu opens.</summary>
    private void BuildViewMenu()
    {
        _viewMenu.DropDownItems.Clear();
        var items = ViewItems();
        _viewMenu.Visible = items.Count > 0;
        if (items.Count == 0) return;
        _viewMenu.Text = $"View: {ActiveView()?.Name}";
        _viewMenu.DropDownItems.AddRange(items.ToArray<ToolStripItem>());
    }

    /// <summary>The flyout footer's "View: …" button: the same choices, opening upwards from the button.</summary>
    private void ShowViewMenu(Control anchor)
    {
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(ViewItems().ToArray<ToolStripItem>());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Edit views…", null, (_, _) => OpenSettings());
        menu.Closed += (_, _) => menu.BeginInvoke(menu.Dispose);
        menu.Show(anchor, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
    }

    /// <summary>Opens a terminal that runs the GitHub CLI sign-in; the flyout's Retry picks the new token up.</summary>
    private void SignIn()
    {
        var account = ActiveView()?.Account;
        var args = "auth login -h github.com -s read:project,read:org";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/k echo Signing in{(account is null ? "" : " as " + account)}. Close this window when done, then click Retry in GhTray. && gh {args}")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Toast("Couldn't start the GitHub CLI", ex.Message, null, ToolTipIcon.Error);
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
        _configWatcher?.Dispose();
        _headWatcher?.Dispose();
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
            _popup.Dispose();
            if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
        }
        base.Dispose(disposing);
    }
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
}
