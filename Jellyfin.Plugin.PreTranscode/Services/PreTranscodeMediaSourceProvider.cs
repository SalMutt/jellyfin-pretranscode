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

        // Compute bitrate from file size and duration for client source selection
        long bitrate = entry.DurationTicks > 0
            ? entry.SizeBytes * 8 * TimeSpan.TicksPerSecond / entry.DurationTicks
            : 0;

        int videoBitrate = (int)(bitrate * 9 / 10);

        MediaSourceInfo mediaSource = new MediaSourceInfo
        {
            // Use the SAME ID as the original source (episode GUID without dashes).
            // When the client auto-plays and sends MediaSourceId=<episodeGuid>, the server
            // resolves sources by ID using FirstOrDefault. Our source sorts before the original
            // (Width=1921 > 1920 in descending sort), so it's found first.
            Id = episode.Id.ToString("N"),
            Path = cachedPath,
            Protocol = MediaProtocol.File,
            Container = "mp4",
            Name = string.Format(CultureInfo.InvariantCulture, "Pre-Transcoded ({0} min)", durationMinutes),
            RunTimeTicks = entry.DurationTicks,
            Bitrate = (int)bitrate,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            IsRemote = false,
            ReadAtNativeFramerate = false,
            IsInfiniteStream = false,
            RequiresOpening = false,
            RequiresClosing = false,
            RequiredHttpHeaders = new Dictionary<string, string>(),
            AnalyzeDurationMs = 0,
            Type = MediaSourceType.Default,
            Size = entry.SizeBytes,
            VideoType = VideoType.VideoFile,
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new MediaStream
                {
                    Type = MediaStreamType.Video,
                    Codec = "h264",
                    CodecTag = "avc1",
                    Index = 0,
                    IsDefault = true,
                    // INTENTIONAL: Width=1921 (not 1920) is a sort-priority trick.
                    // MediaSourceManager.SortMediaSources sorts by Width descending.
                    // Our source (1921) sorts before the original (1920), so when both
                    // share the same MediaSourceId (episode GUID), FirstOrDefault finds
                    // ours first. This enables auto-play source selection without client
                    // changes. Trade-off: technically incorrect resolution metadata, but
                    // has no practical impact on playback or client display.
                    Width = 1921,
                    Height = 1080,
                    BitRate = videoBitrate,
                    // Probed from cached file after transcode; falls back to 24fps if unavailable.
                    AverageFrameRate = entry.FrameRate > 0 ? entry.FrameRate : 24,
                    RealFrameRate = entry.FrameRate > 0 ? entry.FrameRate : 24,
                    Level = 41,
                    Profile = "High",
                    PixelFormat = "yuv420p",
                    BitDepth = 8,
                    RefFrames = 4,
                    IsAVC = true,
                    IsInterlaced = false
                },
                new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Codec = "aac",
                    CodecTag = "mp4a",
                    Index = 1,
                    IsDefault = true,
                    Channels = entry.AudioChannels > 0 ? entry.AudioChannels : 2,
                    SampleRate = entry.AudioSampleRate > 0 ? entry.AudioSampleRate : 44100,
                    BitRate = 128000,
                    Profile = "LC",
                    ChannelLayout = GetChannelLayout(entry.AudioChannels)
                },
            }
        };

        _logger.LogDebug(
            "Providing pre-transcoded media source for {EpisodeName} (S{Season}E{Episode}): {Path} ({Duration} min, {Bitrate} kbps, DirectPlay={DirectPlay})",
            episode.Name,
            episode.ParentIndexNumber,
            episode.IndexNumber,
            cachedPath,
            durationMinutes,
            bitrate / 1000,
            mediaSource.SupportsDirectPlay);

        return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { mediaSource });
    }

    /// <inheritdoc />
    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        // File-based media sources do not use live stream opening
        throw new NotSupportedException("Pre-transcode media sources do not support live stream opening.");
    }

    private static string GetChannelLayout(int audioChannels)
    {
        return audioChannels switch
        {
            >= 8 => "7.1",
            >= 6 => "5.1",
            1 => "mono",
            _ => "stereo"
        };
    }
}
