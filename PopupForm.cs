using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GhTray;

/// <summary>Borderless popup shown above the tray. Hides itself as soon as it loses focus.</summary>
public sealed class PopupForm : Form
{
    private const int BaseWidth = 400;
    private const int Margin_ = 10;

    private readonly Panel _header = new() { Dock = DockStyle.Top };
    private readonly Label _title = new() { AutoSize = false, AutoEllipsis = true };
    private readonly Label _subtitle = new() { AutoSize = false, AutoEllipsis = true };
    private readonly Panel _body = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly ToolTip _tips = new() { InitialDelay = 600 };

    private Snapshot? _snapshot;
    private string? _error;
    private string? _boardUrl;

    public DateTime LastHidden { get; private set; } = DateTime.MinValue;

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

        _header.Controls.Add(_subtitle);
        _header.Controls.Add(_title);
        Controls.Add(_body);
        Controls.Add(_header);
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
        // Windows 11 rounded corners; silently ignored on Windows 10.
        int pref = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        HidePopup();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) HidePopup();
    }

    public void HidePopup()
    {
        if (!Visible) return;
        Hide();
        LastHidden = DateTime.Now;
    }

    public void SetData(Snapshot? snapshot, string? error)
    {
        _snapshot = snapshot;
        _error = error;
        _boardUrl = snapshot?.BoardUrl;
        if (Visible) Rebuild();
    }

    public void ShowAnchored()
    {
        Rebuild();
        Show();
        Activate();
        BringToFront();
    }

    private int S(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    private void Rebuild()
    {
        var theme = Theme.Current();
        var area = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(Point.Empty);
        var width = S(BaseWidth);
        var inner = width - 2; // border
        var pad = S(Margin_);

        SuspendLayout();
        BackColor = theme.Border;

        // ---- header
        _header.BackColor = theme.HeaderBack;
        _title.ForeColor = theme.Fore;
        _title.Font = new Font(Font.FontFamily, 10.5f, FontStyle.Bold);
        _title.Text = _snapshot?.Title ?? "GitHub";
        _title.SetBounds(pad, S(8), inner - 2 * pad, _title.Font.Height + S(2));

        var sub = _snapshot is null ? "Not loaded yet" : $"{_snapshot.ActiveCount} active · updated {_snapshot.FetchedAt:HH:mm}";
        if (_error is not null) sub = (_snapshot is null ? "" : $"updated {_snapshot.FetchedAt:HH:mm} · ") + "⚠ " + _error;
        _subtitle.Text = sub;
        _subtitle.ForeColor = _error is null ? theme.Muted : theme.Error;
        _subtitle.Font = Font;
        _tips.SetToolTip(_subtitle, _error ?? "");
        _subtitle.SetBounds(pad, _title.Bottom + S(2), inner - 2 * pad, Font.Height + S(2));
        _header.Height = _subtitle.Bottom + S(8);

        // ---- body
        _body.BackColor = theme.Back;
        foreach (Control c in _body.Controls) c.Dispose();
        _body.Controls.Clear();

        var y = S(6);
        var contentWidth = inner - 2 * pad - SystemInformation.VerticalScrollBarWidth;
        var groups = (_snapshot?.Items ?? [])
            .GroupBy(i => i.Person, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key == Snapshot.Unassigned ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (groups.Count == 0)
        {
            var empty = new Label
            {
                Text = _snapshot is not null ? "Nobody has anything in progress."
                     : _error is null ? "Loading…"
                     : "No data yet. Fix the problem above, then right-click › Refresh now.",
                ForeColor = theme.Muted,
                AutoSize = false,
            };
            empty.SetBounds(pad, y + S(6), contentWidth, Font.Height + S(4));
            _body.Controls.Add(empty);
            y = empty.Bottom + S(12);
        }

        var personFont = new Font(Font.FontFamily, 9f, FontStyle.Bold);
        foreach (var g in groups)
        {
            var person = new Label
            {
                Text = $"{g.Key}  ({g.Count()})",
                Font = personFont,
                ForeColor = theme.Fore,
                AutoSize = false,
            };
            person.SetBounds(pad, y + S(4), contentWidth, personFont.Height + S(2));
            _body.Controls.Add(person);
            y = person.Bottom + S(2);

            foreach (var item in g.OrderBy(i => i.Kind).ThenBy(i => i.Ref))
            {
                var kind = new Label
                {
                    Text = item.Kind switch
                    {
                        ItemKind.PullRequest => "PR",
                        ItemKind.Issue => "Issue",
                        ItemKind.Draft => "Draft",
                        _ => "Commits",
                    },
                    ForeColor = theme.Muted,
                    AutoSize = false,
                    Font = new Font(Font.FontFamily, 8f),
                    TextAlign = ContentAlignment.MiddleLeft,
                };
                var kindWidth = S(52);
                var rowHeight = Font.Height + S(4);
                kind.SetBounds(pad + S(8), y, kindWidth, rowHeight);

                var text = item.Kind == ItemKind.Draft ? item.Title : $"{item.Ref}  {item.Title}";
                var link = new LinkLabel
                {
                    Text = text,
                    AutoSize = false,
                    AutoEllipsis = true,
                    LinkBehavior = LinkBehavior.HoverUnderline,
                    LinkColor = theme.Link,
                    ActiveLinkColor = theme.Link,
                    VisitedLinkColor = theme.Link,
                    ForeColor = theme.Fore,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Tag = item.Url ?? _boardUrl,
                };
                link.SetBounds(kind.Right, y, contentWidth - kindWidth - S(8), rowHeight);
                link.LinkClicked += (_, _) => OpenUrl(link.Tag as string);
                _tips.SetToolTip(link, text);

                _body.Controls.Add(kind);
                _body.Controls.Add(link);
                y += rowHeight;
            }
            y += S(6);
        }

        // ---- size + position (bottom-right, above the taskbar)
        var maxBody = (int)(area.Height * 0.7) - _header.Height;
        var bodyHeight = Math.Min(y + S(4), maxBody);
        var height = _header.Height + bodyHeight + 2;
        Bounds = new Rectangle(area.Right - width - S(12), area.Bottom - height - S(12), width, height);

        ResumeLayout(true);
    }

    public static void OpenUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No default browser registered; nothing useful to do.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
