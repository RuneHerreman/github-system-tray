using System.Text.Json;
using System.Text.RegularExpressions;

namespace GhTray;

/// <summary>
/// Settings the app changes itself (kept out of config.json so its comments survive):
/// %LOCALAPPDATA%\GhTray\state.json
/// </summary>
public sealed class AppState
{
    public string? RepoFolder { get; set; }
    public string? ActiveView { get; set; }
    public bool ShowPill { get; set; } = true; // right-click › Show on taskbar turns it off

    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhTray");
    private static string FilePath => Path.Combine(Dir, "state.json");

    public static AppState Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppState>(File.ReadAllText(FilePath), AppConfig.JsonOptions) ?? new AppState();
        }
        catch
        {
            // corrupt state is not worth crashing over
        }
        return new AppState();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // non-fatal
        }
    }
}

public sealed record RepoFolderInfo(string Folder, string Repo, string? Branch);

public static partial class RepoFolder
{
    /// <summary>Reads origin's GitHub owner/name and the checked-out branch, using the git CLI.</summary>
    public static async Task<RepoFolderInfo?> DetectAsync(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;

        var (ok, url) = await Proc.RunAsync("git", "remote get-url origin", folder);
        if (!ok || ParseGitHubRemote(url) is not { } repo) return null;

        var (bok, branch) = await Proc.RunAsync("git", "rev-parse --abbrev-ref HEAD", folder);
        return new RepoFolderInfo(folder, repo, bok && branch != "HEAD" ? branch : null);
    }

    public static string? ParseGitHubRemote(string url)
    {
        var m = RemoteRegex().Match(url.Trim());
        return m.Success ? $"{m.Groups["owner"].Value}/{m.Groups["name"].Value}" : null;
    }

    // https://github.com/o/r(.git), git@github.com:o/r(.git), ssh://git@github.com/o/r(.git)
    [GeneratedRegex(@"github\.com[:/](?<owner>[^/\s]+)/(?<name>[^/\s]+?)(\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteRegex();
}
