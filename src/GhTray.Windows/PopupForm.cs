using System.Runtime.InteropServices;

namespace GhTray;

/// <summary>Borderless flyout shown above the taskbar. Hides itself as soon as it loses focus.</summary>
public sealed class PopupForm : Form
{
    private const int BaseWidth = 380;
    private const int MaxCardExtras = 3;

    private readonly Panel _content = new() { Dock = DockStyle.Fill };
    private readonly ToolTip _tips = new() { InitialDelay = 500 };

    private Snapshot? _snapshot;
    private string? _error;
    private string? _selectedLogin;
    private Point? _anchor;
    private Theme _theme = Theme.Dark;

    // controls that change on hover
    private AvatarStrip? _strip;
    private CardPanel? _card;

    public DateTime LastHidden { get; private set; } = DateTime.MinValue;
    public event Action? RefreshRequested;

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
        Avatars.Loaded += () => { if (Visible) { _strip?.Invalidate(); } };
        _watch.Tick += (_, _) => WatchForeground();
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

    // Clicking the tray icon or the pill hands focus to Explorer, and Explorer can take it back
    // just after we open. So focus loss in the first moments after opening is ignored (we grab it again),
    // and "click elsewhere to close" is decided by watching the foreground window instead.
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(600);
    private DateTime _shownAt;
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 150 };

    /// <summary>Pinned: stays open when you click elsewhere (e.g. to take a screenshot). Close with the pin, Esc, or the tray/pill.</summary>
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
        // our own tooltips etc. count as "still inside"
        GetWindowThreadProcessId(h, out var pid);
        return pid == Environment.ProcessId && h != IntPtr.Zero && !IsTaskbarPill(h);
    }

    private static bool IsTaskbarPill(IntPtr h) => Control.FromHandle(h) is TaskbarPill;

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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) HidePopup();
    }

    public void HidePopup()
    {
        if (!Visible) return;
        _watch.Stop();
        _capturing = false;
        _awaySince = null;
        _refocusedAfterCapture = true;
        Pinned = false; // a fresh open always starts unpinned
        Hide();
        LastHidden = DateTime.Now;
    }

    public void SetData(Snapshot? snapshot, string? error)
    {
        _snapshot = snapshot;
        _error = error;
        if (Visible) Rebuild();
    }

    /// <param name="anchor">Bottom-centre point to open above (the taskbar pill); null = bottom-right corner.</param>
    public void ShowAnchored(Point? anchor = null)
    {
        _anchor = anchor;
        Rebuild();
        _shownAt = DateTime.Now;
        Show();
        ForceForeground(Handle);
        Activate();
        _watch.Start();
    }

    private int S(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    // ================================================================ layout

    private void Rebuild()
    {
        _theme = Theme.Current();
        var t = _theme;
        var area = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(Point.Empty);
        var width = S(BaseWidth);
        var pad = S(16);
        var inner = width - 2 - 2 * pad;
        var line = Font.Height + S(5);

        SuspendLayout();
        _content.SuspendLayout();
        BackColor = t.Border;
        _content.BackColor = t.Back;
        foreach (Control c in _content.Controls) c.Dispose();
        _content.Controls.Clear();
        _strip = null;
        _card = null;

        var y = S(14);
        var s = _snapshot;

        // ---- header
        var title = Row(s?.Title ?? "GitHub", t.Fore, null, bold: true);
        title.Font = new Font(Font.FontFamily, 11f, FontStyle.Bold);
        title.SetBounds(pad, y, inner - S(52), title.Font.Height + S(2));
        title.Url = s?.BoardUrl;
        Add(title);

        // icon buttons (Segoe MDL2 Assets ships with Windows 10/11)
        var icons = new Font("Segoe MDL2 Assets", 10f);
        var pin = Row(Pinned ? "" : "", Pinned ? t.Link : t.Muted, null);
        pin.Font = icons;
        pin.SetBounds(pad + inner - S(46), y + S(2), S(20), title.Height);
        pin.Cursor = Cursors.Hand;
        pin.Click += (_, _) => { Pinned = !Pinned; Rebuild(); if (!Pinned) ForceForeground(Handle); };
        _tips.SetToolTip(pin, Pinned ? "Unpin (close when clicking elsewhere)" : "Pin open (stay open when clicking elsewhere)");
        Add(pin);

        var refresh = Row("", t.Muted, null);
        refresh.Font = icons;
        refresh.SetBounds(pad + inner - S(18), y + S(2), S(20), title.Height);
        refresh.Cursor = Cursors.Hand;
        refresh.Click += (_, _) => RefreshRequested?.Invoke();
        _tips.SetToolTip(refresh, "Refresh now");
        Add(refresh);
        y = title.Bottom + S(2);

        string sub;
        if (s is null) sub = _error is null ? "Loading…" : "";
        else sub = $"{s.Contributors} contributor{(s.Contributors == 1 ? "" : "s")} · {s.ActivePeople} active · updated {s.FetchedAt:HH:mm}";
        if (sub.Length > 0)
        {
            var subRow = Row(sub, t.Muted, null);
            subRow.SetBounds(pad, y, inner, line);
            Add(subRow);
            y = subRow.Bottom;
        }
        if (_error is not null)
        {
            var err = Row("⚠ " + _error, t.Error, null);
            err.SetBounds(pad, y, inner, line);
            _tips.SetToolTip(err, _error);
            Add(err);
            y = err.Bottom;
        }
        y += S(10);

        // ---- faces + hover card
        // 3 rows of 7 faces; people are sorted active-first, so the idle ones get cut first
        var people = (s?.People ?? []).Take(21).ToList();
        if (people.Count > 0)
        {
            var sel = Math.Max(0, people.ToList().FindIndex(p => p.Login == _selectedLogin));
            _selectedLogin = people[sel].Login;

            _strip = new AvatarStrip { BackColor = t.Back, FaceSize = S(38), Gap = S(10), Width = inner + S(6) };
            _strip.Location = new Point(pad - S(3), y);
            _strip.SetPeople(people, sel);
            _strip.SelectionChanged += i => { _selectedLogin = people[i].Login; FillCard(people[i]); };
            _strip.FaceClicked += i => Shell.Open(people[i].Primary?.Url ?? (people[i].IsUnassigned ? s?.BoardUrl : $"https://github.com/{people[i].Login}"));
            Add(_strip);
            y = _strip.Bottom + S(8);

            var cardHeight = people.Max(CardHeight);
            _card = new CardPanel { Fill = t.Card, BackColor = t.Back, Radius = S(8) };
            _card.SetBounds(pad, y, inner, cardHeight);
            Add(_card);
            FillCard(people[sel]);
            y = _card.Bottom + S(12);
        }
        else if (s is not null)
        {
            var empty = Row("Nobody has anything in progress.", t.Muted, null);
            empty.SetBounds(pad, y, inner, line);
            Add(empty);
            y = empty.Bottom + S(12);
        }

        // ---- review requests
        if (s is { Reviews.Count: > 0 })
        {
            y = Divider(y, pad, inner);
            var head = Row($"Waiting for your review ({s.Reviews.Count})", t.Fore, null, bold: true);
            head.SetBounds(pad, y, inner, line);
            Add(head);
            y = head.Bottom + S(2);
            foreach (var r in s.Reviews.Take(4))
            {
                var row = Row($"{r.Repo}#{r.Number}  {r.Title}", t.Link, r.Url);
                row.RightText = r.Author ?? "";
                row.RightColor = t.Muted;
                row.SetBounds(pad, y, inner, line);
                Add(row);
                y = row.Bottom;
            }
            y += S(10);
        }

        // ---- CI/CD
        if (s?.Ci is { } ci)
        {
            y = Divider(y, pad, inner);
            var head = Row("CI/CD", t.Fore, ci.ActionsUrl, bold: true);
            head.SetBounds(pad, y, inner / 2, line);
            Add(head);

            var (mainText, mainColor) = ci.MainState switch
            {
                CheckState.Success => ($"{ci.DefaultBranch} passing", Avatars.CheckColor(CheckState.Success)),
                CheckState.Failure => ($"{ci.DefaultBranch} failing", Avatars.CheckColor(CheckState.Failure)),
                CheckState.Pending => ($"{ci.DefaultBranch} running", Avatars.CheckColor(CheckState.Pending)),
                _ => ($"{ci.DefaultBranch}: no checks", Avatars.CheckColor(CheckState.None)),
            };
            var pill = Pill(mainText, mainColor);
            pill.Location = new Point(pad + inner - pill.Width, y + (line - pill.Height) / 2);
            if (ci.MainHeadline is not null) _tips.SetToolTip(pill, $"{ci.MainSha?[..7]} {ci.MainHeadline} ({ci.MainAuthor})");
            Add(pill);
            y += Math.Max(line, pill.Height) + S(4);

            if (ci.CurrentBranch is { } branch)
            {
                var br = ci.CurrentBranchRun;
                var row = Row($"your branch · {branch}", t.Fore, br?.Url);
                row.Dot = Avatars.CheckColor(br?.State ?? CheckState.None);
                row.RightText = br is null ? "no runs" : br.Running ? "running" : br.State == CheckState.Failure ? "failed" : Ago.Format(br.When);
                row.RightColor = br?.State == CheckState.Failure ? Avatars.CheckColor(CheckState.Failure) : t.Muted;
                row.SetBounds(pad, y, inner, line);
                Add(row);
                y = row.Bottom;
            }

            foreach (var run in ci.Runs.Take(4))
            {
                var row = Row($"{run.Branch} · {run.Name}", t.Fore, run.Url);
                row.Dot = Avatars.CheckColor(run.State);
                row.RightText = run.Running ? "running"
                    : run.State == CheckState.Failure ? $"failed · {run.Actor}"
                    : $"{Ago.Format(run.When)}{(run.Duration is { } d ? " · " + Ago.Duration(d) : "")}";
                row.RightColor = run.State == CheckState.Failure ? Avatars.CheckColor(CheckState.Failure) : t.Muted;
                row.SetBounds(pad, y, inner, line);
                Add(row);
                y = row.Bottom;
            }
            if (ci.Runs.Count == 0 && ci.CurrentBranch is null)
            {
                var none = Row("No workflow runs", t.Muted, null);
                none.SetBounds(pad, y, inner, line);
                Add(none);
                y = none.Bottom;
            }

            if (ci.Deploy is { } dep)
            {
                y += S(4);
                var row = Row($"{dep.Environment} {dep.Sha} · {Ago.Format(dep.When)}", t.Fore, dep.Url);
                row.Dot = t.Muted;
                row.RightText = dep.Behind switch { null => "", 0 => "up to date", 1 => "1 commit behind", var n => $"{n} commits behind" };
                row.RightColor = dep.Behind > 0 ? Avatars.CheckColor(CheckState.Pending) : t.Muted;
                row.SetBounds(pad, y, inner, line);
                Add(row);
                y = row.Bottom;
            }
            y += S(12);
        }

        // ---- size + position
        var maxHeight = (int)(area.Height * 0.85);
        var height = Math.Min(y + 2, maxHeight);
        _content.AutoScroll = y + 2 > maxHeight;
        var margin = S(12);
        int x;
        if (_anchor is { } a) x = Math.Clamp(a.X - width / 2, area.Left + margin, area.Right - width - margin);
        else x = area.Right - width - margin;
        Bounds = new Rectangle(x, area.Bottom - height - margin, width, height);

        _content.ResumeLayout(true);
        ResumeLayout(true);
    }

    // ================================================================ hover card

    private int CardHeight(Person p) => S(10) * 2 + CardLines(p).Sum(l => l.Height + l.GapBefore);

    private sealed record CardLine(string Text, Color Color, string? Url, int Height,
        bool IsHeader = false, string Right = "", Color? Dot = null, Font? Font = null, bool Wrap = false, string? Tip = null, int GapBefore = 0);

    private Font? _titleFont, _smallFont;
    private Font TitleFont => _titleFont ??= new Font(Font.FontFamily, 9.75f, FontStyle.Bold);
    private Font SmallFont => _smallFont ??= new Font(Font.FontFamily, 8.25f);

    /// <summary>
    /// "howest-ti-sep/2026-sep-group-6-seal-code#146" → "2026-sep-group-6-seal-code #146",
    /// or just "#146" when everything in the view comes from one repository.
    /// </summary>
    private string ShortRef(WorkItem i)
    {
        if (i.Kind == ItemKind.Draft) return "draft";
        var singleRepo = (_snapshot?.People ?? []).SelectMany(p => p.Items).Where(x => x.Kind != ItemKind.Draft)
            .Select(x => x.Ref.Split('#')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count() <= 1;
        return singleRepo ? "#" + i.Ref.Split('#').Last() : i.Ref.Split('/').Last().Replace("#", " #");
    }

    private int CardTextWidth => S(BaseWidth) - 2 - 2 * S(16) - 2 * S(12);

    /// <summary>
    /// Card layout, top to bottom:
    ///   person ............ [status]
    ///   Issue title (bold, up to 2 lines)
    ///   repo #123 · issue · updated 2d ago
    ///   ● PR #151 · all checks passed
    ///   Also working on
    ///   ● Other title · repo #26
    /// </summary>
    private List<CardLine> CardLines(Person p)
    {
        var t = _theme;
        var line = Font.Height + S(5);
        var small = SmallFont.Height + S(5);
        var lines = new List<CardLine> { new(p.Login, t.Fore, $"https://github.com/{p.Login}", Font.Height + S(10), IsHeader: true) };

        if (p.Primary is not { } item)
        {
            lines.Add(new CardLine("No item in progress", t.Muted, null, line, GapBefore: S(4)));
            lines.Add(new CardLine(p.LastActive is { } la ? $"Last commit {Ago.Format(la)}" : "No recent commits", t.Muted, null, small, Font: SmallFont));
            return lines;
        }

        // title: what they're working on
        var titleHeight = TextRenderer.MeasureText(item.Title, TitleFont, new Size(CardTextWidth, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
        var titleLines = Math.Clamp((int)Math.Ceiling(titleHeight / (double)TitleFont.Height), 1, 2);
        lines.Add(new CardLine(item.Title, t.Fore, item.Url ?? _snapshot?.BoardUrl, titleLines * TitleFont.Height + S(6),
            Font: TitleFont, Wrap: true, Tip: $"{item.Ref}\n{item.Title}", GapBefore: S(4)));

        // where it lives
        var kind = item.Kind switch { ItemKind.PullRequest => "pull request", ItemKind.Draft => "board draft", _ => "issue" };
        var where = item.Kind == ItemKind.Draft ? kind : $"{ShortRef(item)} · {kind}";
        lines.Add(new CardLine($"{where} · updated {Ago.Format(item.UpdatedAt)}", t.Muted, null, small, Font: SmallFont, Tip: item.Ref));

        // linked / own PR and its checks
        if (item.Pr is { } info)
        {
            var label = item.Kind == ItemKind.PullRequest
                ? $"{(info.IsDraft ? "Draft · " : "")}{Capitalise(info.Checks.Describe())}"
                : $"PR #{info.Number}{(info.IsDraft ? " (draft)" : "")} · {info.Checks.Describe()}";
            lines.Add(new CardLine(label, t.Fore, info.Url, line, Dot: Avatars.CheckColor(info.Checks.State),
                Tip: info.Branch.Length > 0 ? $"branch {info.Branch}" : null, GapBefore: S(4)));
        }

        var others = p.Items.Where(i => i != item).OrderByDescending(i => i.UpdatedAt).ToList();
        if (others.Count > 0)
        {
            lines.Add(new CardLine("Also working on", t.Muted, null, small, Font: SmallFont, GapBefore: S(8)));
            foreach (var o in others.Take(MaxCardExtras))
                lines.Add(new CardLine(o.Title, t.Fore, o.Url ?? _snapshot?.BoardUrl, line, Dot: Avatars.StatusColor(o.Status),
                    Right: ShortRef(o).Split(' ').Last(), Tip: $"{o.Ref}\n{o.Title}"));
            if (others.Count > MaxCardExtras)
                lines.Add(new CardLine($"+{others.Count - MaxCardExtras} more", t.Muted, null, small, Font: SmallFont));
        }
        return lines;
    }

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private void FillCard(Person p)
    {
        if (_card is null) return;
        var t = _theme;
        _card.SuspendLayout();
        foreach (Control c in _card.Controls) c.Dispose();
        _card.Controls.Clear();

        var pad = S(12);
        var w = _card.Width - 2 * pad;
        var y = S(10);
        foreach (var l in CardLines(p))
        {
            y += l.GapBefore;
            var row = new RowControl
            {
                Text = l.Text, TextColor = l.Color, Url = l.Url, Bold = l.IsHeader, Font = l.Font ?? Font, Wrap = l.Wrap,
                BackColor = t.Card, Dot = l.Dot, RightText = l.Right, RightColor = t.Muted,
            };
            if (l.IsHeader)
            {
                // GitHub doesn't expose when an item entered its column, so no "· 2d" duration here.
                var status = p.IsUnassigned ? "Not assigned" : Avatars.StatusText(p.Status);
                var pill = Pill(status, p.IsUnassigned ? Avatars.StatusColor(WorkStatus.Idle) : Avatars.StatusColor(p.Status), t.Card);
                pill.Location = new Point(pad + w - pill.Width, y + (l.Height - pill.Height) / 2);
                _card.Controls.Add(pill);
                row.SetBounds(pad, y, w - pill.Width - S(8), l.Height);
                if (p.IsUnassigned) row.Url = null;
            }
            else
            {
                row.SetBounds(pad, y, w, l.Height);
            }
            _tips.SetToolTip(row, l.Tip ?? l.Text);
            _card.Controls.Add(row);
            y += l.Height;
        }
        _card.ResumeLayout(true);
        _card.Invalidate(true);
    }

    // ================================================================ helpers

    private void Add(Control c) => _content.Controls.Add(c);

    private RowControl Row(string text, Color color, string? url, bool bold = false) => new()
    {
        Text = text, TextColor = color, Url = url, Bold = bold, Font = Font, BackColor = _theme.Back, RightColor = _theme.Muted,
    };

    private PillControl Pill(string text, Color accent, Color? on = null)
    {
        var (back, fore) = _theme.Badge(accent);
        var p = new PillControl { Text = text, Fill = back, ForeColor = fore, BackColor = on ?? _theme.Back, Font = new Font(Font.FontFamily, 8.25f) };
        p.Size = p.Measure();
        return p;
    }

    private int Divider(int y, int pad, int inner)
    {
        var d = new Panel { BackColor = _theme.Divider };
        d.SetBounds(pad, y, inner, 1);
        Add(d);
        return y + S(10);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool doAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
