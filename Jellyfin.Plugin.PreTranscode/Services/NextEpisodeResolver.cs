using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.PreTranscode.Services;

/// <summary>
/// Resolves the next episode in a series given the current episode.
/// Handles season boundaries, series end, and caches episode ordering per series.
/// </summary>
public class NextEpisodeResolver
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<NextEpisodeResolver> _logger;

    /// <summary>
    /// Cache of ordered episodes per series with TTL. Key is series ID.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, CachedEpisodeList> _episodeCache = new();

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Initializes a new instance of the <see cref="NextEpisodeResolver"/> class.
    /// </summary>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    /// <param name="userDataManager">Jellyfin user data manager.</param>
    /// <param name="userManager">Jellyfin user manager.</param>
    /// <param name="logger">Logger instance.</param>
    public NextEpisodeResolver(
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        IUserManager userManager,
        ILogger<NextEpisodeResolver> logger)
    {
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets the next episode after the given episode.
    /// </summary>
    /// <param name="currentEpisode">The currently playing episode.</param>
    /// <param name="userId">Optional user ID for skip-watched filtering.</param>
    /// <returns>The next episode, or null if there is no next episode.</returns>
    public Episode? GetNextEpisode(Episode currentEpisode, Guid? userId = null)
    {
        ArgumentNullException.ThrowIfNull(currentEpisode);

        Series? series = currentEpisode.Series;
        if (series == null)
        {
            _logger.LogWarning(
                "Cannot resolve next episode: episode {EpisodeName} has no parent series",
                currentEpisode.Name);
            return null;
        }

        _logger.LogDebug(
            "Resolving next episode after {EpisodeName} S{Season}E{Episode} in series {SeriesName}",
            currentEpisode.Name,
            currentEpisode.ParentIndexNumber,
            currentEpisode.IndexNumber,
            series.Name);

        List<Episode> allEpisodes = GetOrderedEpisodes(series);

        // Find the current episode in the ordered list
        int currentIndex = allEpisodes.FindIndex(e => e.Id == currentEpisode.Id);
        if (currentIndex < 0)
        {
            _logger.LogWarning(
                "Current episode {EpisodeName} ({EpisodeId}) not found in series episode list",
                currentEpisode.Name,
                currentEpisode.Id);
            // Invalidate cache and retry once
            _episodeCache.TryRemove(series.Id, out _);
            allEpisodes = GetOrderedEpisodes(series);
            currentIndex = allEpisodes.FindIndex(e => e.Id == currentEpisode.Id);
            if (currentIndex < 0)
            {
                return null;
            }
        }

        bool skipWatched = Plugin.Instance?.Configuration.SkipWatchedEpisodes ?? false;

        // Search forward for the next unwatched (or any next) episode
        for (int i = currentIndex + 1; i < allEpisodes.Count; i++)
        {
            Episode candidate = allEpisodes[i];

            if (skipWatched && userId.HasValue && IsWatched(candidate, userId.Value))
            {
                _logger.LogDebug(
                    "Skipping watched episode: {EpisodeName} S{Season}E{Episode}",
                    candidate.Name,
                    candidate.ParentIndexNumber,
                    candidate.IndexNumber);
                continue;
            }

            _logger.LogDebug(
                "Next episode resolved: {NextEpisodeName} S{Season}E{Episode}",
                candidate.Name,
                candidate.ParentIndexNumber,
                candidate.IndexNumber);

            return candidate;
        }

        _logger.LogDebug(
            "No next episode: {EpisodeName} is the last {Qualifier} episode in series {SeriesName}",
            currentEpisode.Name,
            skipWatched ? "unwatched" : string.Empty,
            series.Name);
        return null;
    }

    /// <summary>
    /// Clears the episode cache for all series or a specific series.
    /// </summary>
    /// <param name="seriesId">Optional series ID to clear. If null, clears all cached data.</param>
    public void ClearCache(Guid? seriesId = null)
    {
        if (seriesId.HasValue)
        {
            _episodeCache.TryRemove(seriesId.Value, out _);
        }
        else
        {
            _episodeCache.Clear();
        }
    }

    private bool IsWatched(Episode episode, Guid userId)
    {
        try
        {
            User? user = _userManager.GetUserById(userId);
            if (user == null)
            {
                return false;
            }

            UserItemData? userData = _userDataManager.GetUserData(user, episode);
            return userData?.Played == true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not check watched status for episode {EpisodeId}", episode.Id);
            return false;
        }
    }

    private List<Episode> GetOrderedEpisodes(Series series)
    {
        if (_episodeCache.TryGetValue(series.Id, out CachedEpisodeList? cached)
            && DateTime.UtcNow - cached.LoadedAt < CacheTtl)
        {
            return cached.Episodes;
        }

        // Cache miss or expired - reload
        List<Episode> episodes = LoadOrderedEpisodes(series);
        _episodeCache[series.Id] = new CachedEpisodeList(episodes);
        return episodes;
    }

    private sealed class CachedEpisodeList
    {
        public CachedEpisodeList(List<Episode> episodes)
        {
            Episodes = episodes;
            LoadedAt = DateTime.UtcNow;
        }

        public List<Episode> Episodes { get; }

        public DateTime LoadedAt { get; }
    }

    private List<Episode> LoadOrderedEpisodes(Series series)
    {
        _logger.LogDebug("Loading episode list for series {SeriesName} ({SeriesId})", series.Name, series.Id);

        InternalItemsQuery query = new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            Recursive = true,
            OrderBy = new[]
            {
                (ItemSortBy.ParentIndexNumber, SortOrder.Ascending),
                (ItemSortBy.IndexNumber, SortOrder.Ascending)
            }
        };

        IReadOnlyList<BaseItem> items = series.GetItemList(query);

        List<Episode> episodes = items
            .OfType<Episode>()
            .Where(e => e.ParentIndexNumber.HasValue && e.ParentIndexNumber.Value > 0) // Exclude specials (season 0)
            .ToList();

        _logger.LogDebug(
            "Loaded {Count} episodes for series {SeriesName}",
            episodes.Count,
            series.Name);

        return episodes;
    }
}
