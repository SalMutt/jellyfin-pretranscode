using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PreTranscode.Services;

/// <summary>
/// Provides pre-transcoded media sources for episodes with cached content.
/// Auto-discovered by Jellyfin via <c>GetExports&lt;IMediaSourceProvider&gt;</c> assembly scanning.
/// When a cached MP4 exists for an episode, this provider returns it as an additional
/// direct-play media source, enabling instant playback with zero transcode delay.
/// </summary>
public class PreTranscodeMediaSourceProvider : IMediaSourceProvider
{
    private readonly TranscodeCacheManager _cacheManager;
    private readonly ILogger<PreTranscodeMediaSourceProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PreTranscodeMediaSourceProvider"/> class.
    /// </summary>
    /// <param name="cacheManager">The transcode cache manager.</param>
    /// <param name="logger">Logger instance.</param>
    public PreTranscodeMediaSourceProvider(
        TranscodeCacheManager cacheManager,
        ILogger<PreTranscodeMediaSourceProvider> logger)
    {
        _cacheManager = cacheManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        // Only provide sources when the feature is enabled
        if (Plugin.Instance?.Configuration.EnablePreTranscoding != true
            || Plugin.Instance?.Configuration.EnableDirectPlayInjection != true)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        // Only process TV episodes
        if (item is not Episode episode)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        // Check if we have a cached file for this episode
        if (!_cacheManager.TryGetCachedFile(episode.Id, out string? cachedPath))
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        CacheEntry? entry = _cacheManager.GetCacheEntry(episode.Id);
        if (entry == null || cachedPath == null)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        long durationMinutes = entry.DurationTicks / TimeSpan.TicksPerMinute;

        MediaSourceInfo mediaSource = new MediaSourceInfo
        {
            Id = string.Format(CultureInfo.InvariantCulture, "pretranscode-{0:N}", episode.Id),
            Path = cachedPath,
            Protocol = MediaProtocol.File,
            Container = "mp4",
            Name = string.Format(CultureInfo.InvariantCulture, "Pre-Transcoded ({0} min)", durationMinutes),
            RunTimeTicks = entry.DurationTicks,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = false,
            IsRemote = false,
            ReadAtNativeFramerate = false,
            Type = MediaSourceType.Default,
            Size = entry.SizeBytes,
            MediaStreams = new List<MediaStream>
            {
                new MediaStream
                {
                    Type = MediaStreamType.Video,
                    Codec = "h264",
                    Index = 0,
                    IsDefault = true
                },
                new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Codec = "aac",
                    Index = 1,
                    IsDefault = true,
                    Channels = 2
                }
            }
        };

        _logger.LogInformation(
            "Providing pre-transcoded media source for {EpisodeName} (S{Season}E{Episode}): {Path} ({Duration} min)",
            episode.Name,
            episode.ParentIndexNumber,
            episode.IndexNumber,
            cachedPath,
            durationMinutes);

        return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { mediaSource });
    }

    /// <inheritdoc />
    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        // File-based media sources do not use live stream opening
        throw new NotSupportedException("Pre-transcode media sources do not support live stream opening.");
    }
}
