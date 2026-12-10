using System.Collections.Concurrent;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AdRoll;

/// <summary>
/// Mid-roll ads. Watches playback progress on every session. When a viewer
/// passes a break point, it tells their player to play
/// [ad(s), the same video], and when the video starts again it seeks back to
/// where the viewer left off. The web client script (client.js) can also ask
/// for a break at the exact moment, and asks for skips.
/// </summary>
public sealed class MidRollService : IHostedService
{
    private static readonly long TicksPerMinute = TimeSpan.TicksPerMinute;

    // Don't start a break this close to the end of a movie (credits).
    private static readonly long EndGuardTicks = 5 * TicksPerMinute;

    // A break counts as "already passed" on a new video only if the viewer
    // starts more than this far past it (so a break right at the start of
    // playback reporting isn't swallowed).
    private static readonly long StartGraceTicks = TimeSpan.FromSeconds(15).Ticks;

    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<MidRollService> _logger;
    private readonly ConcurrentDictionary<string, SessionState> _states = new();

    // Sessions whose web client plays ads itself as an overlay (last time seen).
    private readonly ConcurrentDictionary<string, DateTime> _overlaySeen = new();

    // Sessions whose app runs its own ad breaks (the Ad Roll Roku app).
    private readonly ConcurrentDictionary<string, DateTime> _selfManagedSeen = new();

    public MidRollService(ISessionManager sessionManager, ILibraryManager libraryManager, ILogger<MidRollService> logger)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.SessionEnded += OnSessionEnded;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.SessionEnded -= OnSessionEnded;
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- events

    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        _states.TryRemove(e.SessionInfo.Id, out _);
        _overlaySeen.TryRemove(e.SessionInfo.Id, out _);
        _selfManagedSeen.TryRemove(e.SessionInfo.Id, out _);
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is null || e.Session is null)
        {
            return;
        }

        if (!_states.TryGetValue(e.Session.Id, out var state))
        {
            return;
        }

        if (state.ResumeItemId == e.Item.Id)
        {
            // Give the player a moment to load before seeking. (Skipped if the
            // web client already restarted the video at the right spot.)
            _ = ResumeAfterDelay(e.Session.Id, state, TimeSpan.FromSeconds(2));
        }
        else if (state.ResumeItemId is not null && !AdRotation.IsAd(e.Item))
        {
            // The viewer left the break for something else: forget the old break.
            lock (state)
            {
                state.ResumeItemId = null;
            }
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is null || e.Session is null || e.PlaybackPositionTicks is not long position)
        {
            return;
        }

        TryStartBreak(e.Session.Id, e.Session.UserId, e.Item, position, e.IsPaused);
    }

    // ------------------------------------------------------- client requests

    /// <summary>What the web client needs to draw the ad UI for its own session.</summary>
    public ClientState? GetClientState(string deviceId, Guid userId, bool overlay, Guid? itemId = null, bool selfManaged = false)
    {
        var session = FindSession(deviceId, userId);

        // The Roku app asks about the video it's loading by id, which may not
        // be the session's now-playing item yet.
        var item = itemId is Guid id && id != Guid.Empty ? _libraryManager.GetItemById(id) : session?.FullNowPlayingItem;
        var config = Plugin.Instance?.Configuration;
        if (item is null || config is null)
        {
            return null;
        }

        if (session is not null && overlay && config.WebOverlayAds)
        {
            _overlaySeen[session.Id] = DateTime.UtcNow;
        }

        if (session is not null && selfManaged)
        {
            _selfManagedSeen[session.Id] = DateTime.UtcNow;
        }

        var isAd = AdRotation.IsAd(item);
        var adFree = AdRotation.IsAdFree(userId);
        var breaks = isAd || adFree ? new List<long>() : GetBreakPoints(item, config);
        var done = new List<int>();

        if (session is not null && _states.TryGetValue(session.Id, out var state))
        {
            lock (state)
            {
                if (state.ItemId == item.Id)
                {
                    done.AddRange(state.BreaksDone);
                }
            }
        }

        return new ClientState
        {
            ItemId = item.Id,
            IsAd = isAd,
            RunTimeTicks = item.RunTimeTicks ?? 0,
            PositionTicks = session?.PlayState?.PositionTicks ?? 0,
            IsPaused = session?.PlayState?.IsPaused ?? false,
            Breaks = breaks,
            BreaksDone = done,
            OverlayMode = config.WebOverlayAds,
            PreRoll = !isAd && !adFree && config.AdsPerPlay > 0 && (item switch
            {
                Movie => config.EnableForMovies,
                Episode => config.EnableForEpisodes,
                _ => false
            }),
            AdsPerPlay = Math.Max(0, config.AdsPerPlay),
            AdsPerBreak = Math.Max(1, config.AdsPerBreak),
            SkipAfterSeconds = Math.Max(0, config.SkipAfterSeconds),
            WarningSeconds = Math.Max(0, config.MidRollWarningSeconds),
            ShowMarkers = config.ShowAdMarkers
        };
    }

    /// <summary>Ad items for the web client to play itself as an overlay.</summary>
    public List<Guid> NextAdIds(int count)
    {
        return AdRotation.Next(Math.Clamp(count, 1, 10))
            .Select(path => _libraryManager.FindByPath(path, false))
            .Where(ad => ad is not null)
            .Select(ad => ad!.Id)
            .ToList();
    }

    /// <summary>The web client played (or started) break number <paramref name="index"/> itself.</summary>
    public bool MarkBreakDone(string deviceId, Guid userId, int index, Guid? itemId = null)
    {
        var session = FindSession(deviceId, userId);
        var item = itemId is Guid id && id != Guid.Empty ? _libraryManager.GetItemById(id) : session?.FullNowPlayingItem;
        if (session is null || item is null || index < 0)
        {
            return false;
        }

        var state = _states.GetOrAdd(session.Id, _ => new SessionState());
        lock (state)
        {
            if (state.ItemId != item.Id)
            {
                state.ItemId = item.Id;
                state.BreaksDone.Clear();
            }

            state.BreaksDone.Add(index);
        }

        return true;
    }

    private bool IsOverlaySession(string sessionId)
    {
        var window = TimeSpan.FromSeconds(8);
        if (_selfManagedSeen.TryGetValue(sessionId, out var self) && DateTime.UtcNow - self < window)
        {
            return true;
        }

        return Plugin.Instance?.Configuration.WebOverlayAds == true
            && _overlaySeen.TryGetValue(sessionId, out var seen)
            && DateTime.UtcNow - seen < window;
    }

    /// <summary>The web client reached a break point: start the break now.</summary>
    public bool StartBreakFromClient(string deviceId, Guid userId, long positionTicks)
    {
        var session = FindSession(deviceId, userId);
        var item = session?.FullNowPlayingItem;
        return session is not null && item is not null && TryStartBreak(session.Id, userId, item, positionTicks, false);
    }

    /// <summary>Skip button: move on from the current ad.</summary>
    public async Task<bool> SkipAd(string deviceId, Guid userId)
    {
        var session = FindSession(deviceId, userId);
        if (session is null || !AdRotation.IsAd(session.FullNowPlayingItem))
        {
            return false;
        }

        // Last ad of a mid-roll: go straight back into the video at the right spot.
        if (await ResumeIfLastAd(session).ConfigureAwait(false))
        {
            return true;
        }

        try
        {
            var next = new PlaystateRequest { Command = PlaystateCommand.NextTrack };
            await _sessionManager.SendPlaystateCommand(null, session.Id, next, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ad Roll: could not skip ad on session {Session}", session.Id);
            return false;
        }
    }

    /// <summary>
    /// The web client says the current ad is about to end. If it's the last
    /// ad of a mid-roll, start the video directly at the resume point, so it
    /// doesn't load at 0:00 first and then jump.
    /// </summary>
    public Task<bool> AdEnding(string deviceId, Guid userId)
    {
        var session = FindSession(deviceId, userId);
        return session is null ? Task.FromResult(false) : ResumeIfLastAd(session);
    }

    private async Task<bool> ResumeIfLastAd(SessionInfo session)
    {
        var current = session.FullNowPlayingItem;
        if (current is null || !_states.TryGetValue(session.Id, out var state))
        {
            return false;
        }

        Guid videoId;
        long ticks;
        lock (state)
        {
            if (state.ResumeItemId is not Guid id || state.BreakAdIds.Length == 0 || state.BreakAdIds[^1] != current.Id)
            {
                return false;
            }

            videoId = id;
            ticks = state.ResumeTicks;
        }

        // Claim the resume so the fallback seek doesn't also fire.
        if (Interlocked.Exchange(ref state.ResumeSent, 1) == 1)
        {
            return false;
        }

        try
        {
            var request = new PlayRequest
            {
                ItemIds = new[] { videoId },
                StartPositionTicks = ticks,
                PlayCommand = PlayCommand.PlayNow
            };

            await _sessionManager.SendPlayCommand(null, session.Id, request, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ad Roll: could not resume video on session {Session}", session.Id);
            Interlocked.Exchange(ref state.ResumeSent, 0);
            return false;
        }
        finally
        {
            lock (state)
            {
                if (state.ResumeSent == 1)
                {
                    state.ResumeItemId = null;
                }
            }
        }
    }

    private SessionInfo? FindSession(string deviceId, Guid userId)
    {
        // Only the viewer's own session: nobody can skip or trigger ads for someone else.
        return _sessionManager.Sessions.FirstOrDefault(s =>
            string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal) && s.UserId == userId);
    }

    // ------------------------------------------------------------ the break

    private bool TryStartBreak(string sessionId, Guid userId, BaseItem item, long position, bool isPaused)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || AdRotation.IsAd(item) || AdRotation.IsAdFree(userId))
        {
            return false;
        }

        var state = _states.GetOrAdd(sessionId, _ => new SessionState());

        lock (state)
        {
            // Back on the video after a break: make sure we've jumped back.
            if (state.ResumeItemId == item.Id)
            {
                if (position < state.ResumeTicks - TicksPerMinute)
                {
                    _ = ResumeAfterDelay(sessionId, state, TimeSpan.Zero);
                }

                return false;
            }

            var breaks = GetBreakPoints(item, config);
            if (breaks.Count == 0)
            {
                return false;
            }

            // New video: breaks well behind the start point (e.g. resuming
            // halfway through) count as done, so we don't fire one instantly.
            if (state.ItemId != item.Id)
            {
                state.ItemId = item.Id;
                state.BreaksDone.Clear();
                for (var i = 0; i < breaks.Count; i++)
                {
                    if (position - StartGraceTicks >= breaks[i])
                    {
                        state.BreaksDone.Add(i);
                    }
                }
            }

            // This viewer's web app plays the ads itself as an overlay.
            if (IsOverlaySession(sessionId))
            {
                return false;
            }

            if (isPaused)
            {
                return false;
            }

            // Latest break we've passed that hasn't played yet. Passing
            // several at once (seeking) plays one break, not a pile of them.
            var due = -1;
            for (var i = 0; i < breaks.Count; i++)
            {
                if (position >= breaks[i] && !state.BreaksDone.Contains(i))
                {
                    state.BreaksDone.Add(i);
                    due = i;
                }
            }

            if (due < 0)
            {
                return false;
            }

            var adIds = AdRotation.Next(config.AdsPerBreak)
                .Select(path => _libraryManager.FindByPath(path, false))
                .Where(ad => ad is not null)
                .Select(ad => ad!.Id)
                .ToArray();

            if (adIds.Length == 0)
            {
                _logger.LogWarning("Ad Roll: no ad items found. Is the ad folder added as a Jellyfin library and scanned?");
                return false;
            }

            state.ResumeItemId = item.Id;
            state.ResumeTicks = position;
            state.ResumeSent = 0;
            state.BreakAdIds = adIds;

            _logger.LogInformation("Ad Roll: mid-roll break {Break} in {Item} for session {Session}", due + 1, item.Name, sessionId);

            _ = SendBreak(sessionId, adIds, item.Id);
            return true;
        }
    }

    private async Task SendBreak(string sessionId, Guid[] adIds, Guid itemId)
    {
        try
        {
            var request = new PlayRequest
            {
                ItemIds = adIds.Append(itemId).ToArray(),
                PlayCommand = PlayCommand.PlayNow
            };

            await _sessionManager.SendPlayCommand(null, sessionId, request, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Usually a client that doesn't support remote control.
            _logger.LogWarning(ex, "Ad Roll: could not start mid-roll on session {Session}", sessionId);
            if (_states.TryGetValue(sessionId, out var state))
            {
                lock (state)
                {
                    state.ResumeItemId = null;
                }
            }
        }
    }

    private async Task ResumeAfterDelay(string sessionId, SessionState state, TimeSpan delay)
    {
        // Only one resume per break.
        if (Interlocked.Exchange(ref state.ResumeSent, 1) == 1)
        {
            return;
        }

        long ticks;
        lock (state)
        {
            ticks = state.ResumeTicks;
        }

        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }

            var seek = new PlaystateRequest
            {
                Command = PlaystateCommand.Seek,
                SeekPositionTicks = ticks
            };

            await _sessionManager.SendPlaystateCommand(null, sessionId, seek, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ad Roll: could not seek back after break on session {Session}", sessionId);
        }
        finally
        {
            lock (state)
            {
                state.ResumeItemId = null;
            }
        }
    }

    public static List<long> GetBreakPoints(BaseItem item, Configuration.PluginConfiguration config)
    {
        var points = new List<long>();
        var runtime = item.RunTimeTicks ?? 0;
        if (runtime <= 0)
        {
            return points;
        }

        switch (item)
        {
            case Episode when config.MidRollEpisodes:
                points.Add(runtime / 2);
                break;

            case Movie when config.MidRollMovies && config.MovieIntervalMinutes > 0:
                var interval = config.MovieIntervalMinutes * TicksPerMinute;
                for (var t = interval; t < runtime - EndGuardTicks; t += interval)
                {
                    points.Add(t);
                }

                break;
        }

        return points;
    }

    private sealed class SessionState
    {
        public Guid ItemId { get; set; }

        public HashSet<int> BreaksDone { get; } = new();

        public Guid? ResumeItemId { get; set; }

        public long ResumeTicks { get; set; }

        public Guid[] BreakAdIds { get; set; } = Array.Empty<Guid>();

        public int ResumeSent;
    }
}

/// <summary>Sent to the web client every second while something plays.</summary>
public sealed class ClientState
{
    public Guid ItemId { get; set; }

    public bool IsAd { get; set; }

    public bool OverlayMode { get; set; }

    public bool PreRoll { get; set; }

    public int AdsPerPlay { get; set; }

    public int AdsPerBreak { get; set; }

    public long RunTimeTicks { get; set; }

    public long PositionTicks { get; set; }

    public bool IsPaused { get; set; }

    public List<long> Breaks { get; set; } = new();

    public List<int> BreaksDone { get; set; } = new();

    public int SkipAfterSeconds { get; set; }

    public int WarningSeconds { get; set; }

    public bool ShowMarkers { get; set; }
}
