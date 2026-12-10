using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AdRoll;

/// <summary>
/// Keeps the ads library off every user's home screen: excludes it from
/// "My Media" and from "Recently Added" (Latest). Runs shortly after startup
/// and then every hour, so new users are covered too. Users keep access to
/// the library, which mid-roll ads need.
/// </summary>
public sealed class HideAdsLibraryService : IHostedService, IDisposable
{
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<HideAdsLibraryService> _logger;
    private readonly CancellationTokenSource _stop = new();

    public HideAdsLibraryService(IUserManager userManager, ILibraryManager libraryManager, ILogger<HideAdsLibraryService> logger)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = RunAsync(_stop.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose() => _stop.Dispose();

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            // Let Jellyfin finish starting up first.
            await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);

            using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
            do
            {
                await HideAsync().ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task HideAsync()
    {
        try
        {
            if (Plugin.Instance?.Configuration.HideAdsLibrary != true || FindAdsLibraryId() is not Guid libraryId)
            {
                return;
            }

            foreach (var user in _userManager.GetUsers().ToList())
            {
                var changed = AddExclude(user, PreferenceKind.MyMediaExcludes, libraryId)
                            | AddExclude(user, PreferenceKind.LatestItemExcludes, libraryId);

                if (changed)
                {
                    await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
                    _logger.LogInformation("Ad Roll: hid the ads library from {User}'s home screen", user.Username);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ad Roll: couldn't hide the ads library from home screens");
        }
    }

    private static bool AddExclude(Jellyfin.Database.Implementations.Entities.User user, PreferenceKind kind, Guid libraryId)
    {
        var current = user.GetPreferenceValues<Guid>(kind);
        if (current.Contains(libraryId))
        {
            return false;
        }

        user.SetPreference(kind, current.Append(libraryId).ToArray());
        return true;
    }

    /// <summary>The library whose folder is the configured ad folder.</summary>
    private Guid? FindAdsLibraryId()
    {
        var folder = AdRotation.AdFolder;
        if (folder is null)
        {
            return null;
        }

        static string Clean(string p) => Path.GetFullPath(p).TrimEnd('/', '\\');
        var target = Clean(folder);

        foreach (var library in _libraryManager.GetVirtualFolders())
        {
            if (library.Locations.Any(l => string.Equals(Clean(l), target, StringComparison.Ordinal))
                && Guid.TryParse(library.ItemId, out var id))
            {
                return id;
            }
        }

        _logger.LogWarning("Ad Roll: no library uses the ad folder {Folder}, so there's nothing to hide", folder);
        return null;
    }
}
