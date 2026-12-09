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
/// where the viewer left off.
/// </summary>
public sealed class MidRollService : IHostedService
{
    private static readonly long TicksPerMinute = TimeSpan.TicksPerMinute;

    // Don't start a break this close to the end of a movie (credits).
    private static readonly long EndGuardTicks = 5 * TicksPerMinute;

    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<MidRollService> _logger;
    private readonly ConcurrentDictionary<string, SessionState> _states = new();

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

    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        _states.TryRemove(e.SessionInfo.Id, out _);
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is null || e.Session is null)
        {
            return;
        }

        if (_states.TryGetValue(e.Session.Id, out var state) && state.ResumeItemId == e.Item.Id)
        {
            // Give the player a moment to load before seeking.
            _ = ResumeAfterDelay(e.Session.Id, state, TimeSpan.FromSeconds(2));
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        var item = e.Item;
        var session = e.Session;
        var config = Plugin.Instance?.Configuration;

        if (item is null || session is null || config is null || AdRotation.IsAd(item) || e.PlaybackPositionTicks is not long position)
        {
            return;
        }

        var state = _states.GetOrAdd(session.Id, _ => new SessionState());

        lock (state)
        {
            // Back on the video after a break: make sure we've jumped back.
            if (state.ResumeItemId == item.Id)
            {
                if (position < state.ResumeTicks - TicksPerMinute)
                {
                    _ = ResumeAfterDelay(session.Id, state, TimeSpan.Zero);
                }

                return;
            }

            var breaks = GetBreakPoints(item, config);
            if (breaks.Count == 0)
            {
                return;
            }

            // New video: breaks already behind the start point (e.g. resuming
            // halfway through) count as done, so we don't fire one instantly.
            if (state.ItemId != item.Id)
            {
                state.ItemId = item.Id;
                state.BreaksDone.Clear();
                for (var i = 0; i < breaks.Count; i++)
                {
                    if (position >= breaks[i])
                    {
                        state.BreaksDone.Add(i);
                    }
                }

                return;
            }

            if (e.IsPaused)
            {
                return;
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
                return;
            }

            var adIds = AdRotation.Next(config.AdsPerBreak)
                .Select(path => _libraryManager.FindByPath(path, false))
                .Where(ad => ad is not null)
                .Select(ad => ad!.Id)
                .ToArray();

            if (adIds.Length == 0)
            {
                _logger.LogWarning("Ad Roll: no ad items found. Is the ad folder added as a Jellyfin library and scanned?");
                return;
            }

            state.ResumeItemId = item.Id;
            state.ResumeTicks = position;
            state.ResumeSent = 0;

            _logger.LogInformation("Ad Roll: mid-roll break {Break} in {Item} for session {Session}", due + 1, item.Name, session.Id);

            _ = SendBreak(session.Id, adIds, item.Id);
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

    private static List<long> GetBreakPoints(BaseItem item, Configuration.PluginConfiguration config)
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

        public int ResumeSent;
    }
}
