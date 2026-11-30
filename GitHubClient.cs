using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GhTray;

public enum ItemKind { Issue, PullRequest, Draft, Commits }

/// <summary>One row in the popup. An item with two assignees appears once under each.</summary>
public sealed record WorkItem(string Person, ItemKind Kind, string Ref, string Title, string? Url)
{
    /// <summary>Identity used to count / de-duplicate items across people and sources.</summary>
    public string Key => Url ?? $"{Kind}:{Ref}:{Title}";
}

public sealed record Snapshot(string Title, string? BoardUrl, IReadOnlyList<WorkItem> Items, DateTime FetchedAt)
{
    public const string Unassigned = "Unassigned";

    public int ActiveCount => Items.Where(i => i.Kind != ItemKind.Commits).Select(i => i.Key).Distinct().Count();
}

public sealed class GitHubException(string message) : Exception(message);

public sealed class GitHubClient
{
    private static readonly HttpClient Http = CreateHttp();
    private readonly string _token;

    public GitHubClient(string token) => _token = token;

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GhTray", "0.1"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return http;
    }

    // ---------------------------------------------------------------- token

    /// <summary>GITHUB_TOKEN, then GH_TOKEN, then config "token", then the GitHub CLI's token.</summary>
    public static async Task<(string Token, string Source)> ResolveTokenAsync(AppConfig cfg)
    {
        foreach (var name in new[] { "GITHUB_TOKEN", "GH_TOKEN" })
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(v)) return (v.Trim(), name);
        }
        if (!string.IsNullOrWhiteSpace(cfg.Token)) return (cfg.Token.Trim(), "config.json");

        var gh = await TryGhCliTokenAsync();
        if (gh is not null) return (gh, "gh auth token");

        throw new ConfigException("No GitHub token. Set GITHUB_TOKEN or \"token\" in config.json.");
    }

    private static async Task<string?> TryGhCliTokenAsync()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("gh", "auth token")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            var output = await p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await p.WaitForExitAsync(cts.Token);
            var token = output.Trim();
            return p.ExitCode == 0 && token.Length > 0 ? token : null;
        }
        catch
        {
            return null; // gh not installed / not logged in
        }
    }

    // ---------------------------------------------------------------- fetch

    public async Task<Snapshot> FetchAsync(AppConfig cfg)
    {
        var items = new List<WorkItem>();
        string? title = null, boardUrl = null;

        if (cfg.Project is { } p)
        {
            var (t, url, projectItems) = await FetchProjectAsync(p);
            title = t;
            boardUrl = url;
            items.AddRange(projectItems);
        }

        if (cfg.Repos is { } r)
        {
            var results = await Task.WhenAll(r.Names.Select(n => FetchRepoAsync(n, r)));
            foreach (var (_, url, repoItems) in results)
            {
                boardUrl ??= url;
                items.AddRange(repoItems);
            }
            title ??= r.Names.Count == 1 ? r.Names[0] : $"{r.Names.Count} repositories";
        }

        // Same issue from the board and from the repo scan -> keep one row per person.
        var deduped = items
            .GroupBy(i => (i.Person.ToLowerInvariant(), i.Key))
            .Select(g => g.First())
            .ToList();

        return new Snapshot(title ?? "GitHub", boardUrl, deduped, DateTime.Now);
    }

    private const string ProjectQuery = """
        query($login: String!, $number: Int!, $status: String!, $cursor: String) {
          owner: __ROOT__(login: $login) {
            projectV2(number: $number) {
              title
              url
              items(first: 100, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  fieldValueByName(name: $status) {
                    ... on ProjectV2ItemFieldSingleSelectValue { name }
                  }
                  content {
                    __typename
                    ... on Issue       { title number url repository { nameWithOwner } assignees(first: 10) { nodes { login } } }
                    ... on PullRequest { title number url repository { nameWithOwner } assignees(first: 10) { nodes { login } } }
                    ... on DraftIssue  { title assignees(first: 10) { nodes { login } } }
                  }
                }
              }
            }
          }
        }
        """;

    private async Task<(string Title, string Url, List<WorkItem> Items)> FetchProjectAsync(ProjectSource p)
    {
        var query = ProjectQuery.Replace("__ROOT__", p.OwnerType); // validated: "organization" | "user"
        var active = new HashSet<string>(p.ActiveStatuses, StringComparer.OrdinalIgnoreCase);
        var items = new List<WorkItem>();
        string? cursor = null, title = null, url = null;

        for (var page = 0; page < 50; page++) // 5000 items is plenty; guards against a runaway loop
        {
            var data = await QueryAsync(query, new { login = p.Owner, number = p.Number, status = p.StatusField, cursor });

            var owner = data.GetProperty("owner");
            if (owner.ValueKind == JsonValueKind.Null)
                throw new GitHubException($"No {p.OwnerType} named \"{p.Owner}\".");
            var project = owner.GetProperty("projectV2");
            if (project.ValueKind == JsonValueKind.Null)
                throw new GitHubException($"Project #{p.Number} not found for {p.Owner} (or the token lacks read:project).");

            title = project.GetProperty("title").GetString();
            url = project.GetProperty("url").GetString();
            var conn = project.GetProperty("items");

            foreach (var node in conn.GetProperty("nodes").EnumerateArray())
            {
                if (node.ValueKind == JsonValueKind.Null) continue;
                var status = node.GetProperty("fieldValueByName");
                if (status.ValueKind != JsonValueKind.Object || !status.TryGetProperty("name", out var sName)) continue;
                if (!active.Contains(sName.GetString() ?? "")) continue;

                var content = node.GetProperty("content");
                if (content.ValueKind != JsonValueKind.Object) continue; // redacted / no access

                var type = content.GetProperty("__typename").GetString();
                var kind = type switch
                {
                    "Issue" => ItemKind.Issue,
                    "PullRequest" => ItemKind.PullRequest,
                    "DraftIssue" => ItemKind.Draft,
                    _ => (ItemKind?)null,
                };
                if (kind is null || (kind == ItemKind.Draft && !p.IncludeDrafts)) continue;

                var itemTitle = content.GetProperty("title").GetString() ?? "";
                string reference;
                string? itemUrl = null;
                if (kind == ItemKind.Draft)
                {
                    reference = "draft";
                }
                else
                {
                    reference = $"{content.GetProperty("repository").GetProperty("nameWithOwner").GetString()}#{content.GetProperty("number").GetInt32()}";
                    itemUrl = content.GetProperty("url").GetString();
                }

                foreach (var person in Logins(content))
                    items.Add(new WorkItem(person, kind.Value, reference, itemTitle, itemUrl));
            }

            var pageInfo = conn.GetProperty("pageInfo");
            if (!pageInfo.GetProperty("hasNextPage").GetBoolean()) break;
            cursor = pageInfo.GetProperty("endCursor").GetString();
        }

        return (title ?? $"Project #{p.Number}", url ?? "", items);
    }

    private const string RepoQuery = """
        query($owner: String!, $name: String!, $prs: Boolean!, $issues: Boolean!, $commits: Boolean!, $since: GitTimestamp) {
          repository(owner: $owner, name: $name) {
            nameWithOwner
            url
            pullRequests(states: OPEN, first: 100, orderBy: { field: UPDATED_AT, direction: DESC }) @include(if: $prs) {
              nodes { title number url isDraft author { login } assignees(first: 10) { nodes { login } } }
            }
            issues(states: OPEN, first: 100, filterBy: { assignee: "*" }, orderBy: { field: UPDATED_AT, direction: DESC }) @include(if: $issues) {
              nodes { title number url assignees(first: 10) { nodes { login } } }
            }
            defaultBranchRef @include(if: $commits) {
              target {
                ... on Commit {
                  history(first: 100, since: $since) {
                    nodes { messageHeadline author { name user { login } } }
                  }
                }
              }
            }
          }
        }
        """;

    private async Task<(string Name, string Url, List<WorkItem> Items)> FetchRepoAsync(string fullName, RepoSource r)
    {
        var parts = fullName.Split('/');
        var data = await QueryAsync(RepoQuery, new
        {
            owner = parts[0],
            name = parts[1],
            prs = r.IncludePullRequests,
            issues = r.IncludeAssignedIssues,
            commits = r.CommitDays > 0,
            since = r.CommitDays > 0 ? DateTime.UtcNow.AddDays(-r.CommitDays).ToString("yyyy-MM-ddTHH:mm:ssZ") : null,
        });

        var repo = data.GetProperty("repository");
        if (repo.ValueKind == JsonValueKind.Null)
            throw new GitHubException($"Repository {fullName} not found (or no access).");

        var name = repo.GetProperty("nameWithOwner").GetString() ?? fullName;
        var url = repo.GetProperty("url").GetString() ?? $"https://github.com/{fullName}";
        var items = new List<WorkItem>();

        if (repo.TryGetProperty("pullRequests", out var prs))
        {
            foreach (var pr in prs.GetProperty("nodes").EnumerateArray())
            {
                var people = Logins(pr, unassignedFallback: false).ToList();
                if (people.Count == 0 && pr.GetProperty("author") is { ValueKind: JsonValueKind.Object } author)
                    people.Add(author.GetProperty("login").GetString() ?? Snapshot.Unassigned);
                if (people.Count == 0) people.Add(Snapshot.Unassigned);

                var title = pr.GetProperty("title").GetString() ?? "";
                if (pr.GetProperty("isDraft").GetBoolean()) title = "[draft] " + title;
                foreach (var person in people)
                    items.Add(new WorkItem(person, ItemKind.PullRequest, $"{name}#{pr.GetProperty("number").GetInt32()}", title, pr.GetProperty("url").GetString()));
            }
        }

        if (repo.TryGetProperty("issues", out var issues))
        {
            foreach (var issue in issues.GetProperty("nodes").EnumerateArray())
            {
                foreach (var person in Logins(issue))
                    items.Add(new WorkItem(person, ItemKind.Issue, $"{name}#{issue.GetProperty("number").GetInt32()}",
                        issue.GetProperty("title").GetString() ?? "", issue.GetProperty("url").GetString()));
            }
        }

        if (repo.TryGetProperty("defaultBranchRef", out var branch)
            && branch.ValueKind == JsonValueKind.Object
            && branch.GetProperty("target").TryGetProperty("history", out var history))
        {
            var byAuthor = history.GetProperty("nodes").EnumerateArray()
                .Select(c =>
                {
                    var a = c.GetProperty("author");
                    var login = a.GetProperty("user") is { ValueKind: JsonValueKind.Object } u ? u.GetProperty("login").GetString() : null;
                    return (Login: login, Name: a.GetProperty("name").GetString(), Headline: c.GetProperty("messageHeadline").GetString() ?? "");
                })
                .GroupBy(c => c.Login ?? c.Name ?? "unknown");

            foreach (var g in byAuthor)
            {
                var n = g.Count();
                var latest = g.First().Headline; // history is newest first
                var commitsUrl = g.First().Login is { } login ? $"{url}/commits?author={Uri.EscapeDataString(login)}" : $"{url}/commits";
                items.Add(new WorkItem(g.Key, ItemKind.Commits, name,
                    $"{n} commit{(n == 1 ? "" : "s")} in {r.CommitDays}d · {latest}", commitsUrl));
            }
        }

        return (name, url, items);
    }

    private static IEnumerable<string> Logins(JsonElement content, bool unassignedFallback = true)
    {
        var any = false;
        if (content.TryGetProperty("assignees", out var a))
        {
            foreach (var n in a.GetProperty("nodes").EnumerateArray())
            {
                if (n.GetProperty("login").GetString() is { Length: > 0 } login)
                {
                    any = true;
                    yield return login;
                }
            }
        }
        if (!any && unassignedFallback) yield return Snapshot.Unassigned;
    }

    // ---------------------------------------------------------------- transport

    private async Task<JsonElement> QueryAsync(string query, object variables)
    {
        var body = JsonSerializer.Serialize(new { query, variables });
        using var req = new HttpRequestMessage(HttpMethod.Post, "graphql")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("bearer", _token);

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

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            {
                var list = errors.EnumerateArray().ToList();
                if (list.Any(e => e.TryGetProperty("type", out var t) && t.GetString() == "INSUFFICIENT_SCOPES"))
                {
                    var needsProject = list.Any(e => e.TryGetProperty("message", out var m) && m.GetString()?.Contains("read:project") == true);
                    throw new GitHubException(needsProject
                        ? "Token is missing the read:project scope."
                        : "Token is missing a required scope (repo / read:org / read:project).");
                }
                var msg = string.Join("; ", list
                    .Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : null)
                    .Where(m => m is not null)
                    .Distinct());
                throw new GitHubException(msg.Length > 0 ? msg : "GitHub returned an error.");
            }
            return root.GetProperty("data").Clone();
        }
    }
}
