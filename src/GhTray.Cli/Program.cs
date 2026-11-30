using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using GhTray;

// ghtray: the GitHub side of GhTray as a command-line helper. The GNOME Shell extension runs
// `ghtray watch` and reads one JSON object per line; its preferences window uses the other commands.

var json = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};

void Emit(object value)
{
    Console.Out.WriteLine(JsonSerializer.Serialize(value, json));
    Console.Out.Flush();
}

string? Opt(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

var command = args.FirstOrDefault() ?? "help";
try
{
    switch (command)
    {
        case "watch":
            await Watch(Opt("--view"));
            return 0;

        case "snapshot":
        {
            var (cfg, snap) = await FetchOnce(Opt("--view"));
            Emit(new { type = "snapshot", activeView = cfg.Name, views = ViewNames(), snapshot = snap });
            return 0;
        }

        case "logins":
            Emit(await GitHubCatalog.ListLoginsAsync());
            return 0;

        case "projects":
        {
            var token = await GitHubCatalog.TokenAsync(Opt("--account") ?? throw new ConfigException("--account is required"));
            var (projects, note) = await GitHubCatalog.ListProjectsAsync(token);
            Emit(new { projects, note });
            return 0;
        }

        case "repos":
            Emit(await GitHubCatalog.ListReposAsync(await GitHubCatalog.TokenAsync(Opt("--account") ?? throw new ConfigException("--account is required"))));
            return 0;

        case "columns":
        {
            var token = await GitHubCatalog.TokenAsync(Opt("--account") ?? throw new ConfigException("--account is required"));
            var p = new ProjectRef(Opt("--owner-type") ?? "organization", Opt("--owner") ?? "", int.Parse(Opt("--number") ?? "0"), "", false);
            Emit(await GitHubCatalog.ListColumnsAsync(token, p, Opt("--field") ?? "Status"));
            return 0;
        }

        case "view":
        {
            var state = AppState.Load();
            state.ActiveView = args.Length > 1 ? args[1] : null;
            state.Save();
            return 0;
        }

        case "config" when args.Length > 1 && args[1] == "show":
        {
            var file = AppConfig.ReadFile();
            Emit(new
            {
                path = AppConfig.FilePath,
                exists = file is not null,
                views = file?.EditableViews() ?? [],
                notifications = file?.Notifications ?? new NotificationOptions(),
                pollMinutes = file?.PollMinutes ?? 3,
                activeView = AppState.Load().ActiveView,
            });
            return 0;
        }

        case "config" when args.Length > 1 && args[1] == "save":
        {
            // stdin: { "views": [...], "notifications": {...}, "pollMinutes": 3 }
            var input = await Console.In.ReadToEndAsync();
            var incoming = JsonSerializer.Deserialize<SavedSettings>(input, AppConfig.JsonOptions)
                           ?? throw new ConfigException("No settings on stdin.");
            AppConfig.Save(incoming.Views, incoming.Notifications ?? new(), Math.Clamp(incoming.PollMinutes, 1, 120), AppConfig.ReadFile());
            return 0;
        }

        case "config" when args.Length > 1 && args[1] == "path":
            Console.WriteLine(AppConfig.FilePath);
            return 0;

        case "version":
            Console.WriteLine(typeof(SavedSettings).Assembly.GetName().Version?.ToString(3));
            return 0;

        default:
            Console.WriteLine("""
                ghtray: GitHub "who's working on what" helper (used by the GhTray GNOME extension)

                  ghtray watch [--view NAME]     stream snapshots as JSON lines; reads "refresh" / "view NAME" on stdin
                  ghtray snapshot [--view NAME]  print one snapshot
                  ghtray view NAME               make NAME the active view
                  ghtray logins                  GitHub CLI accounts
                  ghtray projects --account L    boards the account can see
                  ghtray repos --account L       repositories the account can see
                  ghtray columns --account L --owner-type organization|user --owner O --number N
                  ghtray config show|save|path   read / write config (save reads JSON on stdin)
                """);
            return command is "help" or "--help" or "-h" ? 0 : 2;
    }
}
catch (Exception ex) when (ex is ConfigException or GitHubException or JsonException or FormatException)
{
    Emit(new { type = "error", message = ex.Message });
    return 1;
}

static List<string> ViewNames()
{
    try { return AppConfig.ReadFile()?.Views.Select(v => v.Name).ToList() ?? []; }
    catch (ConfigException) { return []; }
}

static async Task<(AppConfig Cfg, Snapshot Snap)> FetchOnce(string? view)
{
    var state = AppState.Load();
    var folder = await RepoFolder.DetectAsync(state.RepoFolder);
    var cfg = AppConfig.Load(folder?.Repo, view ?? state.ActiveView);
    var snap = await new GitHubClient(cfg).FetchAsync(folder);
    await AvatarCache.FillAsync(snap);
    return (cfg, snap);
}

async Task Watch(string? viewArg)
{
    var signals = Channel.CreateUnbounded<string>();
    var view = viewArg;
    var notifier = new Notifier();

    // Commands from the extension. When stdin closes, the extension is gone: stop too.
    _ = Task.Run(async () =>
    {
        while (await Console.In.ReadLineAsync() is { } line)
        {
            line = line.Trim();
            if (line == "refresh") signals.Writer.TryWrite("refresh");
            else if (line.StartsWith("view ", StringComparison.Ordinal))
            {
                view = line[5..].Trim();
                var state = AppState.Load();
                state.ActiveView = view;
                state.Save();
                notifier.Reset(); // don't announce what's already waiting in the other view
                signals.Writer.TryWrite("view");
            }
        }
        Environment.Exit(0);
    });

    // Reload as soon as the config file is saved (e.g. from the preferences window).
    FileSystemWatcher? watcher = null;
    try
    {
        var dir = Path.GetDirectoryName(AppConfig.FilePath)!;
        Directory.CreateDirectory(dir);
        watcher = new FileSystemWatcher(dir, Path.GetFileName(AppConfig.FilePath)) { EnableRaisingEvents = true };
        watcher.Changed += (_, _) => signals.Writer.TryWrite("config");
        watcher.Created += (_, _) => signals.Writer.TryWrite("config");
        watcher.Renamed += (_, _) => signals.Writer.TryWrite("config");
    }
    catch
    {
        // fine: the config is still read on every refresh
    }

    GitHubClient? client = null;
    var tracker = new ChangeTracker();
    string? trackerKey = null;
    var pollMinutes = 3;

    while (true)
    {
        // ---- full refresh
        try
        {
            var state = AppState.Load();
            var folder = await RepoFolder.DetectAsync(state.RepoFolder);
            var cfg = AppConfig.Load(folder?.Repo, view ?? state.ActiveView);
            var c = new GitHubClient(cfg);
            var snap = await c.FetchAsync(folder);
            await AvatarCache.FillAsync(snap);
            client = c;
            pollMinutes = cfg.PollMinutes;
            var key = $"{cfg.Name}|{cfg.Account}|{cfg.Project?.Owner}#{cfg.Project?.Number}|{string.Join(",", cfg.Repos?.Names ?? [])}";
            if (key != trackerKey)
            {
                tracker = new ChangeTracker();
                trackerKey = key;
            }
            Emit(new { type = "snapshot", activeView = cfg.Name, views = ViewNames(), snapshot = snap });
            foreach (var t in notifier.Check(cfg, snap))
                Emit(new { type = "toast", t.Title, t.Text, t.Url, t.IsError });
        }
        catch (Exception ex) when (ex is ConfigException or GitHubException)
        {
            Emit(new { type = "error", message = ex.Message, views = ViewNames() });
        }
        catch (Exception ex)
        {
            Emit(new { type = "error", message = $"Unexpected error: {ex.Message}", views = ViewNames() });
        }

        // ---- wait: a command, a config change, a detected GitHub change, or the fallback poll
        var nextFull = DateTime.Now.AddMinutes(pollMinutes);
        while (true)
        {
            var delay = Task.Delay(TimeSpan.FromSeconds(15));
            var signal = signals.Reader.WaitToReadAsync().AsTask();
            if (await Task.WhenAny(delay, signal) == signal)
            {
                await Task.Delay(300); // let bursts (file saves) settle
                while (signals.Reader.TryRead(out _)) { }
                break;
            }
            if (DateTime.Now >= nextFull) break;
            try
            {
                if (client is not null && await client.HasChangesAsync(tracker)) break;
            }
            catch
            {
                // the next full refresh reports problems
            }
        }
    }
}

sealed class SavedSettings
{
    public List<ViewConfig> Views { get; set; } = [];
    public NotificationOptions? Notifications { get; set; }
    public int PollMinutes { get; set; } = 3;
}
