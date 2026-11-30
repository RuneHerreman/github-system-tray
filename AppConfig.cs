using System.Reflection;
using System.Text.Json;

namespace GhTray;

public sealed class ConfigException(string message) : Exception(message);

public sealed class AppConfig
{
    public ProjectSource? Project { get; set; }
    public RepoSource? Repos { get; set; }
    public int PollMinutes { get; set; } = 5;
    public string? Token { get; set; }

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config.json");

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppConfig Load()
    {
        if (!File.Exists(FilePath))
            throw new ConfigException("No config.json yet. Right-click the icon and choose Edit config.");

        AppConfig? cfg;
        try
        {
            cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"config.json is not valid JSON: {ex.Message}");
        }

        if (cfg is null) throw new ConfigException("config.json is empty.");
        cfg.Validate();
        return cfg;
    }

    private void Validate()
    {
        if (Project is null && Repos is null)
            throw new ConfigException("config.json needs a \"project\" or a \"repos\" section.");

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
            if (r.Names.Count == 0)
                throw new ConfigException("repos.names is empty.");
            foreach (var n in r.Names)
                if (n.Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
                    throw new ConfigException($"repos.names: \"{n}\" should look like owner/name.");
        }

        PollMinutes = Math.Clamp(PollMinutes, 1, 24 * 60);
    }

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
    public List<string> ActiveStatuses { get; set; } = ["In Progress"];
    public bool IncludeDrafts { get; set; } = true;
}

public sealed class RepoSource
{
    public List<string> Names { get; set; } = [];
    public bool IncludePullRequests { get; set; } = true;
    public bool IncludeAssignedIssues { get; set; } = true;
    public int CommitDays { get; set; }
}
