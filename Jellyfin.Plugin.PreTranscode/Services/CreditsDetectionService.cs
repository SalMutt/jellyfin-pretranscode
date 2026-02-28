using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PreTranscode.Services;

/// <summary>
/// Determines when credits begin for an episode using chapter markers, intro-skipper data, or a fallback percentage.
/// </summary>
public class CreditsDetectionService
{
    private static readonly string[] _creditsChapterNames = new[]
    {
        "credits",
        "end credits",
        "ending credits",
        "closing credits",
        "credit"
    };

    private readonly IChapterManager _chapterManager;
    private readonly ILogger<CreditsDetectionService> _logger;

    /// <summary>
    /// Cache of credits start ticks per episode ID to avoid repeated DB queries.
    /// Value is the credits start position, or -1 if credits could not be determined.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, long> _creditsCache = new();

    /// <summary>
    /// Set to true if the GetChapters API is unavailable at runtime (API version mismatch).
    /// Prevents repeated JIT failures on every progress event.
    /// </summary>
    private volatile bool _chapterApiUnavailable;

    /// <summary>
    /// Initializes a new instance of the <see cref="CreditsDetectionService"/> class.
    /// </summary>
    /// <param name="chapterManager">Jellyfin chapter manager for chapter access.</param>
    /// <param name="logger">Logger instance.</param>
    public CreditsDetectionService(
        IChapterManager chapterManager,
        ILogger<CreditsDetectionService> logger)
    {
        _chapterManager = chapterManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets the credits start position in ticks for the given episode.
    /// </summary>
    /// <param name="episode">The episode to analyze.</param>
    /// <returns>The position in ticks where credits begin, or null if it cannot be determined.</returns>
    public long? GetCreditsStartTicks(Episode episode)
    {
        ArgumentNullException.ThrowIfNull(episode);

        // Check cache first to avoid repeated DB queries on every progress event
        if (_creditsCache.TryGetValue(episode.Id, out long cachedValue))
        {
            return cachedValue == -1 ? null : cachedValue;
        }

        // Try chapter markers first (wrapped in try/catch to handle API version mismatches
        // where the JIT compiler throws MissingMethodException before the method body executes)
        long? chapterCredits = null;
        if (!_chapterApiUnavailable)
        {
            try
            {
                chapterCredits = GetCreditsFromChapters(episode);
            }
            catch (MissingMethodException ex)
            {
                _chapterApiUnavailable = true;
                _logger.LogWarning(
                    ex,
                    "Chapter API unavailable in this Jellyfin version, falling back to percentage-based credits detection");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get chapters for episode {EpisodeId}", episode.Id);
            }
        }

        if (chapterCredits.HasValue)
        {
            _logger.LogDebug(
                "Credits detected via chapter marker for {EpisodeName} (S{Season}E{Episode}) at {Ticks} ticks",
                episode.Name,
                episode.ParentIndexNumber,
                episode.IndexNumber,
                chapterCredits.Value);
            _creditsCache.TryAdd(episode.Id, chapterCredits.Value);
            return chapterCredits.Value;
        }

        // Fall back to percentage-based detection
        long? percentageCredits = GetCreditsFromPercentage(episode);
        if (percentageCredits.HasValue)
        {
            _logger.LogDebug(
                "Credits detected via percentage fallback for {EpisodeName} (S{Season}E{Episode}) at {Ticks} ticks",
                episode.Name,
                episode.ParentIndexNumber,
                episode.IndexNumber,
                percentageCredits.Value);
            _creditsCache.TryAdd(episode.Id, percentageCredits.Value);
        }
        else
        {
            _logger.LogWarning(
                "Could not determine credits start for {EpisodeName} (S{Season}E{Episode}) - no runtime available",
                episode.Name,
                episode.ParentIndexNumber,
                episode.IndexNumber);
            _creditsCache.TryAdd(episode.Id, -1);
        }

        return percentageCredits;
    }

    /// <summary>
    /// Checks whether the given playback position is within the credits region.
    /// </summary>
    /// <param name="episode">The episode being played.</param>
    /// <param name="positionTicks">The current playback position in ticks.</param>
    /// <returns>True if the position is within the credits region.</returns>
    public bool IsInCredits(Episode episode, long positionTicks)
    {
        long? creditsStart = GetCreditsStartTicks(episode);
        return creditsStart.HasValue && positionTicks >= creditsStart.Value;
    }

    private long? GetCreditsFromChapters(Episode episode)
    {
        IReadOnlyList<ChapterInfo> chapters;
        try
        {
            chapters = _chapterManager.GetChapters(episode.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to retrieve chapters for episode {EpisodeId}", episode.Id);
            return null;
        }

        if (chapters == null || chapters.Count == 0)
        {
            return null;
        }

        // Look for a chapter whose name contains known credits patterns (substring match)
        ChapterInfo? creditsChapter = chapters
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .FirstOrDefault(c =>
            {
                string chapterName = c.Name!.Trim().ToLowerInvariant();
                return _creditsChapterNames.Any(pattern => chapterName.Contains(pattern, StringComparison.Ordinal));
            });

        return creditsChapter?.StartPositionTicks;
    }

    private static long? GetCreditsFromPercentage(Episode episode)
    {
        long? runTimeTicks = episode.RunTimeTicks;
        if (!runTimeTicks.HasValue || runTimeTicks.Value <= 0)
        {
            return null;
        }

        int thresholdPercent = Plugin.Instance?.Configuration.CreditsThresholdPercent ?? 90;
        return runTimeTicks.Value * thresholdPercent / 100;
    }
}
