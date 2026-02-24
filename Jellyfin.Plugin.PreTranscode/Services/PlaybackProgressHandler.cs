using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PreTranscode.Services;

/// <summary>
/// Monitors playback progress events and triggers pre-transcoding when credits are detected.
/// </summary>
public class PlaybackProgressHandler : IHostedService, IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly CreditsDetectionService _creditsDetection;
    private readonly NextEpisodeResolver _nextEpisodeResolver;
    private readonly PreTranscodeScheduler _scheduler;
    private readonly ILogger<PlaybackProgressHandler> _logger;
    private bool _stopped;
    private bool _disposed;

    /// <summary>
    /// Tracks sessions that have already triggered a pre-transcode for their current episode.
    /// Key is "{SessionId}:{EpisodeId}" to debounce per session+episode combo.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _triggeredSessions = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackProgressHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="creditsDetection">Credits detection service.</param>
    /// <param name="nextEpisodeResolver">Next episode resolver.</param>
    /// <param name="scheduler">Pre-transcode scheduler.</param>
    /// <param name="logger">Logger instance.</param>
    public PlaybackProgressHandler(
        ISessionManager sessionManager,
        CreditsDetectionService creditsDetection,
        NextEpisodeResolver nextEpisodeResolver,
        PreTranscodeScheduler scheduler,
        ILogger<PlaybackProgressHandler> logger)
    {
        _sessionManager = sessionManager;
        _creditsDetection = creditsDetection;
        _nextEpisodeResolver = nextEpisodeResolver;
        _scheduler = scheduler;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Pre-Transcode playback progress handler started");
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Pre-Transcode playback progress handler stopped");
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _stopped = true;
        return Task.CompletedTask;
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            OnPlaybackProgressCore(e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in Pre-Transcode playback progress handler");
        }
    }

    private void OnPlaybackProgressCore(PlaybackProgressEventArgs e)
    {
        if (Plugin.Instance?.Configuration.EnablePreTranscoding != true)
        {
            return;
        }

        // Only process TV episodes
        if (e.Item is not Episode episode)
        {
            return;
        }

        // Need a playback position to check against credits
        if (!e.PlaybackPositionTicks.HasValue)
        {
            return;
        }

        // Skip paused sessions
        if (e.IsPaused)
        {
            return;
        }

        string sessionKey = $"{e.Session?.Id}:{episode.Id}";

        // Debounce: skip if we've already triggered for this session+episode
        if (_triggeredSessions.ContainsKey(sessionKey))
        {
            return;
        }

        // Check if we're in the credits region
        if (!_creditsDetection.IsInCredits(episode, e.PlaybackPositionTicks.Value))
        {
            return;
        }

        // Mark as triggered to prevent duplicate triggers
        if (!_triggeredSessions.TryAdd(sessionKey, true))
        {
            return;
        }

        _logger.LogInformation(
            "Credits detected for {EpisodeName} (S{Season}E{Episode}) in session {SessionId} at position {PositionTicks}",
            episode.Name,
            episode.ParentIndexNumber,
            episode.IndexNumber,
            e.Session?.Id,
            e.PlaybackPositionTicks.Value);

        // Determine user ID from the session
        Guid userId = e.Session?.UserId ?? Guid.Empty;

        // Resolve the next episode (with user-aware watched-episode skipping)
        Episode? nextEpisode = _nextEpisodeResolver.GetNextEpisode(episode, userId != Guid.Empty ? userId : null);
        if (nextEpisode == null)
        {
            _logger.LogDebug(
                "No next episode found after {EpisodeName} (S{Season}E{Episode})",
                episode.Name,
                episode.ParentIndexNumber,
                episode.IndexNumber);
            return;
        }

        _logger.LogInformation(
            "Scheduling pre-transcode for next episode: {NextEpisodeName} (S{Season}E{Episode})",
            nextEpisode.Name,
            nextEpisode.ParentIndexNumber,
            nextEpisode.IndexNumber);

        PreTranscodeJob job = new PreTranscodeJob
        {
            EpisodeId = nextEpisode.Id,
            UserId = userId,
            SessionId = e.Session?.Id ?? string.Empty,
            DurationMinutes = Plugin.Instance?.Configuration.PreTranscodeMinutes ?? 5,
            DeviceProfileId = e.Session?.DeviceId ?? string.Empty
        };

        _scheduler.EnqueueJob(job);
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is not Episode episode)
        {
            return;
        }

        string sessionKey = $"{e.Session?.Id}:{episode.Id}";

        // Clean up the trigger tracking for this session+episode
        _triggeredSessions.TryRemove(sessionKey, out _);

        // Cancel any pending pre-transcode jobs for this session if the user stopped watching
        if (e.Session?.Id != null)
        {
            _logger.LogDebug(
                "Playback stopped for {EpisodeName} in session {SessionId}, cleaning up",
                episode.Name,
                e.Session.Id);

            _scheduler.CancelJobsForSession(e.Session.Id);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases managed resources.
    /// </summary>
    /// <param name="disposing">Whether managed resources should be disposed.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            if (!_stopped)
            {
                _sessionManager.PlaybackProgress -= OnPlaybackProgress;
                _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            }

            _triggeredSessions.Clear();
        }

        _disposed = true;
    }
}
