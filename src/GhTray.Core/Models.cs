namespace GhTray;

public enum ItemKind { Issue, PullRequest, Draft }

/// <summary>What a person is doing. Order matters: it's the sort order of faces.</summary>
public enum WorkStatus { InProgress, InReview, Blocked, Idle }

public enum CheckState { None, Success, Failure, Pending }

public sealed record ChecksSummary(CheckState State, int Total, int Passed, int Failed, int Pending)
{
    public static readonly ChecksSummary Empty = new(CheckState.None, 0, 0, 0, 0);

    public string Text => Describe();

    public string Describe() => State switch
    {
        CheckState.None => "no checks",
        CheckState.Success => Total > 0 ? "all checks passed" : "checks passed",
        CheckState.Failure => Failed > 0 ? $"{Failed} of {Total} checks failed" : "checks failed",
        _ => Total > 0 ? $"checks running {Passed}/{Total}" : "checks pending",
    };
}

public sealed record PrInfo(int Number, string Url, string Branch, bool IsDraft, ChecksSummary Checks, DateTimeOffset? LastCommitAt);

public sealed record WorkItem(
    ItemKind Kind,
    WorkStatus Status,
    string Ref,          // "owner/repo#123" or "draft"
    string Title,
    string? Url,
    DateTimeOffset UpdatedAt,
    PrInfo? Pr,          // the PR itself, or the open PR linked to an issue
    IReadOnlyList<string> Assignees)
{
    public string Key => Url ?? $"{Kind}:{Ref}:{Title}";
}

public sealed class Person
{
    public const string UnassignedLogin = "Unassigned";

    public required string Login { get; init; }
    public string? AvatarUrl { get; set; }

    /// <summary>Local copy of the avatar (set by the Linux helper for the GNOME extension).</summary>
    public string? AvatarPath { get; set; }
    public List<WorkItem> Items { get; } = [];
    public DateTimeOffset? LastActive { get; set; }

    public bool IsUnassigned => Login == UnassignedLogin;

    [System.Text.Json.Serialization.JsonIgnore]
    public WorkItem? Primary => Items.OrderByDescending(i => i.UpdatedAt).FirstOrDefault();
    public WorkStatus Status => Primary?.Status ?? WorkStatus.Idle;

    /// <summary>The item that most needs attention (failing before blocked before stale...), newest first within a level.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public WorkItem? Focus => Items.OrderBy(Attention.Of).ThenByDescending(i => i.UpdatedAt).FirstOrDefault();

    /// <summary>How much this person's work needs a look; the Team list sorts on it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AttentionLevel Level => Focus is { } f ? Attention.Of(f) : AttentionLevel.Idle;
}

/// <summary>Order matters: it's the sort order of the Team list (most urgent first).</summary>
public enum AttentionLevel { ChecksFailed, Blocked, Stale, InReview, InProgress, Idle }

public static class Attention
{
    /// <summary>An active item with no change for this long counts as stale.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(5);

    public static AttentionLevel Of(WorkItem i)
    {
        if (i.Pr is { IsDraft: false, Checks.State: CheckState.Failure }) return AttentionLevel.ChecksFailed;
        if (i.Status == WorkStatus.Blocked) return AttentionLevel.Blocked;
        if (DateTimeOffset.Now - i.UpdatedAt > StaleAfter) return AttentionLevel.Stale;
        return i.Status == WorkStatus.InReview ? AttentionLevel.InReview : AttentionLevel.InProgress;
    }
}

public sealed record CiRun(string Name, string Branch, CheckState State, bool Running, DateTimeOffset When, TimeSpan? Duration, string? Actor, string Url, long Id = 0)
{
    public double? DurationSeconds => Duration?.TotalSeconds;
}

public sealed record DeployInfo(string Environment, string Sha, DateTimeOffset When, int? Behind, string Url);

public sealed record CiInfo(
    string Repo,
    string RepoUrl,
    string DefaultBranch,
    CheckState MainState,
    string? MainSha,
    string? MainHeadline,
    string? MainAuthor,
    IReadOnlyList<CiRun> Runs,
    string? CurrentBranch,
    CiRun? CurrentBranchRun,
    DeployInfo? Deploy,
    DateTimeOffset? MainAt = null,
    IReadOnlyList<CheckState>? MainHistory = null,
    FailedJob? MainFailedJob = null)
{
    public string ActionsUrl => $"{RepoUrl}/actions";
    public string MainRunsUrl => $"{RepoUrl}/actions?query=branch%3A{Uri.EscapeDataString(DefaultBranch)}";
    public string? MainCommitUrl => MainSha is null ? null : $"{RepoUrl}/commit/{MainSha}";
}

/// <summary>The first failed job of a run, so a click can go straight to its log.</summary>
public sealed record FailedJob(string Name, string Url);

/// <summary>What the last change check saw. Replace it when the view changes.</summary>
public sealed class ChangeTracker
{
    public Dictionary<string, string> Etags { get; } = [];
    public string? BoardStamp { get; set; }
}

public sealed record ReviewRequest(string Repo, int Number, string Title, string Url, string? Author, DateTimeOffset? UpdatedAt = null);

/// <summary>The open milestone due next in the primary repository. Counts include issues and PRs, like GitHub's milestone page.</summary>
public sealed record MilestoneInfo(string Title, string Url, DateTimeOffset DueOn, int Closed, int Total)
{
    /// <summary>Whole days until the due date (GitHub stores it as midnight UTC of that day); 0 = due today.</summary>
    public int DaysLeft => (DueOn.UtcDateTime.Date - DateTime.UtcNow.Date).Days;

    public string LeftText => DaysLeft switch { 0 => "due today", 1 => "1 day left", var d => $"{d} days left" };
}

public enum ReviewDecision { None, ReviewRequired, Approved, ChangesRequested }

/// <summary>One of the viewer's own open PRs, with what it needs before it can merge.</summary>
public sealed record MyPr(
    string Repo,
    int Number,
    string Title,
    string Url,
    string Branch,
    bool IsDraft,
    DateTimeOffset UpdatedAt,
    ReviewDecision Decision,
    bool Conflicting,
    ChecksSummary Checks,
    string? ChangesBy,
    string? ChangesUrl,
    DateTimeOffset? ChangesAt,
    string? ApprovedBy);

public enum NeedKind { ChangesRequested, ChecksFailed, Conflict, Review, ReadyToMerge }

/// <summary>A row in "Needs you". <see cref="Key"/> is the PR's URL, to leave it out of the Team list.</summary>
public sealed record NeedItem(NeedKind Kind, string Title, string Detail, string Url, DateTimeOffset? When, string Key);

public sealed record Snapshot(
    string Title,
    string? BoardUrl,
    IReadOnlyList<Person> People,
    CiInfo? Ci,
    IReadOnlyList<ReviewRequest> Reviews,
    string? Viewer,
    DateTime FetchedAt,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<MyPr>? MyPrs = null,
    MilestoneInfo? Milestone = null)
{
    /// <summary>What needs the viewer: their own PRs that are stuck or ready, then review requests.</summary>
    public IReadOnlyList<NeedItem> NeedsYou => Needs.For(this);

    public int ActiveCount => People.SelectMany(p => p.Items).Select(i => i.Key).Distinct().Count();
    public int ActivePeople => People.Count(p => !p.IsUnassigned && p.Items.Count > 0);
    public int Contributors => People.Count(p => !p.IsUnassigned);
}

public static class Ago
{
    public static string Format(DateTimeOffset? when)
    {
        if (when is null) return "";
        var d = DateTimeOffset.Now - when.Value;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes}m ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}h ago";
        if (d.TotalDays < 2) return "yesterday";
        return $"{(int)d.TotalDays}d ago";
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m" : $"{(int)t.TotalMinutes}m{t.Seconds:00}s";
}

public static class Needs
{
    public static List<NeedItem> For(Snapshot s)
    {
        var list = new List<NeedItem>();
        foreach (var pr in s.MyPrs ?? [])
        {
            if (pr.IsDraft) continue; // drafts are still yours to finish; nothing is waiting on you yet
            var name = $"#{pr.Number} {pr.Title}";
            if (pr.Decision == ReviewDecision.ChangesRequested)
                list.Add(new NeedItem(NeedKind.ChangesRequested, name,
                    $"{pr.ChangesBy ?? "A reviewer"} requested changes{ChecksSuffix(pr.Checks)}",
                    pr.ChangesUrl ?? pr.Url, pr.ChangesAt ?? pr.UpdatedAt, pr.Url));
            else if (pr.Checks.State == CheckState.Failure)
                list.Add(new NeedItem(NeedKind.ChecksFailed, name, Capitalise(pr.Checks.Describe()), pr.Url + "/checks", pr.UpdatedAt, pr.Url));
            else if (pr.Conflicting)
                list.Add(new NeedItem(NeedKind.Conflict, name, "Merge conflict: update the branch", pr.Url, pr.UpdatedAt, pr.Url));
            else if (pr.Decision == ReviewDecision.Approved && pr.Checks.State is CheckState.Success or CheckState.None)
                list.Add(new NeedItem(NeedKind.ReadyToMerge, "Merge " + name,
                    $"Approved{(pr.ApprovedBy is { } a ? " by " + a : "")}{(pr.Checks.State == CheckState.Success ? " · all checks passed" : "")}",
                    pr.Url, pr.UpdatedAt, pr.Url));
        }
        foreach (var r in s.Reviews)
            list.Add(new NeedItem(NeedKind.Review, $"Review #{r.Number} {r.Title}",
                r.Author is { } a ? $"{a} asked you" : "Your review is requested", r.Url + "/files", r.UpdatedAt, r.Url));
        return list.OrderBy(n => n.Kind).ThenBy(n => n.When ?? DateTimeOffset.MaxValue).ToList();
    }

    private static string ChecksSuffix(ChecksSummary c) => c.State switch
    {
        CheckState.Failure => $" · {c.Failed} of {c.Total} checks failed",
        CheckState.Pending => c.Total > 0 ? $" · checks running, {c.Passed} of {c.Total} done" : " · checks running",
        _ => "",
    };

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
