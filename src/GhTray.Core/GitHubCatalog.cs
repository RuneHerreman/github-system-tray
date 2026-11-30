using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GhTray;

public sealed record GhLogin(string Login, bool Active)
{
    public override string ToString() => Active ? $"{Login} (active in gh)" : Login;
}

public sealed record ProjectRef(string OwnerType, string Owner, int Number, string Title, bool Closed)
{
    public override string ToString() => $"{Title}   ({Owner} #{Number}){(Closed ? "  [closed]" : "")}";
}

/// <summary>Lookups for the Settings window: which logins, boards, repos and board columns exist.</summary>
public static partial class GitHubCatalog
{
    private static readonly HttpClient Http = new() { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(30) };

    static GitHubCatalog() => Http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GhTray", "0.3"));

    /// <summary>Accounts logged in to the GitHub CLI (gh auth status).</summary>
    public static async Task<List<GhLogin>> ListLoginsAsync()
    {
        var (_, output) = await Proc.RunAsync("gh", "auth status --hostname github.com", combineStderr: true);
        var list = new List<GhLogin>();
        var lines = output.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var m = AccountRegex().Match(lines[i]);
            if (!m.Success) continue;
            var active = i + 1 < lines.Length && lines[i + 1].Contains("Active account: true");
            list.Add(new GhLogin(m.Groups[1].Value, active));
        }
        return list;
    }

    [GeneratedRegex(@"Logged in to \S+ account (\S+)")]
    private static partial Regex AccountRegex();

    public static async Task<string> TokenAsync(string login)
    {
        var (ok, token) = await Proc.RunAsync("gh", $"auth token --user {login}");
        if (ok && token.Length > 0) return token;
        throw new ConfigException($"GitHub CLI has no token for \"{login}\".");
    }

    // ---------------------------------------------------------------- projects

    private const string ProjectsQuery = """
        query {
          viewer {
            login
            projectsV2(first: 50) { nodes { number title closed } }
            organizations(first: 50) {
              nodes { login projectsV2(first: 50, orderBy: { field: UPDATED_AT, direction: DESC }) { nodes { number title closed } } }
            }
          }
        }
        """;

    /// <returns>Boards the login can see, plus a note when some couldn't be read (missing scope, SSO).</returns>
    public static async Task<(List<ProjectRef> Projects, string? Note)> ListProjectsAsync(string token)
    {
        var (data, errors) = await QueryAsync(token, ProjectsQuery, new { });
        var list = new List<ProjectRef>();
        if (data?.Obj("viewer") is { } viewer)
        {
            var me = viewer.Str("login") ?? "";
            if (viewer.Obj("projectsV2") is { } mine)
                foreach (var p in mine.GetProperty("nodes").EnumerateArray())
                    list.Add(new ProjectRef("user", me, p.Int("number"), p.Str("title") ?? "", p.Bool("closed")));
            if (viewer.Obj("organizations") is { } orgs)
                foreach (var o in orgs.GetProperty("nodes").EnumerateArray())
                    if (o.Obj("projectsV2") is { } ps)
                        foreach (var p in ps.GetProperty("nodes").EnumerateArray())
                            list.Add(new ProjectRef("organization", o.Str("login") ?? "", p.Int("number"), p.Str("title") ?? "", p.Bool("closed")));
        }
        string? note = null;
        if (errors.Any(e => e.Contains("read:project")))
            note = "This account is missing the read:project scope. Run: gh auth refresh -s read:project (while it's the active gh account).";
        else if (errors.Count > 0)
            note = "Some boards couldn't be read: " + errors[0];
        return (list.OrderBy(p => p.Closed).ThenBy(p => p.Owner, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Title).ToList(), note);
    }

    private const string ColumnsQuery = """
        query($login: String!, $number: Int!, $field: String!) {
          owner: __ROOT__(login: $login) {
            projectV2(number: $number) {
              field(name: $field) { ... on ProjectV2SingleSelectField { options { name } } }
            }
          }
        }
        """;

    public static async Task<List<string>> ListColumnsAsync(string token, ProjectRef p, string statusField)
    {
        var (data, errors) = await QueryAsync(token, ColumnsQuery.Replace("__ROOT__", p.OwnerType), new { login = p.Owner, number = p.Number, field = statusField });
        var options = data?.Obj("owner")?.Obj("projectV2")?.Obj("field") is { } f && f.TryGetProperty("options", out var o)
            ? o.EnumerateArray().Select(x => x.Str("name") ?? "").Where(x => x.Length > 0).ToList()
            : [];
        if (options.Count == 0 && errors.Count > 0) throw new GitHubException(errors[0]);
        return options;
    }

    // ---------------------------------------------------------------- repositories

    private const string ReposQuery = """
        query($cursor: String) {
          viewer {
            repositories(first: 100, after: $cursor, ownerAffiliations: [OWNER, COLLABORATOR, ORGANIZATION_MEMBER],
                         orderBy: { field: PUSHED_AT, direction: DESC }) {
              pageInfo { hasNextPage endCursor }
              nodes { nameWithOwner isArchived }
            }
          }
        }
        """;

    /// <summary>Repos the login owns, collaborates on, or can reach through an org, most recently pushed first (max 300).</summary>
    public static async Task<List<string>> ListReposAsync(string token)
    {
        var list = new List<string>();
        string? cursor = null;
        for (var page = 0; page < 3; page++)
        {
            var (data, errors) = await QueryAsync(token, ReposQuery, new { cursor });
            if (data?.Obj("viewer")?.Obj("repositories") is not { } conn)
            {
                if (errors.Count > 0) throw new GitHubException(errors[0]);
                break;
            }
            foreach (var r in conn.GetProperty("nodes").EnumerateArray())
                if (!r.Bool("isArchived") && r.Str("nameWithOwner") is { } n) list.Add(n);
            var pi = conn.GetProperty("pageInfo");
            if (!pi.GetProperty("hasNextPage").GetBoolean()) break;
            cursor = pi.Str("endCursor");
        }
        return list;
    }

    // ---------------------------------------------------------------- transport (tolerates partial errors)

    private static async Task<(JsonElement? Data, List<string> Errors)> QueryAsync(string token, string query, object variables)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("bearer", token);
        HttpResponseMessage resp;
        try
        {
            resp = await Http.SendAsync(req);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new GitHubException($"Network error: {ex.Message}");
        }
        using (resp)
        {
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                throw new GitHubException("The token for this account was rejected (401).");
            var text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) throw new GitHubException($"GitHub returned {(int)resp.StatusCode}.");
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var errors = root.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(x => x.Str("message") ?? "").Where(m => m.Length > 0).Distinct().ToList()
                : [];
            JsonElement? data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d.Clone() : null;
            return (data, errors);
        }
    }
}
