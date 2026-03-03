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
/// Tracks playback of pre-transcoded content and manages cache lifecycle.
/// When a pre-transcoded media source is consumed, removes it from cache
/// so subsequent plays use the original source with resume position.
/// </summary>
public class PlaybackDeliveryHandler : IHostedService, IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly TranscodeCacheManager _cacheManager;
    private readonly ILogger<PlaybackDeliveryHandler> _logger;
    private bool _stopped;
    private bool _disposed;

    /// <summary>
    /// Tracks sessions currently playing pre-transcoded content.
    /// Key: "{SessionId}:{EpisodeId}", Value: cached file path.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _activePreTranscodeSessions = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackDeliveryHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="cacheManager">The transcode cache manager.</param>
    /// <param name="logger">Logger instance.</param>
    public PlaybackDeliveryHandler(
        ISessionManager sessionManager,
        TranscodeCacheManager cacheManager,
        ILogger<PlaybackDeliveryHandler> logger)
    {
        _sessionManager = sessionManager;
        _cacheManager = cacheManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Pre-Transcode delivery handler started");
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Pre-Transcode delivery handler stopped");
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _stopped = true;
        return Task.CompletedTask;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (Plugin.Instance?.Configuration.EnablePreTranscoding != true)
        {
            return;
        }

        if (e.Item is not Episode episode)
        {
            return;
        }

        // Our source shares the same ID as the original (episode GUID without dashes).
        // If a cached file exists for this episode, our source sorts first (Width=1921 > 1920),
        // so the server resolves the shared ID to our cached file.
        if (_cacheManager.TryGetCachedFile(episode.Id, out string? cachedPath))
        {
            string sessionKey = $"{e.Session?.Id}:{episode.Id}";
            _activePreTranscodeSessions.TryAdd(sessionKey, cachedPath!);

            _logger.LogInformation(
                "Pre-transcoded playback started for {EpisodeName} (S{Season}E{Episode}) in session {SessionId}, MediaSourceId={MediaSourceId}",
                episode.Name,
                episode.ParentIndexNumber,
                episode.IndexNumber,
                e.Session?.Id,
                e.MediaSourceId);
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is not Episode episode)
        {
            return;
        }

        string sessionKey = $"{e.Session?.Id}:{episode.Id}";

        // Cache cleanup after playback:
        // The cached source is a full-episode pre-transcode that enables instant direct-play.
        // We remove the cache entry when playback stops to free disk space for the next
        // episode's pre-transcode cache. If the user replays this episode, it will use
        // the original source (which may require on-the-fly transcoding).
        if (_activePreTranscodeSessions.TryRemove(sessionKey, out _))
        {
            _logger.LogInformation(
                "Pre-transcoded playback ended for {EpisodeName} (S{Season}E{Episode}). " +
                "Removing cache entry so next play uses original source at resume position.",
                episode.Name,
                episode.ParentIndexNumber,
                episode.IndexNumber);

            _cacheManager.RemoveEntry(episode.Id);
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
                _sessionManager.PlaybackStart -= OnPlaybackStart;
                _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            }

            _activePreTranscodeSessions.Clear();
        }

        _disposed = true;
    }
}
