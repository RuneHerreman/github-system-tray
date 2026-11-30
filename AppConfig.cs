using System.Reflection;
using System.Text.Json;

namespace GhTray;

public sealed class ConfigException(string message) : Exception(message);

public sealed class AppConfig
{
    public ProjectSource? Project { get; set; }
    public RepoSource? Repos { get; set; }
    public CiOptions Ci { get; set; } = new();
    public NotificationOptions Notifications { get; set; } = new();
    public int PollMinutes { get; set; } = 3;
    public string? Token { get; set; }

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config.json");

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <param name="folderRepo">owner/name detected from the chosen repo folder, if any.</param>
    public static AppConfig Load(string? folderRepo)
    {
        AppConfig cfg;
        if (!File.Exists(FilePath))
        {
            if (folderRepo is null)
                throw new ConfigException("No config.json and no repo folder. Right-click › Choose repo folder, or Edit config.");
            cfg = new AppConfig(); // a repo folder alone is enough
        }
        else
        {
            try
            {
                cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), JsonOptions)
                      ?? throw new ConfigException("config.json is empty.");
            }
            catch (JsonException ex)
            {
                throw new ConfigException($"config.json is not valid JSON: {ex.Message}");
            }
        }

        cfg.Ci ??= new CiOptions();
        cfg.Notifications ??= new NotificationOptions();

        if (folderRepo is not null)
        {
            cfg.Repos ??= new RepoSource();
            if (!cfg.Repos.Names.Contains(folderRepo, StringComparer.OrdinalIgnoreCase))
                cfg.Repos.Names.Insert(0, folderRepo);
        }

        cfg.Validate();
        return cfg;
    }

    private void Validate()
    {
        if (Project is null && Repos is null)
            throw new ConfigException("config.json needs a \"project\" or \"repos\" section (or choose a repo folder).");

        if (Project is { } p)
        {
            p.OwnerType = p.OwnerType.Trim().ToLowerInvariant();
            if (p.OwnerType is not ("organization" or "user"))
                throw new ConfigException("project.ownerType must be \"organization\" or \"user\".");
            if (string.IsNullOrWhiteSpace(p.Owner))
                throw new ConfigException("project.owner is empty.");
            if (p.Number <= 0)
                throw new ConfigException("project.number must be the project's number (from its URL).");
            if (p.ActiveStatuses.Count == 0)
                throw new ConfigException("project.activeStatuses is empty.");
        }

        if (Repos is { } r)
        {
            if (r.Names.Count == 0 && Project is null)
                throw new ConfigException("repos.names is empty.");
            foreach (var n in r.Names)
                if (n.Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
                    throw new ConfigException($"repos.names: \"{n}\" should look like owner/name.");
            r.CommitDays = Math.Clamp(r.CommitDays, 0, 90);
        }

        PollMinutes = Math.Clamp(PollMinutes, 1, 24 * 60);
    }

    /// <summary>The repo whose CI is shown: the chosen folder's repo, else the first configured repo.</summary>
    public string? PrimaryRepo => Repos?.Names.FirstOrDefault();

    public static string ExampleText()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("config.example.json");
        if (s is null) return "{\n}\n";
        using var reader = new StreamReader(s);
        return reader.ReadToEnd();
    }
}

public sealed class ProjectSource
{
    public string OwnerType { get; set; } = "organization";
    public string Owner { get; set; } = "";
    public int Number { get; set; }
    public string StatusField { get; set; } = "Status";

    /// <summary>Board columns that count as active. Names containing "review" / "block" get those dot colours.</summary>
    public List<string> ActiveStatuses { get; set; } = ["In Progress", "In Review", "Blocked"];
    public bool IncludeDrafts { get; set; } = true;
}

public sealed class RepoSource
{
    public List<string> Names { get; set; } = [];
    public bool IncludePullRequests { get; set; } = true;
    public bool IncludeAssignedIssues { get; set; } = true;

    /// <summary>People who committed to the default branch in this window show as grey (idle) faces.</summary>
    public int CommitDays { get; set; } = 14;
    public List<string> BlockedLabels { get; set; } = ["blocked"];
}

public sealed class CiOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>GitHub deployment environment for the "prod · N commits behind" line. Empty to hide.</summary>
    public string? DeployEnvironment { get; set; } = "production";
}

public sealed class NotificationOptions
{
    public bool MainFailed { get; set; } = true;
    public bool ReviewRequested { get; set; } = true;
}
