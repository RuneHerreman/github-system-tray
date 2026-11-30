namespace GhTray;

/// <summary>
/// Pick what GhTray shows. A "view" = one GitHub CLI account + an optional board + repositories.
/// Boards, repos and board columns are fetched live for the chosen account.
/// </summary>
public sealed class SettingsForm : Form
{
    private const string NoProject = "(no board)";

    // views list
    private readonly ListBox _viewList = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly Button _addView = new() { Text = "Add view", AutoSize = true };
    private readonly Button _removeView = new() { Text = "Remove", AutoSize = true };

    // view editor
    private readonly TextBox _name = new() { Dock = DockStyle.Fill };
    private readonly ComboBox _account = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button _reload = new() { Text = "Reload", AutoSize = true };
    private readonly ComboBox _project = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckedListBox _columns = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false };
    private readonly TextBox _repoFilter = new() { Dock = DockStyle.Fill, PlaceholderText = "Filter repositories…" };
    private readonly CheckedListBox _repos = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false };
    private readonly TextBox _repoManual = new() { Dock = DockStyle.Fill, PlaceholderText = "owner/name (not in the list)" };
    private readonly Button _repoAdd = new() { Text = "Add", AutoSize = true };
    private readonly Label _repoHint = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly TextBox _deployEnv = new() { Dock = DockStyle.Fill, PlaceholderText = "production" };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(560, 0) };

    // general
    private readonly CheckBox _toastMain = new() { Text = "Notify when the default branch goes red", AutoSize = true };
    private readonly CheckBox _toastReview = new() { Text = "Notify when my review is requested", AutoSize = true };
    private readonly NumericUpDown _poll = new() { Minimum = 1, Maximum = 120, Width = 60 };
    private readonly Button _save = new() { Text = "Save", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };

    private readonly AppConfig? _file;
    private readonly List<ViewConfig> _views;
    private int _current = -1;
    private bool _loadingUi;
    private int _loadVersion;

    // per-view editing state
    private readonly List<string> _checkedRepos = []; // in check order: the first one gets CI
    private List<string> _fetchedRepos = [];
    private List<string>? _loadedColumns;              // null until the board's columns are fetched

    private readonly Dictionary<string, (List<ProjectRef> Projects, string? Note, List<string> Repos)> _catalog = new(StringComparer.OrdinalIgnoreCase);
    private List<GhLogin> _logins = [];

    /// <summary>Raised after saving, with the view that was selected (it becomes the active one).</summary>
    public event Action<string>? Saved;

    public SettingsForm(string? activeView)
    {
        Text = "GhTray settings";
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(820, 640);
        Size = new Size(900, 700);
        CancelButton = _cancel;
        ShowIcon = false;

        try
        {
            _file = AppConfig.ReadFile();
        }
        catch (ConfigException ex)
        {
            MessageBox.Show(this, ex.Message + "\n\nSaving will replace it.", "GhTray", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        _views = CloneViews(_file);

        BuildLayout();
        WireEvents();

        _toastMain.Checked = _file?.Notifications.MainFailed ?? true;
        _toastReview.Checked = _file?.Notifications.ReviewRequested ?? true;
        _poll.Value = Math.Clamp(_file?.PollMinutes ?? 3, 1, 120);

        RefreshViewList();
        var start = Math.Max(0, _views.FindIndex(v => v.Name.Equals(activeView, StringComparison.OrdinalIgnoreCase)));
        Shown += async (_, _) =>
        {
            _logins = await GitHubCatalog.ListLoginsAsync();
            if (_logins.Count == 0)
                SetStatus("No accounts in the GitHub CLI. Run gh auth login (add -s read:project for boards), then Reload.", error: true);
            _viewList.SelectedIndex = start;
        };
    }

    // ================================================================ layout

    private void BuildLayout()
    {
        var left = new TableLayoutPanel { Dock = DockStyle.Left, Width = 200, Padding = new Padding(10, 10, 4, 10), RowCount = 3, ColumnCount = 1 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(new Label { Text = "Views", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 0, 0, 6) }, 0, 0);
        left.Controls.Add(_viewList, 0, 1);
        var leftButtons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
        leftButtons.Controls.AddRange([_addView, _removeView]);
        left.Controls.Add(leftButtons, 0, 2);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(8, 10, 12, 4) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        void Row(string label, Control c, Control? extra = null, SizeType size = SizeType.AutoSize, float height = 0)
        {
            var r = grid.RowCount++;
            grid.RowStyles.Add(size == SizeType.AutoSize ? new RowStyle(SizeType.AutoSize) : new RowStyle(size, height));
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 7, 8, 0) }, 0, r);
            grid.Controls.Add(c, 1, r);
            if (extra is not null) grid.Controls.Add(extra, 2, r);
            else grid.SetColumnSpan(c, 2);
        }

        Row("Name", _name);
        Row("Account", _account, _reload);
        Row("Board", _project);
        Row("Active columns", _columns, size: SizeType.Absolute, height: 96);
        Row("Repositories", _repoFilter);
        Row("", _repos, size: SizeType.Percent, height: 100);
        Row("", _repoManual, _repoAdd);
        Row("", _repoHint);
        Row("Deploy environment", _deployEnv);
        Row("", _status);
        _repoHint.Text = "Only checked repos are used. The first one checked gets the CI/CD section.";

        var general = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(10, 6, 12, 10) };
        general.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        general.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var options = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill };
        var pollRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0) };
        pollRow.Controls.Add(new Label { Text = "Refresh every", AutoSize = true, Margin = new Padding(3, 6, 3, 0) });
        pollRow.Controls.Add(_poll);
        pollRow.Controls.Add(new Label { Text = "minutes", AutoSize = true, Margin = new Padding(3, 6, 3, 0) });
        var openFile = new LinkLabel { Text = "Open config.json", AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
        openFile.LinkClicked += (_, _) => { if (File.Exists(AppConfig.FilePath)) Shell.Open(AppConfig.FilePath); };
        options.Controls.AddRange([_toastMain, _toastReview, pollRow, openFile]);
        var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
        buttons.Controls.AddRange([_save, _cancel]);
        general.Controls.Add(options, 0, 0);
        general.Controls.Add(buttons, 1, 0);

        var line = new Label { Dock = DockStyle.Bottom, Height = 1, BorderStyle = BorderStyle.Fixed3D };
        Controls.Add(grid);
        Controls.Add(left);
        Controls.Add(line);
        Controls.Add(general);
        AcceptButton = _save;
    }

    private void WireEvents()
    {
        _viewList.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingUi || _viewList.SelectedIndex == _current) return;
            CommitCurrent();
            _current = _viewList.SelectedIndex;
            LoadView();
        };
        _addView.Click += (_, _) =>
        {
            CommitCurrent();
            _views.Add(new ViewConfig { Name = UniqueName("New view"), Account = _logins.FirstOrDefault(l => l.Active)?.Login });
            RefreshViewList();
            _viewList.SelectedIndex = _views.Count - 1;
            _name.Focus();
            _name.SelectAll();
        };
        _removeView.Click += (_, _) =>
        {
            if (_current < 0) return;
            _views.RemoveAt(_current);
            _current = -1;
            if (_views.Count == 0) _views.Add(new ViewConfig { Name = "New view", Account = _logins.FirstOrDefault(l => l.Active)?.Login });
            RefreshViewList();
            _viewList.SelectedIndex = 0;
        };
        _name.Leave += (_, _) => { CommitCurrent(); RefreshViewList(); };
        _account.SelectedIndexChanged += async (_, _) => { if (!_loadingUi) await LoadCatalogAsync(force: false, keepProject: false); };
        _reload.Click += async (_, _) => { _logins = await GitHubCatalog.ListLoginsAsync(); FillAccounts((_account.SelectedItem as GhLogin)?.Login); await LoadCatalogAsync(force: true, keepProject: true); };
        _project.SelectedIndexChanged += async (_, _) => { if (!_loadingUi) await LoadColumnsAsync(null); };
        _repoFilter.TextChanged += (_, _) => FillRepos();
        _repos.ItemCheck += (_, e) =>
        {
            if (_loadingUi) return;
            var name = (string)_repos.Items[e.Index];
            if (e.NewValue == System.Windows.Forms.CheckState.Checked) { if (!_checkedRepos.Contains(name, StringComparer.OrdinalIgnoreCase)) _checkedRepos.Add(name); }
            else _checkedRepos.RemoveAll(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            BeginInvoke(UpdateRepoHint);
        };
        _repoAdd.Click += (_, _) =>
        {
            var n = _repoManual.Text.Trim().TrimEnd('/');
            if (n.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) n = n[19..];
            if (n.Split('/') is not [{ Length: > 0 }, { Length: > 0 }]) { SetStatus("Type a repository as owner/name.", error: true); return; }
            if (!_checkedRepos.Contains(n, StringComparer.OrdinalIgnoreCase)) _checkedRepos.Add(n);
            _repoManual.Clear();
            FillRepos();
        };
        _save.Click += (_, _) => SaveAndClose();
    }

    // ================================================================ view <-> UI

    private void LoadView()
    {
        if (_current < 0 || _current >= _views.Count) return;
        var v = _views[_current];
        _loadingUi = true;
        _name.Text = v.Name;
        _deployEnv.Text = v.Ci?.DeployEnvironment ?? "production";
        _checkedRepos.Clear();
        _checkedRepos.AddRange(v.Repos?.Names ?? []);
        _loadedColumns = null;
        FillAccounts(v.Account);
        _loadingUi = false;
        _ = LoadCatalogAsync(force: false, keepProject: true);
    }

    /// <summary>Writes the editor's state back into the current view.</summary>
    private void CommitCurrent()
    {
        if (_current < 0 || _current >= _views.Count) return;
        var v = _views[_current];

        v.Account = (_account.SelectedItem as GhLogin)?.Login ?? v.Account;

        if (_project.SelectedItem is ProjectRef p)
        {
            var same = v.Project is { } old && old.Owner.Equals(p.Owner, StringComparison.OrdinalIgnoreCase) && old.Number == p.Number;
            v.Project = new ProjectSource
            {
                OwnerType = p.OwnerType,
                Owner = p.Owner,
                Number = p.Number,
                StatusField = same ? v.Project!.StatusField : "Status",
                IncludeDrafts = !same || v.Project!.IncludeDrafts,
                ActiveStatuses = _loadedColumns is not null
                    ? _columns.CheckedItems.Cast<string>().ToList()
                    : same ? v.Project!.ActiveStatuses : [],
            };
        }
        else if (_project.SelectedItem is string s && s == NoProject)
        {
            v.Project = null;
        }

        v.Repos = _checkedRepos.Count == 0 ? null : new RepoSource
        {
            Names = [.. _checkedRepos],
            CommitDays = v.Repos?.CommitDays ?? 14,
            IncludePullRequests = v.Repos?.IncludePullRequests ?? true,
            IncludeAssignedIssues = v.Repos?.IncludeAssignedIssues ?? true,
            BlockedLabels = v.Repos?.BlockedLabels ?? ["blocked"],
        };
        v.Ci = new CiOptions { Enabled = v.Ci?.Enabled ?? true, DeployEnvironment = _deployEnv.Text.Trim() };

        var name = _name.Text.Trim();
        if (name.Length == 0)
            name = v.Project is { } vp && _project.SelectedItem is ProjectRef pr ? pr.Title : v.Repos?.Names.FirstOrDefault() ?? "View";
        v.Name = UniqueName(name, except: v);
    }

    private void FillAccounts(string? select)
    {
        var was = _loadingUi;
        _loadingUi = true;
        _account.Items.Clear();
        foreach (var l in _logins) _account.Items.Add(l);
        if (select is not null && _logins.All(l => !l.Login.Equals(select, StringComparison.OrdinalIgnoreCase)))
            _account.Items.Add(new GhLogin(select, false)); // configured but not logged in: keep it visible
        var match = _account.Items.Cast<GhLogin>().FirstOrDefault(l => l.Login.Equals(select, StringComparison.OrdinalIgnoreCase))
                    ?? _account.Items.Cast<GhLogin>().FirstOrDefault(l => l.Active)
                    ?? _account.Items.Cast<GhLogin>().FirstOrDefault();
        _account.SelectedItem = match;
        _loadingUi = was;
    }

    // ================================================================ catalog loading

    private async Task LoadCatalogAsync(bool force, bool keepProject)
    {
        if (_account.SelectedItem is not GhLogin login) return;
        var version = ++_loadVersion;
        var view = _current >= 0 ? _views[_current] : null;

        if (force || !_catalog.ContainsKey(login.Login))
        {
            SetStatus($"Loading boards and repositories for {login.Login}…");
            _project.Enabled = _repos.Enabled = false;
            try
            {
                var token = await GitHubCatalog.TokenAsync(login.Login);
                var projectsTask = GitHubCatalog.ListProjectsAsync(token);
                var reposTask = GitHubCatalog.ListReposAsync(token);
                var (projects, note) = await projectsTask;
                _catalog[login.Login] = (projects, note, await reposTask);
            }
            catch (Exception ex) when (ex is GitHubException or ConfigException)
            {
                if (version == _loadVersion) SetStatus(ex.Message, error: true);
                _catalog[login.Login] = ([], null, []);
            }
            finally
            {
                _project.Enabled = _repos.Enabled = true;
            }
        }
        if (version != _loadVersion) return; // a newer load started meanwhile

        var (list, projNote, repos) = _catalog[login.Login];
        _fetchedRepos = repos;

        _loadingUi = true;
        _project.Items.Clear();
        _project.Items.Add(NoProject);
        foreach (var p in list) _project.Items.Add(p);
        ProjectRef? select = null;
        if (keepProject && view?.Project is { } vp)
        {
            select = list.FirstOrDefault(p => p.Owner.Equals(vp.Owner, StringComparison.OrdinalIgnoreCase) && p.Number == vp.Number);
            if (select is null)
            {
                select = new ProjectRef(vp.OwnerType, vp.Owner, vp.Number, $"{vp.Owner} board", false);
                _project.Items.Add(select); // configured but not visible to this account
            }
        }
        _project.SelectedItem = (object?)select ?? NoProject;
        _loadingUi = false;

        FillRepos();
        SetStatus(projNote ?? $"{list.Count} board{(list.Count == 1 ? "" : "s")} and {repos.Count} repositor{(repos.Count == 1 ? "y" : "ies")} available to {login.Login}.", error: projNote is not null);
        await LoadColumnsAsync(keepProject ? view?.Project : null);
    }

    private async Task LoadColumnsAsync(ProjectSource? existing)
    {
        _columns.Items.Clear();
        _loadedColumns = null;
        if (_project.SelectedItem is not ProjectRef p || _account.SelectedItem is not GhLogin login) return;

        var same = existing is not null && existing.Owner.Equals(p.Owner, StringComparison.OrdinalIgnoreCase) && existing.Number == p.Number;
        var field = same ? existing!.StatusField : "Status";
        try
        {
            var cols = await GitHubCatalog.ListColumnsAsync(await GitHubCatalog.TokenAsync(login.Login), p, field);
            if (!ReferenceEquals(_project.SelectedItem, p)) return;
            foreach (var c in cols)
            {
                var on = same
                    ? existing!.ActiveStatuses.Contains(c, StringComparer.OrdinalIgnoreCase)
                    : c.Contains("progress", StringComparison.OrdinalIgnoreCase) || c.Contains("review", StringComparison.OrdinalIgnoreCase) || c.Contains("block", StringComparison.OrdinalIgnoreCase);
                _columns.Items.Add(c, on);
            }
            _loadedColumns = cols;
            if (cols.Count == 0) SetStatus($"The board has no single-select \"{field}\" field.", error: true);
        }
        catch (Exception ex) when (ex is GitHubException or ConfigException)
        {
            SetStatus($"Couldn't read the board's columns: {ex.Message}", error: true);
        }
    }

    private void FillRepos()
    {
        var filter = _repoFilter.Text.Trim();
        var all = _checkedRepos.Concat(_fetchedRepos.Where(r => !_checkedRepos.Contains(r, StringComparer.OrdinalIgnoreCase)));
        _loadingUi = true;
        _repos.BeginUpdate();
        _repos.Items.Clear();
        foreach (var r in all.Where(r => filter.Length == 0 || r.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            _repos.Items.Add(r, _checkedRepos.Contains(r, StringComparer.OrdinalIgnoreCase));
        _repos.EndUpdate();
        _loadingUi = false;
        UpdateRepoHint();
    }

    private void UpdateRepoHint() =>
        _repoHint.Text = _checkedRepos.Count == 0
            ? "Only checked repos are used. The first one checked gets the CI/CD section."
            : $"{_checkedRepos.Count} checked. CI/CD shows for {_checkedRepos[0]}.";

    // ================================================================ save

    private void SaveAndClose()
    {
        CommitCurrent();
        foreach (var v in _views)
        {
            string? problem = null;
            if (v.Project is null && v.Repos is null) problem = "pick a board or at least one repository";
            else if (v.Project is { ActiveStatuses.Count: 0 }) problem = "check at least one active column for the board";
            if (problem is null) continue;
            _viewList.SelectedIndex = _views.IndexOf(v);
            SetStatus($"\"{v.Name}\": {problem}.", error: true);
            return;
        }

        try
        {
            AppConfig.Save(_views,
                new NotificationOptions { MainFailed = _toastMain.Checked, ReviewRequested = _toastReview.Checked },
                (int)_poll.Value, _file);
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't save: {ex.Message}", error: true);
            return;
        }
        Saved?.Invoke(_views[Math.Max(0, _current)].Name);
        Close();
    }

    // ================================================================ helpers

    private void RefreshViewList()
    {
        _loadingUi = true;
        var sel = _viewList.SelectedIndex;
        _viewList.Items.Clear();
        foreach (var v in _views) _viewList.Items.Add(string.IsNullOrWhiteSpace(v.Name) ? "(unnamed)" : v.Name);
        if (sel >= 0 && sel < _views.Count) _viewList.SelectedIndex = sel;
        _removeView.Enabled = _views.Count > 0;
        _loadingUi = false;
    }

    private string UniqueName(string name, ViewConfig? except = null)
    {
        var candidate = name;
        for (var i = 2; _views.Any(v => v != except && v.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)); i++)
            candidate = $"{name} {i}";
        return candidate;
    }

    private void SetStatus(string text, bool error = false)
    {
        _status.Text = text;
        _status.ForeColor = error ? Color.Firebrick : SystemColors.GrayText;
    }

    /// <summary>Views from the file; an old-style config (top-level project/repos) becomes one view.</summary>
    private static List<ViewConfig> CloneViews(AppConfig? file)
    {
        if (file is null) return [new ViewConfig { Name = "New view" }];
        var json = System.Text.Json.JsonSerializer.Serialize(file.Views);
        var views = System.Text.Json.JsonSerializer.Deserialize<List<ViewConfig>>(json, AppConfig.JsonOptions) ?? [];
        if (views.Count == 0 && (file.Project is not null || file.Repos is not null))
        {
            var owner = file.Project?.Owner ?? file.Repos?.Names.FirstOrDefault()?.Split('/')[0];
            views.Add(new ViewConfig
            {
                Name = file.Project is { } p ? $"{p.Owner} #{p.Number}" : "Default",
                Account = file.AccountFor(owner),
                Project = file.Project,
                Repos = file.Repos,
                Ci = file.Ci,
            });
        }
        if (views.Count == 0) views.Add(new ViewConfig { Name = "New view" });
        return views;
    }
}
