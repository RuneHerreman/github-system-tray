using System.Security.Cryptography;
using System.Text;

namespace GhTray;

/// <summary>
/// Downloads avatars to disk ($XDG_CACHE_HOME/ghtray/avatars, normally ~/.cache/ghtray/avatars) so the
/// GNOME extension can show them from a local file. Files older than a day are fetched again.
/// </summary>
public static class AvatarCache
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static string Directory
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            var root = !string.IsNullOrEmpty(xdg) ? xdg
                : OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            return Path.Combine(root, "ghtray", "avatars");
        }
    }

    /// <summary>Local file for an avatar URL, downloading it if needed. Null if it can't be fetched.</summary>
    public static async Task<string?> GetAsync(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var name = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..16].ToLowerInvariant() + ".png";
        var path = Path.Combine(Directory, name);
        if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(1)) return path;
        try
        {
            var sized = url + (url.Contains('?') ? "&" : "?") + "s=96";
            var bytes = await Http.GetByteArrayAsync(sized);
            System.IO.Directory.CreateDirectory(Directory);
            var tmp = path + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes);
            File.Move(tmp, path, overwrite: true); // never leave a half-written image for the shell to read
            return path;
        }
        catch
        {
            return File.Exists(path) ? path : null; // keep a stale copy rather than nothing
        }
    }

    /// <summary>Fills <see cref="Person.AvatarPath"/> for everyone in a snapshot (in parallel).</summary>
    public static Task FillAsync(Snapshot snap) =>
        Task.WhenAll(snap.People.Where(p => !p.IsUnassigned).Select(async p => p.AvatarPath = await GetAsync(p.AvatarUrl)));
}
