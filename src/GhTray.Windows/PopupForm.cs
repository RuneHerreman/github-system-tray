using System.Runtime.InteropServices;

namespace GhTray;

/// <summary>
/// Borderless flyout shown above the taskbar. Hides itself as soon as it loses focus.
/// Layout, top to bottom (design/flyout/v4): header, main-failing alert, Needs you, Team, CI, footer.
/// </summary>
public sealed class PopupForm : Form
{
    private const int BaseWidth = 380;
    private const int MaxNeeds = 6;
    private const int CompactFrom = 8; // active people; from here on, Team rows take one line

    private readonly Panel _content = new() { Dock = DockStyle.Fill };
    private readonly ToolTip _tips = new() { InitialDelay = 500 };

    private Snapshot? _snapshot;
    private string? _error;
    private bool _refreshFailed;
    private DateTime? _lastSuccess;
    private Point? _anchor;
    private Theme _theme = Theme.Dark;
    private Metrics _m = null!;

    // what the user opened; survives refreshes
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private bool _showIdle;

    // keyboard focus over the rows
    private readonly List<ItemRow> _rows = [];
    private int _focus = -1;

    private GlyphButton? _updated;
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 10_000 };

    public DateTime LastHidden { get; private set; } = DateTime.MinValue;
    public event Action? RefreshRequested;
    public event Action? SettingsRequested;
    public event Action? SignInRequested;
    /// <summary>The footer's view button was clicked; show the view menu at this control.</summary>
    public event Action<Control>? ViewMenuRequested;

    /// <summary>Name of the active view, shown in the footer. Null hides the view button.</summary>
    public string? ViewName { get; set; }

    public PopupForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None; // sizes are scaled by hand via S()
        Font = new Font("Segoe UI", 9f);
        Padding = new Padding(1); // 1px border, painted via BackColor
        DoubleBuffered = true;
        Controls.Add(_content);
        Avatars.Loaded += () => { if (Visible) _content.Invalidate(true); };
        _watch.Tick += (_, _) => WatchForeground();
        _clock.Tick += (_, _) => UpdateFooterText();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOOLWINDOW = 0x80; // keep out of Alt+Tab
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int pref = 2; // DWMWCP_ROUND: Windows 11 rounded corners, ignored on Windows 10
        _ = DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
    }

    // Clicking the tray icon hands focus to Explorer, and Explorer can take it back
    // just after we open. So focus loss in the first moments after opening is ignored (we grab it again),
    // and "click elsewhere to close" is decided by watching the foreground window instead.
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(600);
    private DateTime _shownAt;
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 150 };

    /// <summary>Pinned: stays open when you click elsewhere (e.g. to take a screenshot). Close with the pin, Esc, or the tray icon.</summary>
    public bool Pinned { get; private set; }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (Pinned) return;
        if (DateTime.Now - _shownAt < Grace)
        {
            BeginInvoke(() => { if (Visible) ForceForeground(Handle); });
            return;
        }
        // Let the watcher decide: focus may have gone to a screenshot overlay, which shouldn't close us.
        BeginInvoke(WatchForeground);
    }

    private bool _capturing;           // a screenshot tool took focus while we were open
    private DateTime? _awaySince;      // when focus first went to some other window
    private bool _refocusedAfterCapture = true;

    private static readonly TimeSpan CaptureGrace = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan AwayDelay = TimeSpan.FromMilliseconds(350);

    private void WatchForeground()
    {
        if (!Visible || Pinned || DateTime.Now - _shownAt < Grace) return;
        var fg = GetForegroundWindow();
        if (fg == Handle || IsChildOrOwned(fg))
        {
            _capturing = false;
            _awaySince = null;
            return;
        }
        if (ScreenCapture.IsCaptureWindow(fg))
        {
            _capturing = true; // PrtScn / Win+Shift+S: stay open so we're in (and after) the screenshot
            _refocusedAfterCapture = false;
            _awaySince = null;
            return;
        }
        if (!_refocusedAfterCapture && (_capturing || ScreenCapture.RecentlyActive(CaptureGrace)))
        {
            // The snip is done (or cancelled) and focus landed somewhere else, possibly via the desktop or the
            // "snip saved" notification. Take focus back once instead of closing. If you then click another
            // app, the normal rule applies again.
            _capturing = false;
            _refocusedAfterCapture = true;
            _awaySince = null;
            ForceForeground(Handle);
            return;
        }
        // Only close once focus has stayed elsewhere for a moment, so passing windows don't close us.
        _awaySince ??= DateTime.Now;
        if (DateTime.Now - _awaySince.Value >= AwayDelay && !ScreenCapture.IsShellWindow(fg)) HidePopup();
        else if (DateTime.Now - _awaySince.Value >= AwayDelay * 3) HidePopup(); // clicked the taskbar/desktop
    }

    private bool IsChildOrOwned(IntPtr h)
    {
        // our own tooltips, menus etc. count as "still inside"
        GetWindowThreadProcessId(h, out var pid);
        return pid == Environment.ProcessId && h != IntPtr.Zero;
    }

    /// <summary>SetForegroundWindow from a background process is often refused; borrowing the foreground thread's input makes it stick.</summary>
    private static void ForceForeground(IntPtr h)
    {
        var fg = GetForegroundWindow();
        if (fg == h) return;
        var fgThread = GetWindowThreadProcessId(fg, out _);
        var me = GetCurrentThreadId();
        var attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try
        {
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally
        {
            if (attached) AttachThreadInput(me, fgThread, false);
        }
    }

    // ================================================================ keyboard

    /// <summary>Esc closes; Up/Down move over the rows, Enter opens, Right/Left expand and collapse.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape:
                HidePopup();
                return true;
            case Keys.Down or Keys.Up when _rows.Count > 0:
                var step = keyData == Keys.Down ? 1 : -1;
                SetFocus(_focus < 0 ? (step > 0 ? 0 : _rows.Count - 1) : Math.Clamp(_focus + step, 0, _rows.Count - 1));
                return true;
            case Keys.Enter or Keys.Space when _focus >= 0 && _focus < _rows.Count:
                _rows[_focus].Activate();
                return true;
            case Keys.Right or Keys.Left when _focus >= 0 && _focus < _rows.Count && _rows[_focus].CanExpand:
                if (_rows[_focus].Expanded == (keyData == Keys.Left)) _rows[_focus].Toggle();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void SetFocus(int i)
    {
        if (_focus >= 0 && _focus < _rows.Count) { _rows[_focus].KeyFocus = false; _rows[_focus].Invalidate(); }
        _focus = i;
        if (i < 0 || i >= _rows.Count) return;
        _rows[i].KeyFocus = true;
        _rows[i].Invalidate();
        _content.ScrollControlIntoView(_rows[i]);
    }

    // ================================================================ show / hide

    public void HidePopup()
    {
        if (!Visible) return;
        _watch.Stop();
        _clock.Stop();
        _capturing = false;
        _awaySince = null;
        _refocusedAfterCapture = true;
        Pinned = false; // a fresh open always starts unpinned
        _focus = -1;
        Hide();
        LastHidden = DateTime.Now;
    }

    /// <param name="refreshFailed">The last refresh failed: <paramref name="snapshot"/> is older data, kept on screen.</param>
    public void SetData(Snapshot? snapshot, string? error, bool refreshFailed, DateTime? lastSuccess)
    {
        _snapshot = snapshot;
        _error = error;
        _refreshFailed = refreshFailed;
        _lastSuccess = lastSuccess;
        if (Visible) Rebuild();
    }

    /// <param name="anchor">Bottom-centre point to open above; null = bottom-right corner, above the tray.</param>
    public void ShowAnchored(Point? anchor = null)
    {
        _anchor = anchor;
        _focus = -1;
        Rebuild();
        _shownAt = DateTime.Now;
        Show();
        ForceForeground(Handle);
        Activate();
        _watch.Start();
        _clock.Start();
    }

#if DEBUG
    /// <summary>Renders the flyout as it would look when opened (debug builds only: --screenshot).</summary>
    internal Bitmap RenderForScreenshot(bool pinned = false)
    {
        Pinned = pinned;
        Rebuild();
        Location = new Point(-20000, -20000); // children only paint while the form is shown: show it off-screen
        Show();
        UpdateFooterText();
        Application.DoEvents();
        var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(Point.Empty, Size));
        Hide();
        return bmp;
    }

    internal void Expand(string login) => _expanded.Add(login);
#endif

    private int S(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    // ================================================================ layout

    private int _pad, _inner, _y, _footerY;

    private void Rebuild()
    {
        _theme = Theme.Current();
        _m = new Metrics(S, Font);
        var t = _theme;
        var area = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(Point.Empty);
        var width = S(BaseWidth);
        _pad = S(16);
        _inner = width - 2 - 2 * _pad;

        SuspendLayout();
        _content.SuspendLayout();
        BackColor = t.Border;
        _content.BackColor = t.Back;
        foreach (Control c in _content.Controls) c.Dispose();
        _content.Controls.Clear();
        _rows.Clear();
        _updated = null;

        _y = S(10);
        var s = _snapshot;
        Header(s);

        if (IsSignInError(_error)) SignInPanel();
        else if (s is null && _error is not null) ErrorPanel(_error);
        else if (s is null) Skeleton();
        else
        {
            if (_error is not null && !_refreshFailed) WarningRow(_error); // one source failed, the rest loaded
            if (s.Ci is { MainState: CheckState.Failure } failing) MainFailingRow(failing);
            NeedsYou(s);
            Team(s);
            Ci(s);
        }
        Footer(s);

        // ---- size + position
        var maxHeight = (int)(area.Height * 0.85);
        var height = Math.Min(_y + 2, maxHeight);
        _content.AutoScroll = _y + 2 > maxHeight;
        var margin = S(12);
        int x;
        if (_anchor is { } a) x = Math.Clamp(a.X - width / 2, area.Left + margin, area.Right - width - margin);
        else x = area.Right - width - margin;
        Bounds = new Rectangle(x, area.Bottom - height - margin, width, height);

        _content.ResumeLayout(true);
        ResumeLayout(true);
        if (_focus >= _rows.Count) _focus = _rows.Count - 1;
        if (_focus >= 0) { _rows[_focus].KeyFocus = true; }
    }

    // ---------------------------------------------------------------- header

    private void Header(Snapshot? s)
    {
        var t = _theme;
        var (owner, name) = SplitTitle(s?.Title ?? ViewName ?? "GitHub");

        var settings = Button(Glyphs.Settings, t.Muted, "Settings");
        settings.Click += (_, _) => SettingsRequested?.Invoke();
        settings.Location = new Point(_pad + _inner - settings.Width + S(6), _y);
        var pin = Button(Pinned ? Glyphs.Pinned : Glyphs.Pin, Pinned ? t.Link : t.Muted,
            Pinned ? "Pinned: stays open when you click elsewhere. Click to unpin." : "Keep open when you click elsewhere");
        pin.Click += (_, _) => { Pinned = !Pinned; Rebuild(); if (!Pinned) ForceForeground(Handle); };
        pin.Location = new Point(settings.Left - pin.Width, _y);

        var title = new LinkLine(_m, t) { TextFont = _m.Title, PlainColor = t.Fore };
        title.Pieces.Add((name, null));
        title.SetBounds(_pad, _y + S(3), pin.Left - _pad - S(4), _m.Title.Height + S(4));
        _tips.SetToolTip(title, s?.Title ?? name);
        Add(title);
        _y += S(28);

        var sub = new LinkLine(_m, t);
        if (owner is not null) sub.Pieces.Add((owner, null));
        if (s?.BoardUrl is { Length: > 0 } url)
            sub.Pieces.Add((url.Contains("/projects/") ? "Board" : "Repository", url));
        if (s?.Milestone is { } ms)
        {
            // Shorten the title, not the numbers: "W2 – Snapshots & branches · 14/31 · 2d left".
            var msName = ms.Title.Length > 26 ? ms.Title[..25].TrimEnd() + "…" : ms.Title;
            var left = ms.DaysLeft == 0 ? "due today" : $"{ms.DaysLeft}d left";
            sub.Pieces.Add(($"{msName} · {ms.Closed}/{ms.Total} · {left}", ms.Url));
            _tips.SetToolTip(sub, string.Join(Environment.NewLine, ms.Title,
                $"{ms.Closed} of {ms.Total} issues and PRs closed · due {ms.DueOn.UtcDateTime:d MMMM} ({ms.LeftText})"));
        }
        if (sub.Pieces.Count > 0)
        {
            sub.SetBounds(_pad, _y - S(4), _inner, _m.Small.Height + S(4));
            Add(sub);
            _y = sub.Bottom;
        }
        _y += S(6);
    }

    /// <summary>"owner/repo" → (owner, repo). A board title stays whole.</summary>
    private static (string? Owner, string Name) SplitTitle(string title)
    {
        var i = title.IndexOf('/');
        return i > 0 && i < title.Length - 1 && !title.Contains(' ') ? (title[..i], title[(i + 1)..]) : (null, title);
    }

    // ---------------------------------------------------------------- alerts

    private void WarningRow(string message)
    {
        var row = NewRow();
        row.Glyph = Glyphs.Warning;
        row.GlyphColor = _theme.Fail;
        row.Line1 = message;
        row.Line1Color = _theme.Muted;
        _tips.SetToolTip(row, message);
        Place(row, S(28));
    }

    private void MainFailingRow(CiInfo ci)
    {
        var t = _theme;
        var row = NewRow();
        row.Tint = t.AlertBack;
        row.Glyph = Glyphs.Cross;
        row.GlyphColor = t.Fail;
        row.Line1 = ci.MainFailedJob is { } job ? $"{ci.DefaultBranch} failing · {job.Name}" : $"{ci.DefaultBranch} failing";
        row.Line2 = Join(ci.MainHeadline, ci.MainAuthor, ci.MainAt is { } at ? Ago.Format(at) : null);
        row.Status = "Open log";
        row.StatusColor = t.Link;
        row.Url = ci.MainFailedJob?.Url
                  ?? ci.Runs.FirstOrDefault(r => r.Branch == ci.DefaultBranch && r.State == CheckState.Failure)?.Url
                  ?? ci.MainRunsUrl;
        _tips.SetToolTip(row, "Opens the log of the job that failed");
        _y += S(4);
        Place(row, S(40), focusable: true);
    }

    // ---------------------------------------------------------------- needs you

    private void NeedsYou(Snapshot s)
    {
        var t = _theme;
        Section("Needs you");
        var needs = s.NeedsYou;
        if (needs.Count == 0)
        {
            var none = NewRow();
            none.Glyph = Glyphs.Check;
            none.GlyphColor = t.Ok;
            none.Line1 = "Nothing needs you";
            none.Line1Color = t.Muted;
            Place(none, S(28));
            return;
        }
        foreach (var n in needs.Take(MaxNeeds))
        {
            var row = NewRow();
            (row.Glyph, row.GlyphColor) = n.Kind switch
            {
                NeedKind.ChangesRequested => (Glyphs.Edit, t.Fail),
                NeedKind.ChecksFailed => (Glyphs.Cross, t.Fail),
                NeedKind.Conflict => (Glyphs.Warning, t.Fail),
                NeedKind.ReadyToMerge => (Glyphs.Check, t.Ok),
                _ => (Glyphs.Eye, t.Review),
            };
            row.Line1 = n.Title;
            row.Line2 = n.Detail;
            row.Status = ShortAgo(n.When);
            row.Url = n.Url;
            _tips.SetToolTip(row, $"{n.Title}\n{n.Detail}");
            Place(row, S(38), focusable: true);
        }
        if (needs.Count > MaxNeeds)
        {
            var more = NewRow();
            more.Line1 = $"{needs.Count - MaxNeeds} more";
            more.Line1Color = t.Link;
            more.Url = "https://github.com/pulls/review-requested";
            Place(more, S(26), focusable: true);
        }
    }

    // ---------------------------------------------------------------- team

    private void Team(Snapshot s)
    {
        var t = _theme;
        // Items already in Needs you (your own PRs) and review requests stay out of the Team list.
        var shown = s.NeedsYou.Select(n => n.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reviewUrls = s.Reviews.Select(r => r.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Hidden(WorkItem i) =>
            i.Url is { } u && shown.Contains(u) && !reviewUrls.Contains(u) || i.Pr?.Url is { } p && shown.Contains(p) && !reviewUrls.Contains(p);

        var people = s.People.Select(p => (Person: p, Items: p.Items.Where(i => !Hidden(i)).ToList())).ToList();
        var active = people.Where(x => x.Items.Count > 0)
            .Select(x => (x.Person, x.Items, Focus: x.Items.OrderBy(Attention.Of).ThenByDescending(i => i.UpdatedAt).First()))
            .OrderBy(x => x.Person.IsUnassigned ? 1 : 0)
            .ThenBy(x => Attention.Of(x.Focus))
            .ThenBy(x => x.Person.Login, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var idle = people.Where(x => x.Items.Count == 0 && !x.Person.IsUnassigned && x.Person.Items.Count == 0).Select(x => x.Person).ToList();
        if (active.Count == 0 && idle.Count == 0) return;

        var compact = active.Count >= CompactFrom;
        Section(compact ? $"Team · {active.Count} active" : "Team");

        foreach (var (person, items, focus) in active)
        {
            var level = Attention.Of(focus);
            var others = items.Where(i => i != focus).OrderBy(Attention.Of).ThenByDescending(i => i.UpdatedAt).ToList();
            var open = _expanded.Contains(person.Login);

            var row = NewRow();
            row.AvatarLogin = person.Login;
            row.AvatarUrl = person.AvatarUrl;
            row.Unassigned = person.IsUnassigned;
            if (compact)
            {
                row.Bold = Who(s, person);
                row.Line1 = focus.Title;
            }
            else
            {
                row.Line1 = focus.Title;
                row.Line2 = Join(Who(s, person), RefText(focus), Detail(s, focus, level, reviewUrls));
            }
            if (others.Count > 0)
            {
                row.Expander = $"+{others.Count} more";
                row.Expanded = open;
                row.ExpandClicked += () => { if (!_expanded.Remove(person.Login)) _expanded.Add(person.Login); BeginInvoke(Rebuild); };
            }
            SetStatus(row, focus, level);
            row.Url = ItemUrl(s, focus, level);
            _tips.SetToolTip(row, $"{person.Login}: {focus.Title}\n{focus.Ref}");
            Place(row, compact ? S(28) : S(38), focusable: true);

            if (!open) continue;
            foreach (var o in others)
            {
                var child = NewRow();
                child.Child = true;
                child.GlyphColor = LevelColor(Attention.Of(o));
                child.Line1 = o.Title;
                child.Status = o.Kind == ItemKind.Draft ? "draft" : "#" + o.Ref.Split('#').Last();
                child.Url = ItemUrl(s, o, Attention.Of(o));
                _tips.SetToolTip(child, $"{o.Ref}\n{o.Title}");
                Place(child, S(24), focusable: true);
            }
        }

        if (idle.Count > 0)
        {
            var names = idle.Take(3).Select(p => Who(s, p)).ToList();
            var row = NewRow();
            row.Glyph = Glyphs.People;
            row.GlyphColor = t.Muted;
            row.Line1 = $"Idle: {string.Join(", ", names)}{(idle.Count > 3 ? $" +{idle.Count - 3}" : "")}";
            row.Line1Color = t.Muted;
            row.Expander = "";
            row.Expanded = _showIdle;
            row.ExpandClicked += () => { _showIdle = !_showIdle; BeginInvoke(Rebuild); }; // rebuild after the click: it disposes this row
            _tips.SetToolTip(row, "People who committed recently but have nothing in progress");
            Place(row, S(28), focusable: true);

            if (_showIdle)
                foreach (var p in idle)
                {
                    var r = NewRow();
                    r.AvatarLogin = p.Login;
                    r.AvatarUrl = p.AvatarUrl;
                    r.Bold = Who(s, p);
                    r.Line1 = p.LastActive is { } la ? $"last commit {Ago.Format(la)}" : "no recent commits";
                    r.Line1Color = t.Muted;
                    r.Url = $"https://github.com/{p.Login}";
                    Place(r, S(28), focusable: true);
                }
        }
    }

    private void SetStatus(ItemRow row, WorkItem item, AttentionLevel level)
    {
        var t = _theme;
        switch (level)
        {
            case AttentionLevel.ChecksFailed:
                (row.StatusDot, row.Status, row.StatusColor) = (t.Fail, "Checks failed", t.Fail);
                break;
            case AttentionLevel.Blocked:
                (row.StatusDot, row.Status, row.StatusColor) = (t.Fail, "Blocked", t.Fail);
                break;
            case AttentionLevel.Stale:
                row.StatusGlyph = Glyphs.Clock;
                row.Status = $"{(int)(DateTimeOffset.Now - item.UpdatedAt).TotalDays}d";
                _tips.SetToolTip(row, $"No change for {(int)(DateTimeOffset.Now - item.UpdatedAt).TotalDays} days");
                break;
            case AttentionLevel.InReview:
                (row.StatusDot, row.Status) = (t.Review, "In review");
                break;
            default:
                (row.StatusDot, row.Status) = (t.Ok, "In progress");
                break;
        }
    }

    private Color LevelColor(AttentionLevel l) => l switch
    {
        AttentionLevel.ChecksFailed or AttentionLevel.Blocked => _theme.Fail,
        AttentionLevel.Stale => _theme.Muted,
        AttentionLevel.InReview => _theme.Review,
        _ => _theme.Ok,
    };

    /// <summary>The page a click should land on: the failing checks, else the item itself.</summary>
    private static string? ItemUrl(Snapshot s, WorkItem i, AttentionLevel level) =>
        level == AttentionLevel.ChecksFailed && i.Pr is { Url.Length: > 0 } pr ? pr.Url + "/checks" : i.Url ?? i.Pr?.Url ?? s.BoardUrl;

    private string RefText(WorkItem i)
    {
        if (i.Kind == ItemKind.Draft) return "board draft";
        var number = "#" + i.Ref.Split('#').Last();
        var where = SingleRepo ? number : $"{i.Ref.Split('/').Last().Split('#')[0]} {number}";
        return i.Kind == ItemKind.PullRequest ? "PR " + where : where;
    }

    private static string? Detail(Snapshot s, WorkItem i, AttentionLevel level, HashSet<string> reviewUrls)
    {
        var prUrl = i.Kind == ItemKind.PullRequest ? i.Url : i.Pr?.Url;
        if (level == AttentionLevel.ChecksFailed && i.Pr is { } p)
            return $"{(i.Kind == ItemKind.Issue ? $"PR #{p.Number}: " : "")}{p.Checks.Failed} of {p.Checks.Total} checks failed";
        if (prUrl is not null && reviewUrls.Contains(prUrl)) return "waiting on your review";
        if (i.Kind == ItemKind.Issue && i.Pr is { } linked) return $"PR #{linked.Number}{(linked.IsDraft ? " (draft)" : "")}";
        return null;
    }

    private bool SingleRepo => (_snapshot?.People ?? []).SelectMany(p => p.Items).Where(x => x.Kind != ItemKind.Draft)
        .Select(x => x.Ref.Split('#')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count() <= 1;

    private static string Who(Snapshot s, Person p) =>
        p.IsUnassigned ? "Not assigned" : string.Equals(p.Login, s.Viewer, StringComparison.OrdinalIgnoreCase) ? "You" : p.Login;

    // ---------------------------------------------------------------- CI

    private void Ci(Snapshot s)
    {
        if (s.Ci is not { } ci) return;
        var t = _theme;
        var failing = ci.MainState == CheckState.Failure; // already shown at the top

        // Your branch: only when it adds something. A branch whose PR is in Needs you is covered there.
        var shownBranches = (s.MyPrs ?? []).Where(p => s.NeedsYou.Any(n => n.Key == p.Url)).Select(p => p.Branch).ToHashSet();
        var branch = ci.CurrentBranch is { } b && !b.Equals(ci.DefaultBranch, StringComparison.OrdinalIgnoreCase) && !shownBranches.Contains(b) ? b : null;
        if (failing && branch is null && ci.Deploy is null) return;

        var header = Section("CI", failing ? null : ci.MainHistory, "All runs", ci.MainRunsUrl);
        if (!failing) _tips.SetToolTip(header, $"Last {ci.MainHistory?.Count ?? 0} commits on {ci.DefaultBranch}, oldest left");

        if (!failing)
        {
            var row = NewRow();
            (row.Glyph, row.GlyphColor, row.Line1) = ci.MainState switch
            {
                CheckState.Success => (Glyphs.Check, t.Ok, $"{ci.DefaultBranch} passing"),
                CheckState.Pending => (Glyphs.Sync, t.Run, $"{ci.DefaultBranch} running"),
                _ => ((char?)Glyphs.Check, t.Muted, $"{ci.DefaultBranch}: no checks"),
            };
            row.Line2 = Join(ci.MainHeadline, ci.MainAuthor) ?? "";
            row.Status = ShortAgo(ci.MainAt);
            row.Url = ci.MainState == CheckState.Pending ? ci.MainRunsUrl : ci.MainCommitUrl ?? ci.MainRunsUrl;
            _tips.SetToolTip(row, $"{(ci.MainSha is { Length: >= 7 } sha ? sha[..7] + " " : "")}{ci.MainHeadline}");
            Place(row, S(38), focusable: true);
        }

        if (branch is not null)
        {
            var run = ci.CurrentBranchRun;
            var pr = (s.MyPrs ?? []).FirstOrDefault(p => p.Branch == branch);
            var state = pr is { Checks.State: not CheckState.None } ? pr.Checks.State : run?.State ?? CheckState.None;
            var running = pr is { Checks.State: CheckState.Pending } || run is { Running: true };
            var row = NewRow();
            (row.Glyph, row.GlyphColor) = running ? (Glyphs.Sync, t.Run)
                : state == CheckState.Failure ? (Glyphs.Cross, t.Fail)
                : state == CheckState.Success ? (Glyphs.Check, t.Ok)
                : ((char?)Glyphs.Sync, t.Muted);
            row.Line1 = branch;
            var stateText = running ? "checks running"
                : state == CheckState.Failure ? (pr is { } f ? f.Checks.Describe() : "checks failed")
                : state == CheckState.Success ? "checks passed"
                : "no runs yet";
            row.Line2 = Join("Your branch", stateText, pr is null ? "no PR yet" : $"PR #{pr.Number}");
            row.Status = run is null ? "" : ShortAgo(run.When);
            row.Url = pr is not null ? pr.Url + "/checks"
                : run?.Url ?? $"{ci.RepoUrl}/compare/{ci.DefaultBranch}...{Uri.EscapeDataString(branch)}";
            _tips.SetToolTip(row, pr is null && run is null ? "Opens a compare page to start a PR" : branch);
            Place(row, S(38), focusable: true);
        }

        if (ci.Deploy is { } dep)
        {
            var row = NewRow();
            row.Glyph = Glyphs.Deploy;
            row.GlyphColor = t.Muted;
            row.Line1 = $"{dep.Environment} {dep.Sha}";
            row.Line2 = $"Deployed {Ago.Format(dep.When)}";
            row.Status = dep.Behind switch { null => "", 0 => "up to date", 1 => "1 commit behind", var n => $"{n} commits behind" };
            row.Url = dep.Behind > 0 ? $"{ci.RepoUrl}/compare/{dep.Sha}...{ci.DefaultBranch}" : dep.Url;
            Place(row, S(38), focusable: true);
        }
    }

    // ---------------------------------------------------------------- states without data

    private static bool IsSignInError(string? e) => e is not null &&
        (e.Contains("Bad credentials") || e.Contains("No GitHub token") || e.Contains("has no login for"));

    private void SignInPanel()
    {
        var t = _theme;
        _y += S(14);
        CenteredGlyph(Glyphs.Lock, t.Fore);
        CenteredText(_snapshot is null ? "Sign in to GitHub" : "Your GitHub sign-in expired", _m.Strong, t.Fore);
        CenteredText(_error ?? "", _m.Small, t.Muted, wrap: true);
        var btn = new GlyphButton(_m, t) { Text = "Sign in again", Filled = true };
        btn.Size = btn.Preferred();
        btn.Location = new Point(_pad + (_inner - btn.Width) / 2, _y + S(8));
        btn.Click += (_, _) => SignInRequested?.Invoke();
        _tips.SetToolTip(btn, "Opens a terminal with: gh auth login. Then click Retry below.");
        Add(btn);
        _y = btn.Bottom + S(18);
    }

    private void ErrorPanel(string error)
    {
        var t = _theme;
        _y += S(14);
        CenteredGlyph(Glyphs.Warning, t.Fail);
        CenteredText("Couldn't load GitHub data", _m.Strong, t.Fore);
        CenteredText(error, _m.Small, t.Muted, wrap: true);
        _y += S(12);
    }

    private void Skeleton()
    {
        float[][] shapes = [[0.7f, 0.45f], [0.6f, 0.5f]];
        Section("Needs you");
        foreach (var sh in shapes) PlaceSkeleton(sh);
        Section("Team");
        foreach (var sh in new[] { new[] { 0.65f, 0.4f }, [0.75f, 0.5f], [0.55f, 0.45f] }) PlaceSkeleton(sh);
        Section("CI");
        PlaceSkeleton([0.4f, 0.6f]);
    }

    private void PlaceSkeleton(float[] shape)
    {
        var sk = new SkeletonRow(_m, _theme, shape[0], shape[1]);
        sk.SetBounds(_pad - _m.Bleed, _y, _inner + 2 * _m.Bleed, S(38));
        Add(sk);
        _y = sk.Bottom;
    }

    private void CenteredGlyph(char glyph, Color color)
    {
        var l = new Label
        {
            Text = glyph.ToString(), Font = new Font(Glyphs.Family, 16f), ForeColor = color, BackColor = _theme.Back,
            TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false,
        };
        l.SetBounds(_pad, _y, _inner, S(30));
        Add(l);
        _y = l.Bottom + S(6);
    }

    private void CenteredText(string text, Font font, Color color, bool wrap = false)
    {
        var height = wrap
            ? TextRenderer.MeasureText(text, font, new Size(_inner, int.MaxValue), TextFormatFlags.WordBreak).Height + S(2)
            : font.Height + S(4);
        var l = new Label
        {
            Text = text, Font = font, ForeColor = color, BackColor = _theme.Back, TextAlign = ContentAlignment.TopCenter,
            AutoEllipsis = !wrap, UseMnemonic = false,
        };
        l.SetBounds(_pad, _y, _inner, Math.Min(height, S(80)));
        Add(l);
        _y = l.Bottom + S(2);
    }

    // ---------------------------------------------------------------- footer

    private void Footer(Snapshot? s)
    {
        var t = _theme;
        _y += S(6);
        var d = new Panel { BackColor = t.Divider };
        d.SetBounds(_pad, _y, _inner, 1);
        Add(d);
        _y += S(6);
        _footerY = _y;

        if (ViewName is { } view)
        {
            var vb = new GlyphButton(_m, t) { Text = $"View: {view}", Glyph = Glyphs.ChevronDown, GlyphAfter = true, GlyphColor = t.Muted, TextColor = t.Muted };
            vb.Size = vb.Preferred();
            vb.Location = new Point(_pad - S(6), _footerY);
            vb.Click += (_, _) => ViewMenuRequested?.Invoke(vb);
            _tips.SetToolTip(vb, "Switch view");
            Add(vb);
        }

        _updated = new GlyphButton(_m, t);
        _updated.Click += (_, _) => RefreshRequested?.Invoke();
        Add(_updated);
        UpdateFooterText();
        _y += S(22) + S(6);
    }

    /// <summary>"Updated 12s ago" ages while the flyout is open, so it's recomputed on a timer too.</summary>
    private void UpdateFooterText()
    {
        if (_updated is null) return;
        var t = _theme;
        if (_refreshFailed || (_snapshot is null && _error is not null))
        {
            var when = _lastSuccess is { } ls ? (ShortAgo(ls) is "now" ? " · just now" : $" · {ShortAgo(ls)} ago") : "";
            _updated.Text = $"Couldn't refresh{when} · Retry";
            _updated.Glyph = Glyphs.Warning;
            _updated.GlyphColor = t.Fail;
            _tips.SetToolTip(_updated, _error ?? "Retry now");
        }
        else if (_snapshot is { } s)
        {
            var age = DateTime.Now - s.FetchedAt;
            _updated.Text = age.TotalSeconds < 60 ? $"Updated {(int)Math.Max(1, age.TotalSeconds)}s ago" : $"Updated {Ago.Format(s.FetchedAt)}";
            _updated.Glyph = Glyphs.Refresh;
            _updated.GlyphColor = t.Muted;
            _tips.SetToolTip(_updated, "Refresh now");
        }
        else
        {
            _updated.Text = "Loading…";
            _updated.Glyph = Glyphs.Refresh;
            _updated.GlyphColor = t.Muted;
        }
        _updated.TextColor = t.Muted;
        _updated.Size = _updated.Preferred();
        _updated.Location = new Point(_pad + _inner - _updated.Width + S(6), _footerY);
        _updated.Invalidate();
    }

    // ================================================================ helpers

    private void Add(Control c) => _content.Controls.Add(c);

    private GlyphButton Button(char glyph, Color color, string tip)
    {
        var b = new GlyphButton(_m, _theme) { Glyph = glyph, GlyphColor = color };
        b.Size = b.Preferred();
        _tips.SetToolTip(b, tip);
        Add(b);
        return b;
    }

    private ItemRow NewRow() => new(_m, _theme);

    /// <summary>Rows reach <see cref="Metrics.Bleed"/> past the text column so their hover fill has room.</summary>
    private void Place(ItemRow row, int height, bool focusable = false)
    {
        row.SetBounds(_pad - _m.Bleed, _y, _inner + 2 * _m.Bleed, height);
        Add(row);
        if (focusable && (row.Url is not null || row.CanExpand)) _rows.Add(row);
        _y = row.Bottom;
    }

    private SectionHeader Section(string text, IReadOnlyList<CheckState>? strip = null, string? link = null, string? url = null)
    {
        _y += S(10);
        var h = new SectionHeader(_m, _theme) { Text = text, Strip = strip, LinkText = link, LinkUrl = url };
        h.SetBounds(_pad, _y, _inner, _m.Small.Height + S(6));
        Add(h);
        _y = h.Bottom + S(2);
        return h;
    }

    private static string? Join(params string?[] parts)
    {
        var p = parts.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        return p.Count == 0 ? null : string.Join(" · ", p);
    }

    /// <summary>"5h ago" → "5h": the right-hand column holds the age only.</summary>
    private static string ShortAgo(DateTimeOffset? when)
    {
        if (when is null) return "";
        var d = DateTimeOffset.Now - when.Value;
        if (d.TotalMinutes < 1) return "now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes}m";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}h";
        return $"{(int)d.TotalDays}d";
    }

    private static string ShortAgo(DateTime when) => ShortAgo(new DateTimeOffset(when));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool doAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
