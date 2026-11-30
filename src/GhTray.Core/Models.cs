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
}

public sealed record CiRun(string Name, string Branch, CheckState State, bool Running, DateTimeOffset When, TimeSpan? Duration, string? Actor, string Url)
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
    DeployInfo? Deploy)
{
    public string ActionsUrl => $"{RepoUrl}/actions";
}

/// <summary>What the last change check saw. Replace it when the view changes.</summary>
public sealed class ChangeTracker
{
    public Dictionary<string, string> Etags { get; } = [];
    public string? BoardStamp { get; set; }
}

public sealed record ReviewRequest(string Repo, int Number, string Title, string Url, string? Author);

public sealed record Snapshot(
    string Title,
    string? BoardUrl,
    IReadOnlyList<Person> People,
    CiInfo? Ci,
    IReadOnlyList<ReviewRequest> Reviews,
    string? Viewer,
    DateTime FetchedAt,
    IReadOnlyList<string> Warnings)
{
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
