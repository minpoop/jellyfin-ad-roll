using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.AdRoll.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Folder on the server that holds the ad video files.</summary>
    public string AdFolder { get; set; } = string.Empty;

    /// <summary>Ids of users who never get ads.</summary>
    public string[] AdFreeUsers { get; set; } = Array.Empty<string>();

    /// <summary>Your own ads. Empty = the "mine" folder inside the ad folder.</summary>
    public string FeaturedAdFolder { get; set; } = string.Empty;

    /// <summary>Chance (0-100) that each ad slot plays one of your own ads.</summary>
    public int FeaturedChancePercent { get; set; } = 10;

    // ---- Pre-roll (before the video) ----

    /// <summary>How many ads to play before each video. 0 = off.</summary>
    public int AdsPerPlay { get; set; } = 1;

    public bool EnableForMovies { get; set; } = true;

    public bool EnableForEpisodes { get; set; } = true;

    // ---- Mid-roll (during the video) ----

    /// <summary>Ad break halfway through each TV episode.</summary>
    public bool MidRollEpisodes { get; set; } = true;

    /// <summary>Ad breaks every N minutes in movies.</summary>
    public bool MidRollMovies { get; set; } = true;

    public int MovieIntervalMinutes { get; set; } = 30;

    /// <summary>How many ads play in each mid-roll break.</summary>
    public int AdsPerBreak { get; set; } = 1;

    // ---- Web app ad UI ----

    /// <summary>
    /// Web/desktop app plays ads in a layer over the paused video instead of
    /// switching videos, so going back to the show is instant.
    /// </summary>
    public bool WebOverlayAds { get; set; } = true;

    /// <summary>Seconds before the Skip Ad button unlocks. 0 = skip right away.</summary>
    public int SkipAfterSeconds { get; set; } = 5;

    /// <summary>Show "Ad in N" this many seconds before a mid-roll. 0 = off.</summary>
    public int MidRollWarningSeconds { get; set; } = 5;

    /// <summary>Yellow marks on the timeline where mid-roll breaks are.</summary>
    public bool ShowAdMarkers { get; set; } = true;

    /// <summary>Keep the ads library out of every user's My Media and Recently Added.</summary>
    public bool HideAdsLibrary { get; set; } = true;
}
