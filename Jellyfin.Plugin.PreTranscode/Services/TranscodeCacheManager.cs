using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PreTranscode.Services;

/// <summary>
/// Manages the disk cache for pre-transcoded episode segments, including LRU eviction.
/// </summary>
public class TranscodeCacheManager
{
    private readonly IApplicationPaths _applicationPaths;
    private readonly ILogger<TranscodeCacheManager> _logger;
    private readonly ConcurrentDictionary<Guid, CacheEntry> _cacheEntries = new();
    private long _cacheHits;
    private long _cacheMisses;

    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeCacheManager"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin application paths.</param>
    /// <param name="logger">Logger instance.</param>
    public TranscodeCacheManager(
        IApplicationPaths applicationPaths,
        ILogger<TranscodeCacheManager> logger)
    {
        _applicationPaths = applicationPaths;
        _logger = logger;

        // Load existing cache entries from disk on startup.
        // Wrapped in try/catch to prevent IO exceptions from crashing plugin initialization.
        try
        {
            LoadExistingEntries();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load existing cache entries on startup. Cache will start empty.");
        }
    }

    /// <summary>
    /// Gets the total number of cache hits.
    /// </summary>
    public long CacheHits => _cacheHits;

    /// <summary>
    /// Gets the total number of cache misses.
    /// </summary>
    public long CacheMisses => _cacheMisses;

    /// <summary>
    /// Gets the cache directory path.
    /// </summary>
    /// <returns>The absolute path to the pre-transcode cache directory.</returns>
    public string GetCacheDirectory()
    {
        string configuredPath = Plugin.Instance?.Configuration.CacheDirectory ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath;
        }

        return Path.Combine(_applicationPaths.CachePath, "pretranscode");
    }

    /// <summary>
    /// Gets the total size of the cache in bytes.
    /// </summary>
    /// <returns>Total cache size in bytes.</returns>
    public long GetCacheSizeBytes()
    {
        return _cacheEntries.Values.Sum(e => e.SizeBytes);
    }

    /// <summary>
    /// Gets the maximum allowed cache size in bytes based on configuration.
    /// </summary>
    /// <returns>Maximum cache size in bytes.</returns>
    public static long GetMaxCacheSizeBytes()
    {
        int maxGb = Plugin.Instance?.Configuration.MaxCacheSizeGb ?? 10;
        return (long)maxGb * 1024 * 1024 * 1024;
    }

    /// <summary>
    /// Registers a completed transcode in the cache.
    /// </summary>
    /// <param name="episodeId">The episode ID.</param>
    /// <param name="filePath">The path to the transcoded file.</param>
    /// <param name="durationTicks">The duration of the cached content in ticks.</param>
    public void RegisterCacheEntry(Guid episodeId, string filePath, long durationTicks)
    {
        try
        {
            FileInfo fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists)
            {
                _logger.LogWarning("Cannot register cache entry: file does not exist at {Path}", filePath);
                return;
            }

            CacheEntry entry = new CacheEntry
            {
                EpisodeId = episodeId,
                FilePath = filePath,
                SizeBytes = fileInfo.Length,
                DurationTicks = durationTicks,
                CreatedAt = DateTime.UtcNow,
                LastAccessedAt = DateTime.UtcNow
            };

            _cacheEntries.AddOrUpdate(episodeId, entry, (_, _) => entry);

            _logger.LogInformation(
                "Registered cache entry for episode {EpisodeId}: {Path} ({SizeMb:F1} MB)",
                episodeId,
                filePath,
                fileInfo.Length / (1024.0 * 1024.0));

            // Evict if over limit
            EnforceMaxCacheSize();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to register cache entry for episode {EpisodeId}", episodeId);
        }
    }

    /// <summary>
    /// Tries to get the cached transcode file path for an episode.
    /// </summary>
    /// <param name="episodeId">The episode ID.</param>
    /// <param name="filePath">The path to the cached file, if found.</param>
    /// <returns>True if a cached file exists for the episode.</returns>
    public bool TryGetCachedFile(Guid episodeId, out string? filePath)
    {
        if (_cacheEntries.TryGetValue(episodeId, out CacheEntry? entry) && File.Exists(entry.FilePath))
        {
            // Update last accessed time for LRU tracking
            entry.LastAccessedAt = DateTime.UtcNow;
            filePath = entry.FilePath;
            Interlocked.Increment(ref _cacheHits);
            _logger.LogDebug("Cache hit for episode {EpisodeId}", episodeId);
            return true;
        }

        filePath = null;
        Interlocked.Increment(ref _cacheMisses);
        _logger.LogDebug("Cache miss for episode {EpisodeId}", episodeId);
        return false;
    }

    /// <summary>
    /// Removes a specific episode from the cache.
    /// </summary>
    /// <param name="episodeId">The episode ID to remove.</param>
    public void RemoveEntry(Guid episodeId)
    {
        if (_cacheEntries.TryRemove(episodeId, out CacheEntry? entry))
        {
            TryDeleteFile(entry.FilePath);
            _logger.LogInformation("Removed cache entry for episode {EpisodeId}", episodeId);
        }
    }

    /// <summary>
    /// Evicts the oldest (least recently accessed) cache entry.
    /// </summary>
    public void EvictOldest()
    {
        CacheEntry? oldest = _cacheEntries.Values
            .OrderBy(e => e.LastAccessedAt)
            .FirstOrDefault();

        if (oldest != null)
        {
            _logger.LogInformation(
                "Evicting oldest cache entry: episode {EpisodeId} (last accessed {LastAccessed})",
                oldest.EpisodeId,
                oldest.LastAccessedAt);
            RemoveEntry(oldest.EpisodeId);
        }
    }

    /// <summary>
    /// Clears the entire cache, deleting all transcoded files.
    /// </summary>
    public void ClearCache()
    {
        _logger.LogInformation("Clearing entire pre-transcode cache ({Count} entries)", _cacheEntries.Count);

        foreach (KeyValuePair<Guid, CacheEntry> kvp in _cacheEntries)
        {
            TryDeleteFile(kvp.Value.FilePath);
        }

        _cacheEntries.Clear();
    }

    /// <summary>
    /// Cleans up orphaned cache files that have no corresponding entry.
    /// </summary>
    public void CleanupOrphans()
    {
        string cacheDir = GetCacheDirectory();
        if (!Directory.Exists(cacheDir))
        {
            return;
        }

        HashSet<string> knownPaths = new HashSet<string>(
            _cacheEntries.Values.Select(e => e.FilePath),
            StringComparer.OrdinalIgnoreCase);

        foreach (string file in Directory.EnumerateFiles(cacheDir))
        {
            if (!knownPaths.Contains(file))
            {
                _logger.LogInformation("Removing orphaned cache file: {Path}", file);
                TryDeleteFile(file);
            }
        }
    }

    /// <summary>
    /// Gets the cache entry metadata for a specific episode.
    /// </summary>
    /// <param name="episodeId">The episode ID.</param>
    /// <returns>The cache entry, or null if not found.</returns>
    public CacheEntry? GetCacheEntry(Guid episodeId)
    {
        _cacheEntries.TryGetValue(episodeId, out CacheEntry? entry);
        return entry;
    }

    /// <summary>
    /// Gets a snapshot of all cache entries.
    /// </summary>
    /// <returns>A list of cache entry details.</returns>
    public IReadOnlyList<CacheEntry> GetAllEntries()
    {
        return _cacheEntries.Values.ToList().AsReadOnly();
    }

    private void EnforceMaxCacheSize()
    {
        long maxBytes = GetMaxCacheSizeBytes();
        while (GetCacheSizeBytes() > maxBytes && !_cacheEntries.IsEmpty)
        {
            EvictOldest();
        }
    }

    private void LoadExistingEntries()
    {
        string cacheDir = GetCacheDirectory();
        if (!Directory.Exists(cacheDir))
        {
            return;
        }

        _logger.LogDebug("Loading existing cache entries from {CacheDir}", cacheDir);

        foreach (string file in Directory.EnumerateFiles(cacheDir, "*.mp4"))
        {
            string fileName = Path.GetFileNameWithoutExtension(file);
            // Expected format: {episodeId}_{durationMin}min
            int underscoreIdx = fileName.IndexOf('_', StringComparison.Ordinal);
            if (underscoreIdx > 0 && Guid.TryParse(fileName.Substring(0, underscoreIdx), out Guid episodeId))
            {
                // Parse duration from filename: {episodeId}_{N}min
                long durationTicks = TimeSpan.FromMinutes(5).Ticks; // default
                string remainder = fileName.Substring(underscoreIdx + 1);
                if (remainder.EndsWith("min", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(remainder.Substring(0, remainder.Length - 3), out int minutes))
                {
                    durationTicks = TimeSpan.FromMinutes(minutes).Ticks;
                }

                FileInfo fileInfo = new FileInfo(file);
                CacheEntry entry = new CacheEntry
                {
                    EpisodeId = episodeId,
                    FilePath = file,
                    SizeBytes = fileInfo.Length,
                    DurationTicks = durationTicks,
                    CreatedAt = fileInfo.CreationTimeUtc,
                    LastAccessedAt = fileInfo.LastAccessTimeUtc
                };

                _cacheEntries.TryAdd(episodeId, entry);
                _logger.LogDebug("Loaded existing cache entry: {EpisodeId} ({SizeMb:F1} MB)", episodeId, fileInfo.Length / (1024.0 * 1024.0));
            }
        }

        _logger.LogInformation("Loaded {Count} existing cache entries", _cacheEntries.Count);
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete cache file: {Path}", path);
        }
    }
}

/// <summary>
/// Represents a cached pre-transcode entry.
/// </summary>
public class CacheEntry
{
    /// <summary>
    /// Gets or sets the episode ID.
    /// </summary>
    public Guid EpisodeId { get; set; }

    /// <summary>
    /// Gets or sets the file path of the cached transcode.
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the file size in bytes.
    /// </summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the duration of the cached content in ticks.
    /// </summary>
    public long DurationTicks { get; set; }

    /// <summary>
    /// Gets or sets when the cache entry was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets when the cache entry was last accessed.
    /// </summary>
    public DateTime LastAccessedAt { get; set; }

    /// <summary>
    /// Gets or sets the video frame rate (e.g., 23.976, 24, 29.97, 30).
    /// Zero means unknown; consumer should fall back to a default (24fps).
    /// </summary>
    public float FrameRate { get; set; }

    /// <summary>
    /// Gets or sets the number of audio channels (e.g., 2 for stereo, 6 for 5.1).
    /// Zero means unknown; consumer should fall back to a default (2).
    /// </summary>
    public int AudioChannels { get; set; }

    /// <summary>
    /// Gets or sets the audio sample rate in Hz (e.g., 44100, 48000).
    /// Zero means unknown; consumer should fall back to a default (44100).
    /// </summary>
    public int AudioSampleRate { get; set; }
}
