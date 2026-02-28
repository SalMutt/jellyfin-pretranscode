using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mime;
using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PreTranscode.Api;

/// <summary>
/// REST API controller for pre-transcode status and management.
/// </summary>
[Authorize]
[ApiController]
[Produces(MediaTypeNames.Application.Json)]
public class PreTranscodeController : ControllerBase
{
    private readonly PreTranscodeScheduler _scheduler;
    private readonly TranscodeCacheManager _cacheManager;
    private readonly ILogger<PreTranscodeController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PreTranscodeController"/> class.
    /// </summary>
    /// <param name="scheduler">The pre-transcode scheduler.</param>
    /// <param name="cacheManager">The cache manager.</param>
    /// <param name="logger">Logger instance.</param>
    public PreTranscodeController(
        PreTranscodeScheduler scheduler,
        TranscodeCacheManager cacheManager,
        ILogger<PreTranscodeController> logger)
    {
        _scheduler = scheduler;
        _cacheManager = cacheManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets the current pre-transcode status.
    /// </summary>
    /// <returns>Status information including active jobs, queue size, and cache usage.</returns>
    [HttpGet("PreTranscode/Status")]
    public ActionResult<PreTranscodeStatusDto> GetStatus()
    {
        long cacheSizeBytes = _cacheManager.GetCacheSizeBytes();
        long maxCacheBytes = TranscodeCacheManager.GetMaxCacheSizeBytes();

        return Ok(new PreTranscodeStatusDto
        {
            ActiveJobs = _scheduler.ActiveJobCount,
            QueuedJobs = _scheduler.QueuedJobCount,
            CacheUsedMb = cacheSizeBytes / (1024 * 1024),
            CacheMaxMb = maxCacheBytes / (1024 * 1024),
            CacheEntryCount = _cacheManager.GetAllEntries().Count,
            CacheHits = _cacheManager.CacheHits,
            CacheMisses = _cacheManager.CacheMisses
        });
    }

    /// <summary>
    /// Gets the current job queue.
    /// </summary>
    /// <returns>Active and queued job details.</returns>
    [HttpGet("PreTranscode/Queue")]
    public ActionResult<PreTranscodeQueueDto> GetQueue()
    {
        IReadOnlyList<PreTranscodeJob> activeJobs = _scheduler.GetActiveJobs();
        IReadOnlyList<PreTranscodeJob> queuedJobs = _scheduler.GetQueuedJobs();

        return Ok(new PreTranscodeQueueDto
        {
            ActiveJobs = activeJobs.Select(j => new PreTranscodeJobDto
            {
                EpisodeId = j.EpisodeId,
                SessionId = j.SessionId,
                DurationMinutes = j.DurationMinutes,
                CreatedAt = j.CreatedAt
            }).ToList(),
            QueuedJobs = queuedJobs.Select(j => new PreTranscodeJobDto
            {
                EpisodeId = j.EpisodeId,
                SessionId = j.SessionId,
                DurationMinutes = j.DurationMinutes,
                CreatedAt = j.CreatedAt
            }).ToList()
        });
    }

    /// <summary>
    /// Clears the entire pre-transcode cache.
    /// </summary>
    /// <returns>No content on success.</returns>
    [Authorize(Policy = Policies.RequiresElevation)]
    [HttpDelete("PreTranscode/Cache")]
    public ActionResult ClearCache()
    {
        _cacheManager.ClearCache();
        return NoContent();
    }

    /// <summary>
    /// Removes a specific episode from the cache.
    /// </summary>
    /// <param name="episodeId">The episode ID to remove from cache.</param>
    /// <returns>No content on success.</returns>
    [Authorize(Policy = Policies.RequiresElevation)]
    [HttpDelete("PreTranscode/Cache/{episodeId}")]
    public ActionResult RemoveCacheEntry([FromRoute] Guid episodeId)
    {
        _cacheManager.RemoveEntry(episodeId);
        return NoContent();
    }

    /// <summary>
    /// Streams a pre-transcoded episode directly from cache.
    /// Supports HTTP range requests for seeking.
    /// </summary>
    /// <param name="episodeId">The episode ID to stream.</param>
    /// <returns>The cached MP4 file.</returns>
    [HttpGet("PreTranscode/Stream/{episodeId}")]
    public ActionResult StreamCachedEpisode([FromRoute] Guid episodeId)
    {
        if (!_cacheManager.TryGetCachedFile(episodeId, out string? cachedPath)
            || cachedPath == null
            || !System.IO.File.Exists(cachedPath))
        {
            return NotFound();
        }

        _logger.LogInformation(
            "Serving cached pre-transcode stream for episode {EpisodeId}: {Path}",
            episodeId,
            cachedPath);

        return PhysicalFile(cachedPath, "video/mp4", enableRangeProcessing: true);
    }

    /// <summary>
    /// Gets a health check for the pre-transcode service.
    /// </summary>
    /// <returns>Health status of the service.</returns>
    [HttpGet("PreTranscode/Health")]
    public ActionResult<PreTranscodeHealthDto> GetHealth()
    {
        long cacheSizeBytes = _cacheManager.GetCacheSizeBytes();
        long maxCacheBytes = TranscodeCacheManager.GetMaxCacheSizeBytes();
        bool isEnabled = Plugin.Instance?.Configuration.EnablePreTranscoding ?? false;
        double cacheUsagePercent = maxCacheBytes > 0 ? (double)cacheSizeBytes / maxCacheBytes * 100 : 0;

        return Ok(new PreTranscodeHealthDto
        {
            IsEnabled = isEnabled,
            IsHealthy = isEnabled && cacheUsagePercent < 95,
            CacheUsagePercent = Math.Round(cacheUsagePercent, 1),
            ActiveJobs = _scheduler.ActiveJobCount,
            QueuedJobs = _scheduler.QueuedJobCount
        });
    }
}

/// <summary>
/// DTO for pre-transcode status information.
/// </summary>
public class PreTranscodeStatusDto
{
    /// <summary>
    /// Gets or sets the number of currently active transcode jobs.
    /// </summary>
    public int ActiveJobs { get; set; }

    /// <summary>
    /// Gets or sets the number of queued transcode jobs.
    /// </summary>
    public int QueuedJobs { get; set; }

    /// <summary>
    /// Gets or sets the cache usage in megabytes.
    /// </summary>
    public long CacheUsedMb { get; set; }

    /// <summary>
    /// Gets or sets the maximum cache size in megabytes.
    /// </summary>
    public long CacheMaxMb { get; set; }

    /// <summary>
    /// Gets or sets the number of entries in the cache.
    /// </summary>
    public int CacheEntryCount { get; set; }

    /// <summary>
    /// Gets or sets the number of cache hits.
    /// </summary>
    public long CacheHits { get; set; }

    /// <summary>
    /// Gets or sets the number of cache misses.
    /// </summary>
    public long CacheMisses { get; set; }
}

/// <summary>
/// DTO for the pre-transcode job queue.
/// </summary>
public class PreTranscodeQueueDto
{
    /// <summary>
    /// Gets or sets the list of active jobs.
    /// </summary>
    public List<PreTranscodeJobDto> ActiveJobs { get; set; } = new();

    /// <summary>
    /// Gets or sets the list of queued jobs.
    /// </summary>
    public List<PreTranscodeJobDto> QueuedJobs { get; set; } = new();
}

/// <summary>
/// DTO for a single pre-transcode job.
/// </summary>
public class PreTranscodeJobDto
{
    /// <summary>
    /// Gets or sets the episode ID.
    /// </summary>
    public Guid EpisodeId { get; set; }

    /// <summary>
    /// Gets or sets the session ID.
    /// </summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the transcode duration in minutes.
    /// </summary>
    public int DurationMinutes { get; set; }

    /// <summary>
    /// Gets or sets when the job was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// DTO for health check information.
/// </summary>
public class PreTranscodeHealthDto
{
    /// <summary>
    /// Gets or sets a value indicating whether pre-transcoding is enabled.
    /// </summary>
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the service is healthy.
    /// </summary>
    public bool IsHealthy { get; set; }

    /// <summary>
    /// Gets or sets the cache usage as a percentage.
    /// </summary>
    public double CacheUsagePercent { get; set; }

    /// <summary>
    /// Gets or sets the number of active jobs.
    /// </summary>
    public int ActiveJobs { get; set; }

    /// <summary>
    /// Gets or sets the number of queued jobs.
    /// </summary>
    public int QueuedJobs { get; set; }
}
