namespace GhTray;

public sealed record Toast(string Title, string Text, string? Url, bool IsError);

/// <summary>
/// Decides which notifications a new snapshot deserves, compared with the previous one:
/// the default branch going red, and new review requests. The first snapshot only seeds the memory.
/// Shared by the Windows app (balloon tips) and the Linux helper (JSON events for GNOME).
/// </summary>
public sealed class Notifier
{
    private CiInfo? _lastCi;
    private HashSet<string>? _knownReviews;

    /// <summary>Forget everything, e.g. after switching view, so nothing already waiting gets announced.</summary>
    public void Reset()
    {
        _lastCi = null;
        _knownReviews = null;
    }

    public List<Toast> Check(AppConfig cfg, Snapshot snap)
    {
        var toasts = new List<Toast>();

        if (snap.Ci is { } ci)
        {
            if (cfg.Notifications.MainFailed && _lastCi is { } prev && prev.Repo == ci.Repo
                && prev.MainState != CheckState.Failure && ci.MainState == CheckState.Failure)
            {
                var who = ci.MainAuthor is null ? "" : $" by {ci.MainAuthor}";
                var sha = ci.MainSha is { Length: >= 7 } s ? s[..7] : ci.MainSha;
                var failedRun = ci.Runs.FirstOrDefault(r => r.Branch == ci.DefaultBranch && r.State == CheckState.Failure);
                toasts.Add(new Toast($"{ci.Repo}: {ci.DefaultBranch} is failing", $"{sha}{who}: {ci.MainHeadline}",
                    failedRun?.Url ?? ci.ActionsUrl, IsError: true));
            }
            _lastCi = ci;
        }

        var current = snap.Reviews.Select(r => r.Url).ToHashSet();
        if (_knownReviews is not null && cfg.Notifications.ReviewRequested)
        {
            var fresh = snap.Reviews.Where(r => !_knownReviews.Contains(r.Url)).ToList();
            if (fresh.Count == 1)
                toasts.Add(new Toast("Review requested",
                    $"{fresh[0].Repo}#{fresh[0].Number} {fresh[0].Title}{(fresh[0].Author is { } a ? $" (by {a})" : "")}", fresh[0].Url, false));
            else if (fresh.Count > 1)
                toasts.Add(new Toast($"{fresh.Count} new review requests",
                    string.Join("\n", fresh.Take(3).Select(r => $"{r.Repo}#{r.Number} {r.Title}")), "https://github.com/pulls/review-requested", false));
        }
        _knownReviews = current;
        return toasts;
    }
}
