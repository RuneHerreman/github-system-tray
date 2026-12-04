#if DEBUG
namespace GhTray;

/// <summary>
/// Debug aid: <c>GhTray.exe --screenshot &lt;folder&gt; [--live]</c> renders the flyout to PNG files for the states in
/// design/flyout (typical, main failing, big team, light + approved PR + failed refresh, sign-in expired, loading),
/// and with --live also for the current view's real data. Runs beside a normal GhTray instance.
/// </summary>
internal static class Screenshots
{
    private const string Repo = "howest-ti-sep/2026-sep-group-6-seal-code";
    private const string RepoUrl = "https://github.com/" + Repo;
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    public static void Run(string dir, bool live)
    {
        Directory.CreateDirectory(dir);
        var now = DateTime.Now;
        Save(dir, "a-typical", Typical(), null, false, now);
        Save(dir, "a-typical-expanded", Typical(), null, false, now, expand: "mats-vdb");
        Save(dir, "b-main-failing", MainFailing(), null, false, now);
        Save(dir, "c-big-team", BigTeam(), null, false, now, pinned: true);
        Theme.Forced = Theme.Light;
        Save(dir, "d-light-refresh-failed", ReadyToMerge(), "GitHub did not answer within 30 s.", true, now.AddMinutes(-9));
        Theme.Forced = null;
        Save(dir, "e-sign-in", null, "Bad credentials: the GitHub token was rejected (401).", true, null);
        Save(dir, "f-loading", null, null, false, null);

        if (live)
        {
            var state = AppState.Load();
            var folder = Task.Run(() => RepoFolder.DetectAsync(state.RepoFolder)).GetAwaiter().GetResult();
            var cfg = AppConfig.Load(folder?.Repo, state.ActiveView);
            var snap = Task.Run(() => new GitHubClient(cfg).FetchAsync(folder)).GetAwaiter().GetResult();
            // first pass starts the avatar downloads; pump messages so they land, then render again
            Save(dir, "live", snap, null, false, DateTime.Now, viewName: cfg.Name);
            var until = DateTime.Now.AddSeconds(4);
            while (DateTime.Now < until) { Application.DoEvents(); Thread.Sleep(50); }
            Save(dir, "live", snap, snap.Warnings.FirstOrDefault(), false, DateTime.Now, viewName: cfg.Name);
        }
    }

    private static void Save(string dir, string name, Snapshot? snap, string? error, bool failed, DateTime? lastOk,
        bool pinned = false, string? expand = null, string? viewName = "School project")
    {
        using var form = new PopupForm { ViewName = viewName };
        if (expand is not null) form.Expand(expand);
        form.SetData(snap, error, failed, lastOk);
        using var bmp = form.RenderForScreenshot(pinned);
        bmp.Save(Path.Combine(dir, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        Console.WriteLine(Path.Combine(dir, name + ".png"));
    }

    // ---------------------------------------------------------------- sample data

    private static WorkItem Issue(int n, string title, double daysAgo, WorkStatus status, string who, PrInfo? pr = null) =>
        new(ItemKind.Issue, status, $"{Repo}#{n}", title, $"{RepoUrl}/issues/{n}", Now.AddDays(-daysAgo), pr, [who]);

    private static WorkItem Pr(int n, string title, double daysAgo, WorkStatus status, string who, ChecksSummary checks) =>
        new(ItemKind.PullRequest, status, $"{Repo}#{n}", title, $"{RepoUrl}/pull/{n}", Now.AddDays(-daysAgo),
            new PrInfo(n, $"{RepoUrl}/pull/{n}", "branch-" + n, false, checks, Now.AddDays(-daysAgo)), [who]);

    private static Person P(string login, params WorkItem[] items)
    {
        var p = new Person { Login = login, LastActive = Now.AddDays(-1) };
        p.Items.AddRange(items);
        return p;
    }

    private static readonly ChecksSummary Passed = new(CheckState.Success, 4, 4, 0, 0);
    private static readonly ChecksSummary Running = new(CheckState.Pending, 4, 2, 0, 2);
    private static readonly ChecksSummary Failed = new(CheckState.Failure, 4, 3, 1, 0);

    private static CiInfo Ci(CheckState main, string? branch = null, CiRun? branchRun = null, FailedJob? job = null) =>
        new(Repo, RepoUrl, "main", main, "a1b2c3d4e5", main == CheckState.Failure ? "Crash-safe commit" : "Merge #53 crash-safe commit",
            "mats-vdb", [], branch, branchRun, null, Now.AddMinutes(main == CheckState.Failure ? -8 : -20),
            [CheckState.Success, CheckState.Success, CheckState.Failure, CheckState.Success, CheckState.Success, CheckState.Success,
             CheckState.Success, main], job);

    private static MyPr Mine(int n, string title, ReviewDecision d, ChecksSummary checks, string branch, bool conflict = false) =>
        new(Repo, n, title, $"{RepoUrl}/pull/{n}", branch, false, Now.AddHours(-1), d, conflict, checks,
            d == ReviewDecision.ChangesRequested ? "jonas-v" : null,
            d == ReviewDecision.ChangesRequested ? $"{RepoUrl}/pull/{n}#pullrequestreview-1" : null,
            d == ReviewDecision.ChangesRequested ? Now.AddHours(-1) : null,
            d == ReviewDecision.Approved ? "jonas-v" : null);

    private static Snapshot Typical() => new(Repo, $"{RepoUrl}/../projects/41",
        [
            P("mats-vdb",
                Issue(57, "Crash test: kill during commit", 1, WorkStatus.InProgress, "mats-vdb"),
                Issue(56, "Commit write order with in-flight ref", 1.2, WorkStatus.InProgress, "mats-vdb"),
                Issue(55, "seal write-tree, commit-tree, update-ref", 1.5, WorkStatus.InProgress, "mats-vdb"),
                Issue(54, "Crash-safe commit", 1.1, WorkStatus.InReview, "mats-vdb")),
            P("lena-d", Issue(49, "Tree diff for status", 6, WorkStatus.InProgress, "lena-d")),
            P("jonas-v", Pr(61, "Pack index reader", 0.2, WorkStatus.InReview, "jonas-v", Passed)),
            P("RuneHerreman", Pr(58, "Ref locking", 0.05, WorkStatus.InReview, "RuneHerreman", Running)),
        ],
        Ci(CheckState.Success, "ref-locking", new CiRun("CI", "ref-locking", CheckState.Pending, true, Now.AddMinutes(-3), null, null, RepoUrl + "/actions/runs/2")),
        [new ReviewRequest(Repo, 61, "Pack index reader", $"{RepoUrl}/pull/61", "jonas-v", Now.AddHours(-5))],
        "RuneHerreman", DateTime.Now.AddSeconds(-12), [],
        [Mine(58, "Ref locking", ReviewDecision.ChangesRequested, Running, "ref-locking")],
        new MilestoneInfo("W2 – Snapshots & branches", RepoUrl + "/milestone/8", Now.AddDays(2), 14, 31));

    private static Snapshot MainFailing() => new(Repo, $"{RepoUrl}/../projects/41",
        [
            P("mats-vdb",
                Issue(57, "Crash test: kill during commit", 1, WorkStatus.InProgress, "mats-vdb"),
                Issue(56, "Commit write order with in-flight ref", 1.2, WorkStatus.InProgress, "mats-vdb")),
            P("lena-d", Issue(49, "Tree diff for status", 2, WorkStatus.Blocked, "lena-d")),
            P("jonas-v", Pr(61, "Pack index reader", 0.2, WorkStatus.InReview, "jonas-v", Failed)),
            P("RuneHerreman", Issue(60, "Packfile writer", 0.1, WorkStatus.InProgress, "RuneHerreman")),
        ],
        Ci(CheckState.Failure, "packfile-writer", new CiRun("CI", "packfile-writer", CheckState.Success, false, Now.AddHours(-1), TimeSpan.FromMinutes(2), null, RepoUrl + "/actions/runs/3"),
            new FailedJob("test (ubuntu-latest)", RepoUrl + "/actions/runs/1/job/2")),
        [], "RuneHerreman", DateTime.Now.AddSeconds(-12), [], []);

    private static Snapshot BigTeam()
    {
        string[] active = ["arne-k", "sara-b", "tom-w", "eva-v", "noor-m", "jef-d", "lotte-p", "kris-d"];
        string[] titles = ["Migrate CI to a matrix build across Windows, macOS and Linux", "Rate-limit login", "Session store cleanup",
            "Docs for the API", "Search endpoint", "Upload size limit", "Dark mode for admin", "Audit log export"];
        var people = active.Select((login, i) => i switch
        {
            0 => P(login, Pr(200 + i, titles[i], 0.3, WorkStatus.InReview, login, Failed)),
            1 => P(login, Issue(200 + i, titles[i], 1, WorkStatus.Blocked, login)),
            2 => P(login, Issue(200 + i, titles[i], 8, WorkStatus.InProgress, login)),
            3 or 4 => P(login, Pr(200 + i, titles[i], 0.5, WorkStatus.InReview, login, Passed)),
            _ => P(login, Issue(200 + i, titles[i], 0.4, WorkStatus.InProgress, login)),
        }).ToList();
        people.AddRange(new[] { "bram-v", "mira-r", "ines-h", "yusuf-s", "kato-l" }.Select(l => P(l)));
        return new Snapshot("howest-ti-sep/course-wide-monorepo", "https://github.com/howest-ti-sep/course-wide-monorepo", people,
            Ci(CheckState.Success) with { Repo = "howest-ti-sep/course-wide-monorepo", MainHeadline = "Bump deps" },
            [new ReviewRequest("howest-ti-sep/course-wide-monorepo", 212, "Auth middleware", "https://github.com/howest-ti-sep/course-wide-monorepo/pull/212", "noor-m", Now.AddHours(-2))],
            "RuneHerreman", DateTime.Now.AddSeconds(-8), [], []);
    }

    private static Snapshot ReadyToMerge() => new(Repo, $"{RepoUrl}/../projects/41",
        [
            P("lena-d", Issue(49, "Tree diff for status", 0.3, WorkStatus.InReview, "lena-d",
                new PrInfo(63, $"{RepoUrl}/pull/63", "tree-diff", false, Passed, Now))),
            P("mats-vdb",
                Issue(57, "Crash test: kill during commit", 1, WorkStatus.InProgress, "mats-vdb"),
                Issue(56, "Commit write order with in-flight ref", 1.2, WorkStatus.InProgress, "mats-vdb")),
            P("jonas-v", Pr(61, "Pack index reader", 0.2, WorkStatus.InReview, "jonas-v", Failed)),
            P("RuneHerreman", Pr(58, "Ref locking", 0.05, WorkStatus.InReview, "RuneHerreman", Passed)),
        ],
        Ci(CheckState.Success) with { MainHistory = Enumerable.Repeat(CheckState.Success, 8).ToList(), MainHeadline = "Fix tree sort order", MainAuthor = "lena-d" },
        [], "RuneHerreman", DateTime.Now.AddMinutes(-9), [],
        [Mine(58, "Ref locking", ReviewDecision.Approved, Passed, "ref-locking")]);
}
#endif
