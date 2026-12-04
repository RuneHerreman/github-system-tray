using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GhTray;

public sealed class GitHubException(string message) : Exception(message);

public sealed class GitHubClient
{
    private static readonly HttpClient Http = CreateHttp();
    private readonly AppConfig _cfg;
    private readonly Dictionary<string, Task<string>> _tokens = new(StringComparer.OrdinalIgnoreCase);

    public GitHubClient(AppConfig cfg) => _cfg = cfg;

    /// <summary>Token for an owner: its mapped gh account if listed in "accounts", else the default token. Cached per client.</summary>
    private Task<string> TokenForAsync(string? owner)
    {
        var account = _cfg.AccountFor(owner) ?? _cfg.Account;
        var key = account ?? "";
        lock (_tokens)
        {
            if (!_tokens.TryGetValue(key, out var t))
                _tokens[key] = t = account is null ? ResolveTokenAsync(_cfg) : AccountTokenAsync(account);
            return t;
        }
    }

    private static async Task<string> AccountTokenAsync(string login)
    {
        var (ok, output) = await Proc.RunAsync("gh", $"auth token --user {login}");
        if (ok && output.Length > 0) return output;
        throw new ConfigException($"GitHub CLI has no login for \"{login}\". Run: gh auth login");
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GhTray", "0.2"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    // ================================================================ token

    /// <summary>GITHUB_TOKEN, then GH_TOKEN, then config "token", then the GitHub CLI's token.</summary>
    public static async Task<string> ResolveTokenAsync(AppConfig cfg)
    {
        foreach (var name in new[] { "GITHUB_TOKEN", "GH_TOKEN" })
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        if (!string.IsNullOrWhiteSpace(cfg.Token)) return cfg.Token.Trim();

        var (ok, output) = await Proc.RunAsync("gh", "auth token");
        if (ok && output.Length > 0) return output;

        throw new ConfigException("No GitHub token. Set GITHUB_TOKEN or \"token\" in config.json.");
    }

    // ================================================================ fetch

    private sealed record RepoOutcome(string Name, RepoResult? Result, Exception? Error);

    /// <summary>
    /// Fetches every source. A source that fails (no access, missing scope, typo) becomes a warning,
    /// as long as at least one other source worked; if they all fail, the first error is thrown.
    /// </summary>
    public async Task<Snapshot> FetchAsync(RepoFolderInfo? folder)
    {
        var cfg = _cfg;
        var items = new List<WorkItem>();
        var avatars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lastActive = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        Exception? firstError = null;
        var succeeded = 0;
        string? title = null, boardUrl = null;

        void Fail(string what, Exception ex)
        {
            firstError ??= ex;
            warnings.Add($"{what}: {ex.Message}");
        }

        if (cfg.Project is { } p)
        {
            try
            {
                var projectItems = new List<WorkItem>();
                var (t, url) = await FetchProjectAsync(p, projectItems, avatars);
                items.AddRange(projectItems);
                title = t;
                boardUrl = url;
                succeeded++;
            }
            catch (Exception ex) when (ex is GitHubException or ConfigException)
            {
                Fail($"{p.Owner} project #{p.Number}", ex);
            }
        }

        CiInfo? ci = null;
        MilestoneInfo? milestone = null;
        if (cfg.Repos is { Names.Count: > 0 } r)
        {
            var primary = cfg.PrimaryRepo;
            var outcomes = await Task.WhenAll(r.Names.Select(async n =>
            {
                try
                {
                    return new RepoOutcome(n, await FetchRepoAsync(n, r, cfg.Ci, n.Equals(primary, StringComparison.OrdinalIgnoreCase)), null);
                }
                catch (Exception ex) when (ex is GitHubException or ConfigException)
                {
                    return new RepoOutcome(n, null, ex);
                }
            }));

            foreach (var o in outcomes)
            {
                if (o.Result is not { } res)
                {
                    Fail(o.Name, o.Error!);
                    continue;
                }
                succeeded++;
                items.AddRange(res.Items);
                foreach (var (k, v) in res.Avatars) avatars.TryAdd(k, v);
                foreach (var (k, v) in res.LastActive)
                    if (!lastActive.TryGetValue(k, out var cur) || v > cur) lastActive[k] = v;
                if (res.Ci is not null) ci = res.Ci;
                milestone ??= res.Milestone;
                boardUrl ??= res.Url;
            }
            title ??= r.Names.Count == 1 ? r.Names[0] : $"{r.Names.Count} repositories";

            if (ci is not null && cfg.Ci.Enabled)
            {
                try
                {
                    ci = await AddRunsAsync(ci, folder?.Repo.Equals(ci.Repo, StringComparison.OrdinalIgnoreCase) == true ? folder.Branch : null);
                }
                catch (GitHubException ex)
                {
                    warnings.Add($"CI runs: {ex.Message}");
                }
            }
        }

        if (succeeded == 0 && firstError is not null)
            throw firstError is GitHubException ? new GitHubException(warnings[0]) : new ConfigException(warnings[0]);

        // Review requests, once per account (each login only sees its own requests).
        string? viewer = null;
        var reviews = new List<ReviewRequest>();
        var mine = new List<MyPr>();
        var groups = (cfg.Repos?.Names ?? [])
            .GroupBy(n => cfg.AccountFor(n.Split('/')[0]) ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(g => (Owner: (string?)g.First().Split('/')[0], Repos: (List<string>?)g.ToList()))
            .ToList();
        if (groups.Count == 0) groups.Add((cfg.Project?.Owner, null));
        foreach (var (owner, repos) in groups)
        {
            try
            {
                var (v, list, own) = await FetchViewerAndReviewsAsync(owner, repos);
                if (cfg.AccountFor(owner) is null || viewer is null) viewer = v;
                reviews.AddRange(list.Where(x => reviews.All(y => y.Url != x.Url)));
                mine.AddRange(own.Where(x => mine.All(y => y.Url != x.Url)));
            }
            catch (Exception ex) when (ex is GitHubException or ConfigException)
            {
                warnings.Add($"Review requests: {ex.Message}");
            }
        }

        // ---- build people
        var people = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
        Person Get(string login) => people.TryGetValue(login, out var x) ? x : people[login] = new Person { Login = login };

        var seen = new HashSet<(string, string)>();
        foreach (var item in items) // board items come first, so they win de-duplication
        {
            IReadOnlyList<string> who = item.Assignees.Count > 0 ? item.Assignees : new[] { Person.UnassignedLogin };
            foreach (var login in who)
                if (seen.Add((login.ToLowerInvariant(), item.Key)))
                    Get(login).Items.Add(item);
        }
        foreach (var login in lastActive.Keys) Get(login); // idle contributors
        foreach (var person in people.Values)
        {
            if (avatars.TryGetValue(person.Login, out var a)) person.AvatarUrl = a;
            if (lastActive.TryGetValue(person.Login, out var la)) person.LastActive = la;
            var prCommit = person.Items.Select(i => i.Pr?.LastCommitAt).Where(d => d is not null).DefaultIfEmpty(null).Max();
            if (prCommit is not null && (person.LastActive is null || prCommit > person.LastActive)) person.LastActive = prCommit;
        }

        var ordered = people.Values
            .OrderBy(x => x.IsUnassigned ? 2 : x.Items.Count > 0 ? 0 : 1)
            .ThenBy(x => x.Login, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new Snapshot(title ?? "GitHub", boardUrl, ordered, ci, reviews, viewer, DateTime.Now, warnings, mine, milestone);
    }

    // ---------------------------------------------------------------- fragments

    private const string ChecksFragment = """
        fragment Checks on Commit {
          committedDate
          statusCheckRollup {
            state
            contexts(first: 1) {
              totalCount
              checkRunCountsByState { state count }
              statusContextCountsByState { state count }
            }
          }
        }
        """;

    private const string Fragments = ChecksFragment + """
        fragment PrFields on PullRequest {
          title number url updatedAt isDraft headRefName
          repository { nameWithOwner }
          labels(first: 10) { nodes { name } }
          author { login avatarUrl }
          assignees(first: 10) { nodes { login avatarUrl } }
          commits(last: 1) { nodes { commit { ...Checks } } }
        }
        fragment IssueFields on Issue {
          title number url updatedAt
          repository { nameWithOwner }
          labels(first: 10) { nodes { name } }
          assignees(first: 10) { nodes { login avatarUrl } }
          closedByPullRequestsReferences(first: 3) {
            nodes { number url isDraft headRefName commits(last: 1) { nodes { commit { ...Checks } } } }
          }
        }
        """;

    // ---------------------------------------------------------------- project board

    private const string ProjectQuery = """
        query($login: String!, $number: Int!, $status: String!, $cursor: String) {
          owner: __ROOT__(login: $login) {
            projectV2(number: $number) {
              title
              url
              items(first: 100, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  updatedAt
                  fieldValueByName(name: $status) {
                    ... on ProjectV2ItemFieldSingleSelectValue { name }
                  }
                  content {
                    __typename
                    ... on Issue       { ...IssueFields }
                    ... on PullRequest { ...PrFields }
                    ... on DraftIssue  { title updatedAt assignees(first: 10) { nodes { login avatarUrl } } }
                  }
                }
              }
            }
          }
        }
        """;

    private async Task<(string Title, string Url)> FetchProjectAsync(ProjectSource p, List<WorkItem> items, Dictionary<string, string> avatars)
    {
        var query = ProjectQuery.Replace("__ROOT__", p.OwnerType) + Fragments; // ownerType is validated
        var active = new HashSet<string>(p.ActiveStatuses, StringComparer.OrdinalIgnoreCase);
        string? cursor = null, title = null, url = null;

        for (var page = 0; page < 50; page++)
        {
            var data = await QueryAsync(p.Owner, query, new { login = p.Owner, number = p.Number, status = p.StatusField, cursor });

            var owner = data.Obj("owner") ?? throw new GitHubException($"No {p.OwnerType} named \"{p.Owner}\".");
            var project = owner.Obj("projectV2")
                ?? throw new GitHubException($"Project #{p.Number} not found for {p.Owner} (or the token lacks read:project).");

            title = project.Str("title");
            url = project.Str("url");
            var conn = project.GetProperty("items");

            foreach (var node in conn.GetProperty("nodes").EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                var statusName = node.Obj("fieldValueByName")?.Str("name");
                if (statusName is null || !active.Contains(statusName)) continue;
                var content = node.Obj("content");
                if (content is null) continue;

                var status = StatusFromColumn(statusName);
                var item = content.Value.Str("__typename") switch
                {
                    "Issue" => ParseIssue(content.Value, status, avatars, []),
                    "PullRequest" => ParsePr(content.Value, status, avatars, []),
                    "DraftIssue" when p.IncludeDrafts => ParseDraft(content.Value, status, avatars),
                    _ => null,
                };
                if (item is not null) items.Add(item);
            }

            var pageInfo = conn.GetProperty("pageInfo");
            if (!pageInfo.GetProperty("hasNextPage").GetBoolean()) break;
            cursor = pageInfo.Str("endCursor");
        }

        return (title ?? $"Project #{p.Number}", url ?? "");
    }

    private static WorkStatus StatusFromColumn(string name) =>
        name.Contains("review", StringComparison.OrdinalIgnoreCase) ? WorkStatus.InReview
        : name.Contains("block", StringComparison.OrdinalIgnoreCase) ? WorkStatus.Blocked
        : WorkStatus.InProgress;

    // ---------------------------------------------------------------- repositories

    private const string RepoQuery = """
        query($owner: String!, $name: String!, $prs: Boolean!, $issues: Boolean!, $history: Boolean!,
              $since: GitTimestamp, $deploy: Boolean!, $envs: [String!], $ci: Boolean!, $primary: Boolean!) {
          repository(owner: $owner, name: $name) {
            nameWithOwner
            url
            pullRequests(states: OPEN, first: 50, orderBy: { field: UPDATED_AT, direction: DESC }) @include(if: $prs) {
              nodes { ...PrFields }
            }
            issues(states: OPEN, first: 50, filterBy: { assignee: "*" }, orderBy: { field: UPDATED_AT, direction: DESC }) @include(if: $issues) {
              nodes { ...IssueFields }
            }
            defaultBranchRef {
              name
              target {
                ... on Commit {
                  oid
                  messageHeadline
                  author { user { login } name }
                  ...Checks
                  history(first: 100, since: $since) @include(if: $history) {
                    nodes { committedDate author { name user { login avatarUrl } } }
                  }
                  recent: history(first: 8) @include(if: $ci) {
                    nodes { statusCheckRollup { state } }
                  }
                }
              }
            }
            deployments(first: 1, environments: $envs, orderBy: { field: CREATED_AT, direction: DESC }) @include(if: $deploy) {
              nodes { commitOid createdAt }
            }
            milestones(states: OPEN, first: 20, orderBy: { field: DUE_DATE, direction: ASC }) @include(if: $primary) {
              nodes {
                title url dueOn
                openIssues: issues(states: OPEN) { totalCount }
                closedIssues: issues(states: CLOSED) { totalCount }
                openPrs: pullRequests(states: OPEN) { totalCount }
                closedPrs: pullRequests(states: [CLOSED, MERGED]) { totalCount }
              }
            }
          }
        }
        """;

    private sealed record RepoResult(string Url, List<WorkItem> Items, Dictionary<string, string> Avatars, Dictionary<string, DateTimeOffset> LastActive, CiInfo? Ci,
        MilestoneInfo? Milestone = null);

    private async Task<RepoResult> FetchRepoAsync(string fullName, RepoSource r, CiOptions ciOpts, bool isPrimary)
    {
        var parts = fullName.Split('/');
        var env = ciOpts.DeployEnvironment;
        var wantDeploy = isPrimary && ciOpts.Enabled && !string.IsNullOrWhiteSpace(env);
        var data = await QueryAsync(parts[0], RepoQuery + Fragments, new
        {
            owner = parts[0],
            name = parts[1],
            prs = r.IncludePullRequests,
            issues = r.IncludeAssignedIssues,
            history = r.CommitDays > 0,
            since = r.CommitDays > 0 ? DateTime.UtcNow.AddDays(-r.CommitDays).ToString("yyyy-MM-ddTHH:mm:ssZ") : null,
            deploy = wantDeploy,
            envs = wantDeploy ? new[] { env! } : null,
            ci = isPrimary && ciOpts.Enabled,
            primary = isPrimary,
        });

        var repo = data.Obj("repository") ?? throw new GitHubException($"Repository {fullName} not found (or no access).");
        var name = repo.Str("nameWithOwner") ?? fullName;
        var url = repo.Str("url") ?? $"https://github.com/{fullName}";
        var items = new List<WorkItem>();
        var avatars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lastActive = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var blocked = r.BlockedLabels;

        if (repo.Obj("pullRequests") is { } prs)
            foreach (var pr in prs.GetProperty("nodes").EnumerateArray())
                if (ParsePr(pr, null, avatars, blocked) is { } item) items.Add(item);

        if (repo.Obj("issues") is { } issues)
            foreach (var issue in issues.GetProperty("nodes").EnumerateArray())
                if (ParseIssue(issue, null, avatars, blocked) is { } item) items.Add(item);

        CiInfo? ci = null;
        if (repo.Obj("defaultBranchRef") is { } branch && branch.Obj("target") is { } head)
        {
            if (head.Obj("history") is { } history)
            {
                foreach (var c in history.GetProperty("nodes").EnumerateArray())
                {
                    var user = c.Obj("author")?.Obj("user");
                    if (user?.Str("login") is not { } login) continue;
                    if (user.Value.Str("avatarUrl") is { } av) avatars.TryAdd(login, av);
                    if (c.Date("committedDate") is { } d && (!lastActive.TryGetValue(login, out var cur) || d > cur))
                        lastActive[login] = d;
                }
            }

            if (isPrimary && ciOpts.Enabled)
            {
                var defaultBranch = branch.Str("name") ?? "main";
                DeployInfo? deploy = null;
                if (repo.Obj("deployments")?.GetProperty("nodes") is { } deps && deps.GetArrayLength() > 0)
                {
                    var dep = deps[0];
                    var sha = dep.Str("commitOid") ?? "";
                    var behind = await CommitsBehindAsync(name, sha, defaultBranch);
                    deploy = new DeployInfo(env!, sha.Length > 7 ? sha[..7] : sha, dep.Date("createdAt") ?? DateTimeOffset.Now, behind,
                        $"{url}/deployments/{Uri.EscapeDataString(env!)}");
                }

                // Newest first from GitHub; the strip reads oldest to newest.
                var recent = head.Obj("recent")?.GetProperty("nodes").EnumerateArray()
                    .Select(c => c.Obj("statusCheckRollup")?.Str("state") switch
                    {
                        "SUCCESS" => CheckState.Success,
                        "FAILURE" or "ERROR" => CheckState.Failure,
                        null => CheckState.None,
                        _ => CheckState.Pending,
                    })
                    .Reverse().ToList();
                var author = head.Obj("author");
                ci = new CiInfo(name, url, defaultBranch,
                    ParseChecks(head).State,
                    head.Str("oid"),
                    head.Str("messageHeadline"),
                    author?.Obj("user")?.Str("login") ?? author?.Str("name"),
                    [], null, null, deploy, head.Date("committedDate"), recent);
            }
        }

        return new RepoResult(url, items, avatars, lastActive, ci, ParseMilestone(repo));
    }

    /// <summary>The open milestone due next: the nearest due date that hasn't passed. Milestones without a due date are skipped.</summary>
    private static MilestoneInfo? ParseMilestone(JsonElement repo)
    {
        if (repo.Obj("milestones")?.GetProperty("nodes") is not { } nodes) return null;
        var today = DateTime.UtcNow.Date;
        foreach (var m in nodes.EnumerateArray())
        {
            if (m.Date("dueOn") is not { } due || due.UtcDateTime.Date < today) continue;
            int Count(string name) => m.Obj(name)?.Int("totalCount") ?? 0;
            var closed = Count("closedIssues") + Count("closedPrs");
            var total = closed + Count("openIssues") + Count("openPrs");
            return new MilestoneInfo(m.Str("title") ?? "Milestone", m.Str("url") ?? "", due, closed, total);
        }
        return null;
    }

    // ---------------------------------------------------------------- node parsing

    private static WorkItem? ParseIssue(JsonElement n, WorkStatus? boardStatus, Dictionary<string, string> avatars, List<string> blockedLabels)
    {
        var assignees = Assignees(n, avatars);
        var pr = n.Obj("closedByPullRequestsReferences")?.GetProperty("nodes") is { } prs && prs.GetArrayLength() > 0
            ? ParsePrInfo(prs[0])
            : null;
        var status = boardStatus
            ?? (HasLabel(n, blockedLabels) ? WorkStatus.Blocked
                : pr is { IsDraft: false } ? WorkStatus.InReview
                : WorkStatus.InProgress);
        return new WorkItem(ItemKind.Issue, status, $"{n.Obj("repository")?.Str("nameWithOwner")}#{n.Int("number")}",
            n.Str("title") ?? "", n.Str("url"), n.Date("updatedAt") ?? DateTimeOffset.MinValue, pr, assignees);
    }

    private static WorkItem? ParsePr(JsonElement n, WorkStatus? boardStatus, Dictionary<string, string> avatars, List<string> blockedLabels)
    {
        var assignees = Assignees(n, avatars);
        if (assignees.Count == 0 && n.Obj("author") is { } author && author.Str("login") is { } login)
        {
            assignees = [login];
            if (author.Str("avatarUrl") is { } av) avatars.TryAdd(login, av);
        }
        var info = ParsePrInfo(n);
        var status = boardStatus
            ?? (HasLabel(n, blockedLabels) ? WorkStatus.Blocked
                : info.IsDraft ? WorkStatus.InProgress
                : WorkStatus.InReview);
        return new WorkItem(ItemKind.PullRequest, status, $"{n.Obj("repository")?.Str("nameWithOwner")}#{n.Int("number")}",
            n.Str("title") ?? "", n.Str("url"), n.Date("updatedAt") ?? DateTimeOffset.MinValue, info, assignees);
    }

    private static WorkItem ParseDraft(JsonElement n, WorkStatus status, Dictionary<string, string> avatars) =>
        new(ItemKind.Draft, status, "draft", n.Str("title") ?? "", null, n.Date("updatedAt") ?? DateTimeOffset.MinValue, null, Assignees(n, avatars));

    private static PrInfo ParsePrInfo(JsonElement n)
    {
        var commit = n.Obj("commits")?.GetProperty("nodes") is { } cs && cs.GetArrayLength() > 0 ? cs[0].Obj("commit") : null;
        return new PrInfo(n.Int("number"), n.Str("url") ?? "", n.Str("headRefName") ?? "", n.Bool("isDraft"),
            commit is { } c ? ParseChecks(c) : ChecksSummary.Empty, commit?.Date("committedDate"));
    }

    private static ChecksSummary ParseChecks(JsonElement commit)
    {
        if (commit.Obj("statusCheckRollup") is not { } rollup) return ChecksSummary.Empty;
        var state = rollup.Str("state") switch
        {
            "SUCCESS" => CheckState.Success,
            "FAILURE" or "ERROR" => CheckState.Failure,
            _ => CheckState.Pending,
        };
        int total = 0, passed = 0, failed = 0;
        if (rollup.Obj("contexts") is { } ctx)
        {
            total = ctx.Int("totalCount");
            foreach (var key in new[] { "checkRunCountsByState", "statusContextCountsByState" })
            {
                if (ctx.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (var s in arr.EnumerateArray())
                    {
                        var count = s.Int("count");
                        switch (s.Str("state"))
                        {
                            case "SUCCESS" or "NEUTRAL" or "SKIPPED": passed += count; break;
                            case "FAILURE" or "ERROR" or "CANCELLED" or "TIMED_OUT" or "ACTION_REQUIRED" or "STARTUP_FAILURE": failed += count; break;
                        }
                    }
            }
        }
        return new ChecksSummary(state, total, passed, failed, Math.Max(0, total - passed - failed));
    }

    private static List<string> Assignees(JsonElement n, Dictionary<string, string> avatars)
    {
        var list = new List<string>();
        if (n.Obj("assignees") is { } a)
            foreach (var u in a.GetProperty("nodes").EnumerateArray())
                if (u.Str("login") is { Length: > 0 } login)
                {
                    list.Add(login);
                    if (u.Str("avatarUrl") is { } av) avatars.TryAdd(login, av);
                }
        return list;
    }

    private static bool HasLabel(JsonElement n, List<string> labels) =>
        labels.Count > 0 && n.Obj("labels") is { } l &&
        l.GetProperty("nodes").EnumerateArray().Any(x => labels.Contains(x.Str("name") ?? "", StringComparer.OrdinalIgnoreCase));

    // ---------------------------------------------------------------- CI (REST)

    private async Task<CiInfo> AddRunsAsync(CiInfo ci, string? currentBranch)
    {
        var runs = await GetRunsAsync($"repos/{ci.Repo}/actions/runs?per_page=6");
        CiRun? branchRun = null;
        if (currentBranch is not null && !currentBranch.Equals(ci.DefaultBranch, StringComparison.OrdinalIgnoreCase))
            branchRun = (await GetRunsAsync($"repos/{ci.Repo}/actions/runs?per_page=1&branch={Uri.EscapeDataString(currentBranch)}")).FirstOrDefault();

        // Repos without the rollup (no checks on the head commit) fall back to the latest default-branch run.
        var state = ci.MainState;
        if (state == CheckState.None && runs.FirstOrDefault(r => r.Branch == ci.DefaultBranch) is { } mainRun)
            state = mainRun.State;

        // When main is red, find the job that failed, so "Open log" lands on the log instead of the run summary.
        FailedJob? failedJob = null;
        if (state == CheckState.Failure && runs.FirstOrDefault(r => r.Branch == ci.DefaultBranch && r.State == CheckState.Failure) is { Id: > 0 } failedRun)
            failedJob = await FirstFailedJobAsync(ci.Repo, failedRun);

        return ci with { Runs = runs, CurrentBranch = currentBranch, CurrentBranchRun = branchRun, MainState = state, MainFailedJob = failedJob };
    }

    private async Task<FailedJob?> FirstFailedJobAsync(string repo, CiRun run)
    {
        var root = await RestAsync($"repos/{repo}/actions/runs/{run.Id}/jobs?filter=latest&per_page=30");
        if (root is null || !root.Value.TryGetProperty("jobs", out var jobs)) return new FailedJob(run.Name, run.Url);
        foreach (var j in jobs.EnumerateArray())
            if (j.Str("conclusion") is "failure" or "timed_out" or "startup_failure")
                return new FailedJob(j.Str("name") ?? run.Name, j.Str("html_url") ?? run.Url);
        return new FailedJob(run.Name, run.Url);
    }

    private async Task<List<CiRun>> GetRunsAsync(string path)
    {
        var list = new List<CiRun>();
        var root = await RestAsync(path);
        if (root is null || !root.Value.TryGetProperty("workflow_runs", out var runs)) return list;

        foreach (var r in runs.EnumerateArray())
        {
            var status = r.Str("status");
            var running = status is not "completed";
            var state = running ? CheckState.Pending : r.Str("conclusion") switch
            {
                "success" or "neutral" or "skipped" => CheckState.Success,
                "failure" or "timed_out" or "startup_failure" or "action_required" => CheckState.Failure,
                _ => CheckState.None, // cancelled / stale
            };
            var started = r.Date("run_started_at") ?? r.Date("created_at") ?? DateTimeOffset.Now;
            TimeSpan? duration = running ? null : (r.Date("updated_at") ?? started) - started;
            list.Add(new CiRun(r.Str("name") ?? "workflow", r.Str("head_branch") ?? "", state, running, started, duration,
                r.Obj("actor")?.Str("login"), r.Str("html_url") ?? "",
                r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0));
        }
        return list;
    }

    private async Task<int?> CommitsBehindAsync(string repo, string sha, string branch)
    {
        if (sha.Length == 0) return null;
        var root = await RestAsync($"repos/{repo}/compare/{sha}...{Uri.EscapeDataString(branch)}");
        return root?.TryGetProperty("ahead_by", out var a) == true ? a.GetInt32() : null;
    }

    // ---------------------------------------------------------------- viewer + review requests

    // The viewer's own open PRs come along in the same request: review decision, merge state, checks and latest reviews.
    private const string ViewerQuery = """
        query($q: String!, $mine: String!) {
          viewer { login }
          search(query: $q, type: ISSUE, first: 20) {
            nodes { ... on PullRequest { number title url updatedAt repository { nameWithOwner } author { login } } }
          }
          mine: search(query: $mine, type: ISSUE, first: 20) {
            nodes {
              ... on PullRequest {
                number title url updatedAt isDraft headRefName reviewDecision mergeable
                repository { nameWithOwner }
                commits(last: 1) { nodes { commit { ...Checks } } }
                latestReviews(first: 10) { nodes { state url submittedAt author { login } } }
              }
            }
          }
        }
        """;

    private async Task<(string? Viewer, List<ReviewRequest> Reviews, List<MyPr> Mine)> FetchViewerAndReviewsAsync(string? owner, List<string>? repos)
    {
        var scope = repos is { Count: > 0 } ? " " + string.Join(" ", repos.Select(r => "repo:" + r)) : "";
        var q = "is:open is:pr archived:false review-requested:@me" + scope;
        var mine = "is:open is:pr archived:false author:@me" + scope;
        var data = await QueryAsync(owner, ViewerQuery + ChecksFragment, new { q, mine });
        var list = new List<ReviewRequest>();
        foreach (var n in data.GetProperty("search").GetProperty("nodes").EnumerateArray())
            if (n.Str("url") is { } url)
                list.Add(new ReviewRequest(n.Obj("repository")?.Str("nameWithOwner") ?? "", n.Int("number"), n.Str("title") ?? "", url,
                    n.Obj("author")?.Str("login"), n.Date("updatedAt")));

        var prs = new List<MyPr>();
        // Without a repo scope (board-only views) "author:@me" would list PRs from everywhere, so only keep scoped results.
        if (scope.Length > 0 && data.Obj("mine")?.GetProperty("nodes") is { } nodes)
            foreach (var n in nodes.EnumerateArray())
                if (ParseMyPr(n) is { } pr) prs.Add(pr);
        return (data.Obj("viewer")?.Str("login"), list, prs);
    }

    private static MyPr? ParseMyPr(JsonElement n)
    {
        if (n.Str("url") is not { } url) return null;
        var info = ParsePrInfo(n);
        var decision = n.Str("reviewDecision") switch
        {
            "APPROVED" => ReviewDecision.Approved,
            "CHANGES_REQUESTED" => ReviewDecision.ChangesRequested,
            "REVIEW_REQUIRED" => ReviewDecision.ReviewRequired,
            _ => ReviewDecision.None,
        };
        // latestReviews holds each reviewer's latest review; the newest one of a kind names who and links to it.
        var reviews = n.Obj("latestReviews")?.GetProperty("nodes").EnumerateArray().ToList() ?? [];
        JsonElement? Newest(string state) => reviews.Where(r => r.Str("state") == state)
            .OrderByDescending(r => r.Date("submittedAt")).Select(r => (JsonElement?)r).FirstOrDefault();
        var changes = Newest("CHANGES_REQUESTED");
        var approved = Newest("APPROVED");
        return new MyPr(n.Obj("repository")?.Str("nameWithOwner") ?? "", n.Int("number"), n.Str("title") ?? "", url,
            n.Str("headRefName") ?? "", n.Bool("isDraft"), n.Date("updatedAt") ?? DateTimeOffset.Now, decision,
            n.Str("mergeable") == "CONFLICTING", info.Checks,
            changes.Obj("author").Str("login"), changes.Str("url"), changes.Date("submittedAt"),
            approved.Obj("author").Str("login"));
    }

    // ================================================================ change detection

    private const string BoardStampQuery = """
        query($login: String!, $number: Int!) { owner: __ROOT__(login: $login) { projectV2(number: $number) { updatedAt } } }
        """;

    /// <summary>
    /// Cheap "did anything change?" check, run every few seconds between full refreshes:
    /// - per repo, conditional GETs (ETag) on recently updated issues/PRs, workflow runs and default-branch commits.
    ///   An unchanged answer is "304 Not Modified", which GitHub doesn't count against the rate limit;
    /// - for the board, its updatedAt stamp (1 GraphQL point), which moves whenever any item changes.
    /// The first call only records the current state and returns false.
    /// </summary>
    public async Task<bool> HasChangesAsync(ChangeTracker t)
    {
        var checks = new List<Task<bool>>();
        foreach (var repo in _cfg.Repos?.Names ?? [])
        {
            checks.Add(EtagChangedAsync(t, $"repos/{repo}/issues?state=all&sort=updated&direction=desc&per_page=1"));
            checks.Add(EtagChangedAsync(t, $"repos/{repo}/actions/runs?per_page=1"));
            checks.Add(EtagChangedAsync(t, $"repos/{repo}/commits?per_page=1"));
        }
        if (_cfg.Project is { } p) checks.Add(BoardChangedAsync(t, p));
        var results = await Task.WhenAll(checks);
        return results.Any(x => x);
    }

    private async Task<bool> EtagChangedAsync(ChangeTracker t, string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        var known = t.Etags.TryGetValue(path, out var etag);
        if (known) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
        req.Headers.Authorization = new AuthenticationHeaderValue("bearer", await TokenForAsync(path.Split('/')[1]));
        try
        {
            using var resp = await Http.SendAsync(req);
            if (resp.StatusCode == HttpStatusCode.NotModified) return false;
            if (!resp.IsSuccessStatusCode || resp.Headers.ETag is not { } tag) return false;
            t.Etags[path] = tag.ToString();
            return known && tag.ToString() != etag;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false; // offline: the regular refresh reports it
        }
    }

    private async Task<bool> BoardChangedAsync(ChangeTracker t, ProjectSource p)
    {
        try
        {
            var data = await QueryAsync(p.Owner, BoardStampQuery.Replace("__ROOT__", p.OwnerType), new { login = p.Owner, number = p.Number });
            var stamp = data.Obj("owner")?.Obj("projectV2")?.Str("updatedAt");
            if (stamp is null) return false;
            var changed = t.BoardStamp is not null && stamp != t.BoardStamp;
            t.BoardStamp = stamp;
            return changed;
        }
        catch (Exception ex) when (ex is GitHubException or ConfigException)
        {
            return false;
        }
    }

    // ================================================================ transport

    private async Task<JsonElement> QueryAsync(string? owner, string query, object variables)
    {
        var body = JsonSerializer.Serialize(new { query, variables });
        using var req = new HttpRequestMessage(HttpMethod.Post, "graphql")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        var text = await SendAsync(req, owner);

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
        {
            var list = errors.EnumerateArray().ToList();
            if (list.Any(e => e.Str("type") == "INSUFFICIENT_SCOPES"))
            {
                var needsProject = list.Any(e => e.Str("message")?.Contains("read:project") == true);
                throw new GitHubException(needsProject
                    ? "Token is missing the read:project scope."
                    : "Token is missing a required scope (repo / read:org / read:project).");
            }
            var msg = string.Join("; ", list.Select(e => e.Str("message")).Where(m => m is not null).Distinct());
            throw new GitHubException(msg.Length > 0 ? msg : "GitHub returned an error.");
        }
        return root.GetProperty("data").Clone();
    }

    /// <summary>GET a REST endpoint. Returns null on 404/409/422 (e.g. Actions disabled, unknown sha).</summary>
    private async Task<JsonElement?> RestAsync(string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        try
        {
            var text = await SendAsync(req, path.StartsWith("repos/") ? path.Split('/')[1] : null);
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (GitHubException ex) when (ex.Message.StartsWith("GitHub returned 4"))
        {
            return null;
        }
    }

    private async Task<string> SendAsync(HttpRequestMessage req, string? owner) => await SendRawAsync(req, await TokenForAsync(owner));

    private static async Task<string> SendRawAsync(HttpRequestMessage req, string token)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("bearer", token);
        HttpResponseMessage resp;
        try
        {
            resp = await Http.SendAsync(req);
        }
        catch (TaskCanceledException)
        {
            throw new GitHubException("GitHub did not answer within 30 s.");
        }
        catch (HttpRequestException ex)
        {
            throw new GitHubException($"Network error: {ex.Message}");
        }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync();
            switch (resp.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new GitHubException("Bad credentials: the GitHub token was rejected (401).");
                case HttpStatusCode.Forbidden:
                    throw new GitHubException("GitHub refused the request (403): rate limit or missing scope.");
            }
            if (!resp.IsSuccessStatusCode)
                throw new GitHubException($"GitHub returned {(int)resp.StatusCode} {resp.ReasonPhrase}.");
            return text;
        }
    }
}

/// <summary>Null-tolerant JsonElement helpers.</summary>
internal static class J
{
    public static JsonElement? Obj(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    public static string? Str(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int Int(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    public static bool Bool(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public static DateTimeOffset? Date(this JsonElement e, string name) =>
        e.Str(name) is { } s && DateTimeOffset.TryParse(s, out var d) ? d : null;

    public static JsonElement? Obj(this JsonElement? e, string name) => e is { } x ? x.Obj(name) : null;
    public static string? Str(this JsonElement? e, string name) => e is { } x ? x.Str(name) : null;
    public static DateTimeOffset? Date(this JsonElement? e, string name) => e is { } x ? x.Date(name) : null;
}

/// <summary>Runs a console tool without flashing a window.</summary>
internal static class Proc
{
    public static async Task<(bool Ok, string Output)> RunAsync(string exe, string args, string? cwd = null, bool combineStderr = false)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = cwd ?? "",
            });
            if (p is null) return (false, "");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync(); // always drain, or a chatty tool can block
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await p.WaitForExitAsync(cts.Token);
            var output = await stdout + (combineStderr ? "\n" + await stderr : "");
            return (p.ExitCode == 0, output.Trim());
        }
        catch
        {
            return (false, "");
        }
    }
}
