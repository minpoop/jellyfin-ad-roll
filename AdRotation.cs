using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.AdRoll;

/// <summary>
/// Shared ad rotation for pre-rolls and mid-rolls.
/// Two pools: the main ad folder (files directly inside it) and the featured
/// folder (your own ads, "mine" inside the ad folder by default). Each ad slot
/// picks the featured pool with the configured chance, e.g. 10% = 1 in 10.
/// Within each pool ads play in a shuffled order, and every ad plays once
/// before any ad in that pool repeats.
/// </summary>
public static class AdRotation
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".ts"
    };

    private static readonly object RotationLock = new();
    private static readonly Dictionary<string, Queue<string>> Rotations = new(StringComparer.Ordinal);

    public static string? AdFolder
    {
        get
        {
            var folder = Plugin.Instance?.Configuration.AdFolder;
            return string.IsNullOrWhiteSpace(folder) ? null : Clean(folder);
        }
    }

    /// <summary>Your own ads. Defaults to "mine" inside the ad folder.</summary>
    public static string? FeaturedFolder
    {
        get
        {
            var config = Plugin.Instance?.Configuration;
            if (config is null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(config.FeaturedAdFolder))
            {
                return Clean(config.FeaturedAdFolder);
            }

            return AdFolder is null ? null : Path.Combine(AdFolder, "mine");
        }
    }

    /// <summary>True when this user is on the ad-free list in the settings.</summary>
    public static bool IsAdFree(Guid userId)
    {
        var list = Plugin.Instance?.Configuration.AdFreeUsers;
        return list is not null && list.Any(s => Guid.TryParse(s, out var id) && id == userId);
    }

    /// <summary>True when the item is one of the ads (so ads never get ads).</summary>
    public static bool IsAd(BaseItem? item)
    {
        if (item?.Path is null)
        {
            return false;
        }

        var path = Clean(item.Path);
        return IsInside(path, AdFolder) || IsInside(path, FeaturedFolder);
    }

    /// <summary>Next ad file paths. Empty when there are none.</summary>
    public static List<string> Next(int count)
    {
        var picked = new List<string>();
        if (count <= 0)
        {
            return picked;
        }

        var main = ListVideos(AdFolder);
        var featured = ListVideos(FeaturedFolder);
        var chance = Math.Clamp(Plugin.Instance?.Configuration.FeaturedChancePercent ?? 0, 0, 100);

        lock (RotationLock)
        {
            // Up to a few tries per slot, in case both pools are tiny.
            for (var tries = 0; picked.Count < count && tries < count * 4; tries++)
            {
                var useFeatured = featured.Count > 0 && (main.Count == 0 || Random.Shared.Next(100) < chance);
                var pool = useFeatured ? featured : main;
                if (pool.Count == 0)
                {
                    break;
                }

                var next = Take(useFeatured ? "featured" : "main", pool);
                if (next is not null && !picked.Contains(next))
                {
                    picked.Add(next);
                }
            }
        }

        return picked;
    }

    /// <summary>Next file from a pool's shuffled queue; refills when empty.</summary>
    private static string? Take(string key, HashSet<string> files)
    {
        if (!Rotations.TryGetValue(key, out var queue))
        {
            queue = new Queue<string>();
            Rotations[key] = queue;
        }

        for (var i = 0; i <= files.Count; i++)
        {
            if (queue.Count == 0)
            {
                foreach (var f in files.OrderBy(_ => Random.Shared.Next()))
                {
                    queue.Enqueue(f);
                }
            }

            var next = queue.Dequeue();
            if (files.Contains(next))
            {
                return next;
            }

            // File was deleted since the queue was built: try the next one.
        }

        return null;
    }

    private static HashSet<string> ListVideos(string? folder)
    {
        if (folder is null || !Directory.Exists(folder))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return Directory.EnumerateFiles(folder)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
            .Select(Clean)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsInside(string path, string? folder)
    {
        return folder is not null
            && path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string Clean(string path) => Path.GetFullPath(path).TrimEnd('/', '\\');
}
