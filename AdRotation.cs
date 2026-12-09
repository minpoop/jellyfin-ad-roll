using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.AdRoll;

/// <summary>
/// Shared ad rotation for pre-rolls and mid-rolls. Ads play in a shuffled
/// order, and every ad plays once before any ad repeats.
/// </summary>
public static class AdRotation
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".ts"
    };

    private static readonly object RotationLock = new();
    private static readonly Queue<string> Rotation = new();

    public static string? AdFolder
    {
        get
        {
            var folder = Plugin.Instance?.Configuration.AdFolder;
            return string.IsNullOrWhiteSpace(folder) ? null : Path.GetFullPath(folder);
        }
    }

    /// <summary>True when the item is one of the ads (so ads never get ads).</summary>
    public static bool IsAd(BaseItem? item)
    {
        var folder = AdFolder;
        if (item?.Path is null || folder is null)
        {
            return false;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(item.Path));
        return string.Equals(dir?.TrimEnd(Path.DirectorySeparatorChar), folder.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);
    }

    /// <summary>Next ad file paths from the rotation. Empty when there are none.</summary>
    public static List<string> Next(int count)
    {
        var folder = AdFolder;
        if (count <= 0 || folder is null || !Directory.Exists(folder))
        {
            return new List<string>();
        }

        var files = Directory.EnumerateFiles(folder)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
            .ToHashSet(StringComparer.Ordinal);

        if (files.Count == 0)
        {
            return new List<string>();
        }

        count = Math.Min(count, files.Count);
        var picked = new List<string>(count);

        lock (RotationLock)
        {
            while (picked.Count < count)
            {
                if (Rotation.Count == 0)
                {
                    foreach (var f in files.OrderBy(_ => Random.Shared.Next()))
                    {
                        Rotation.Enqueue(f);
                    }
                }

                var next = Rotation.Dequeue();

                // Skip deleted files and repeats within one break.
                if (files.Contains(next) && !picked.Contains(next))
                {
                    picked.Add(next);
                }
            }
        }

        return picked;
    }
}
