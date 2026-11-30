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

    /// <summary>Saved views (made in the Settings window). One is active at a time; the tray menu switches.</summary>
    public List<ViewConfig> Views { get; set; } = [];

    /// <summary>Name of the view this config was resolved from (null for a config without views).</summary>
    public string? Name { get; set; }

    /// <summary>GitHub CLI login used for everything not covered by <see cref="Accounts"/>. Null = default token.</summary>
    public string? Account { get; set; }

    /// <summary>
    /// Which GitHub CLI login to use per owner (org or user), e.g. { "my-school-org": "school-login" }.
    /// Owners not listed use the default token (GITHUB_TOKEN, config token, or gh's active account).
    /// </summary>
    public Dictionary<string, string> Accounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? AccountFor(string? owner) =>
        owner is not null && Accounts.TryGetValue(owner, out var login) && !string.IsNullOrWhiteSpace(login) ? login.Trim() : null;

    /// <summary>
    /// GHTRAY_CONFIG if set; on Windows next to the exe; elsewhere $XDG_CONFIG_HOME/ghtray/config.json
    /// (normally ~/.config/ghtray/config.json).
    /// </summary>
    public static string FilePath
    {
        get
        {
            if (Environment.GetEnvironmentVariable("GHTRAY_CONFIG") is { Length: > 0 } custom) return custom;
            if (OperatingSystem.IsWindows()) return Path.Combine(AppContext.BaseDirectory, "config.json");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var root = string.IsNullOrEmpty(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
                : xdg;
            return Path.Combine(root, "ghtray", "config.json");
        }
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Reads config.json as written, without picking a view or validating. Null if there is none.</summary>
    public static AppConfig? ReadFile()
    {
        if (!File.Exists(FilePath)) return null;
        try
        {
            var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), JsonOptions)
                      ?? throw new ConfigException("config.json is empty.");
            cfg.Ci ??= new CiOptions();
            cfg.Notifications ??= new NotificationOptions();
            cfg.Views ??= [];
            cfg.Accounts = new Dictionary<string, string>(cfg.Accounts ?? [], StringComparer.OrdinalIgnoreCase);
            return cfg;
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"config.json is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>The views to edit: the saved ones, or an old-style config (top-level project/repos) as a single view.</summary>
    public List<ViewConfig> EditableViews()
    {
        var views = JsonSerializer.Deserialize<List<ViewConfig>>(JsonSerializer.Serialize(Views), JsonOptions) ?? [];
        if (views.Count == 0 && (Project is not null || Repos is not null))
        {
            var owner = Project?.Owner ?? Repos?.Names.FirstOrDefault()?.Split('/')[0];
            views.Add(new ViewConfig
            {
                Name = Project is { } p ? $"{p.Owner} #{p.Number}" : "Default",
                Account = AccountFor(owner),
                Project = Project,
                Repos = Repos,
                Ci = Ci,
            });
        }
        return views;
    }

    /// <summary>Writes views + general settings (used by the Settings window). Comments in the file are not kept.</summary>
    public static void Save(List<ViewConfig> views, NotificationOptions notifications, int pollMinutes, AppConfig? previous)
    {
        var file = new SavedConfig
        {
            Views = views,
            Notifications = notifications,
            PollMinutes = pollMinutes,
            Token = string.IsNullOrWhiteSpace(previous?.Token) ? null : previous.Token,
            Accounts = previous?.Accounts is { Count: > 0 } a ? a : null,
        };
        var json = JsonSerializer.Serialize(file, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, json + Environment.NewLine);
    }

    private sealed class SavedConfig
    {
        public List<ViewConfig> Views { get; set; } = [];
        public NotificationOptions? Notifications { get; set; }
        public int PollMinutes { get; set; }
        public string? Token { get; set; }
        public Dictionary<string, string>? Accounts { get; set; }
    }

    /// <param name="folderRepo">owner/name detected from the chosen repo folder, if any.</param>
    /// <param name="viewName">Active view; the first view if null or not found.</param>
    public static AppConfig Load(string? folderRepo, string? viewName = null)
    {
        var cfg = ReadFile();
        if (cfg is null)
        {
            if (folderRepo is null)
                throw new ConfigException("Nothing to show yet. Right-click › Settings… to pick a repo or project.");
            cfg = new AppConfig { Ci = new(), Notifications = new() }; // a repo folder alone is enough
        }

        if (cfg.Views.Count > 0)
        {
            var v = cfg.Views.FirstOrDefault(x => string.Equals(x.Name, viewName, StringComparison.OrdinalIgnoreCase)) ?? cfg.Views[0];
            cfg.Name = v.Name;
            cfg.Account = string.IsNullOrWhiteSpace(v.Account) ? null : v.Account.Trim();
            cfg.Project = v.Project;
            cfg.Repos = v.Repos;
            cfg.Ci = v.Ci ?? new CiOptions();
        }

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

/// <summary>A named selection: one account, an optional board, and repositories.</summary>
public sealed class ViewConfig
{
    public string Name { get; set; } = "";
    public string? Account { get; set; }
    public ProjectSource? Project { get; set; }
    public RepoSource? Repos { get; set; }
    public CiOptions? Ci { get; set; }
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
