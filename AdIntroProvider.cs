using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
// Jellyfin 10.10: Jellyfin.Data.Entities
// Jellyfin 10.11: Jellyfin.Database.Implementations.Entities
using User = Jellyfin.Data.Entities.User;

namespace Jellyfin.Plugin.AdRoll;

/// <summary>
/// Pre-roll ads: hooks into Jellyfin's intro system (Cinema Mode).
/// </summary>
public class AdIntroProvider : IIntroProvider
{
    private readonly ILogger<AdIntroProvider> _logger;

    public AdIntroProvider(ILogger<AdIntroProvider> logger)
    {
        _logger = logger;
    }

    public string Name => "Ad Roll";

    public Task<IEnumerable<IntroInfo>> GetIntros(BaseItem item, User user)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || AdRotation.IsAd(item))
        {
            return Task.FromResult(Enumerable.Empty<IntroInfo>());
        }

        var eligible = item switch
        {
            Movie => config.EnableForMovies,
            Episode => config.EnableForEpisodes,
            _ => false
        };

        if (!eligible)
        {
            return Task.FromResult(Enumerable.Empty<IntroInfo>());
        }

        var ads = AdRotation.Next(config.AdsPerPlay);
        if (ads.Count == 0)
        {
            _logger.LogWarning("Ad Roll: no ads found in {Folder}", config.AdFolder);
        }
        else
        {
            _logger.LogInformation("Ad Roll: pre-roll {Ads} before {Item}", string.Join(", ", ads.Select(Path.GetFileName)), item.Name);
        }

        return Task.FromResult(ads.Select(p => new IntroInfo { Path = p }));
    }
}
