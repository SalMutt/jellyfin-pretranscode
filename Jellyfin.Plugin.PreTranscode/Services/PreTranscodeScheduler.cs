using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PreTranscode.Services;

/// <summary>
/// Manages the queue of pre-transcode jobs and dispatches them to workers.
/// Runs as a background service processing the job queue.
/// </summary>
public class PreTranscodeScheduler : IHostedService, IDisposable
{
    private readonly TranscodeWorker _transcodeWorker;
    private readonly TranscodeCacheManager _cacheManager;
    private readonly ILogger<PreTranscodeScheduler> _logger;
    private readonly ConcurrentQueue<PreTranscodeJob> _jobQueue = new();
    private readonly ConcurrentDictionary<string, ActiveJob> _activeJobs = new();
    private readonly ConcurrentDictionary<string, Task> _runningTasks = new();
    private CancellationTokenSource? _processingCts;
    private Task? _processingTask;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PreTranscodeScheduler"/> class.
    /// </summary>
    /// <param name="transcodeWorker">The transcode worker.</param>
    /// <param name="cacheManager">The cache manager.</param>
    /// <param name="logger">Logger instance.</param>
    public PreTranscodeScheduler(
        TranscodeWorker transcodeWorker,
        TranscodeCacheManager cacheManager,
        ILogger<PreTranscodeScheduler> logger)
    {
        _transcodeWorker = transcodeWorker;
        _cacheManager = cacheManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets the number of currently active transcode jobs.
    /// </summary>
    public int ActiveJobCount => _activeJobs.Count;

    /// <summary>
    /// Gets the number of queued transcode jobs.
    /// </summary>
    public int QueuedJobCount => _jobQueue.Count;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Pre-Transcode scheduler started");
        _processingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _processingTask = Task.Run(() => ProcessQueueAsync(_processingCts.Token), _processingCts.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Pre-Transcode scheduler stopping, cancelling {Count} active jobs", _activeJobs.Count);

        // Cancel all active jobs
        foreach (KeyValuePair<string, ActiveJob> kvp in _activeJobs)
        {
            kvp.Value.CancellationTokenSource.Cancel();
        }

        // Stop the queue processor
        _processingCts?.Cancel();

        if (_processingTask != null)
        {
            try
            {
                await _processingTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown
            }
        }

        // Await all running job tasks to prevent race conditions with CTS disposal
        Task[] tasks = _runningTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timed out waiting for {Count} running transcode jobs to complete", tasks.Length);
            }
            catch (Exception)
            {
                // Job exceptions are already logged in RunJobAsync
            }
        }

        // Now safe to dispose CTS and clear - all tasks have completed or timed out
        foreach (KeyValuePair<string, ActiveJob> kvp in _activeJobs)
        {
            kvp.Value.CancellationTokenSource.Dispose();
        }

        _activeJobs.Clear();
        _runningTasks.Clear();
    }

    /// <summary>
    /// Enqueues a pre-transcode job.
    /// </summary>
    /// <param name="job">The job to enqueue.</param>
    public void EnqueueJob(PreTranscodeJob job)
    {
        ArgumentNullException.ThrowIfNull(job);

        // Check if we already have an active or queued job for this episode
        if (_activeJobs.Values.Any(a => a.Job.EpisodeId == job.EpisodeId))
        {
            _logger.LogDebug(
                "Skipping duplicate job: episode {EpisodeId} is already being transcoded",
                job.EpisodeId);
            return;
        }

        // Check available disk space
        if (!HasSufficientDiskSpace())
        {
            _logger.LogWarning(
                "Insufficient disk space for pre-transcoding. Skipping job for episode {EpisodeId}",
                job.EpisodeId);
            return;
        }

        // Check cache space before enqueuing
        if (_cacheManager.GetCacheSizeBytes() >= TranscodeCacheManager.GetMaxCacheSizeBytes())
        {
            _logger.LogWarning(
                "Cache is full ({CacheSize} bytes). Attempting eviction before enqueuing job for episode {EpisodeId}",
                _cacheManager.GetCacheSizeBytes(),
                job.EpisodeId);
            _cacheManager.EvictOldest();
        }

        _logger.LogInformation(
            "Enqueuing pre-transcode job for episode {EpisodeId}, session {SessionId}",
            job.EpisodeId,
            job.SessionId);

        _jobQueue.Enqueue(job);
    }

    /// <summary>
    /// Cancels all jobs associated with the given session.
    /// </summary>
    /// <param name="sessionId">The session ID whose jobs should be cancelled.</param>
    public void CancelJobsForSession(string sessionId)
    {
        _logger.LogInformation("Cancelling pre-transcode jobs for session {SessionId}", sessionId);

        // Cancel active jobs for this session
        foreach (KeyValuePair<string, ActiveJob> kvp in _activeJobs)
        {
            if (kvp.Value.Job.SessionId == sessionId)
            {
                _logger.LogDebug("Cancelling active job {JobKey} for session {SessionId}", kvp.Key, sessionId);
                kvp.Value.CancellationTokenSource.Cancel();
            }
        }
    }

    /// <summary>
    /// Gets a snapshot of the current active jobs.
    /// </summary>
    /// <returns>A list of active job details.</returns>
    public IReadOnlyList<PreTranscodeJob> GetActiveJobs()
    {
        return _activeJobs.Values.Select(a => a.Job).ToList().AsReadOnly();
    }

    /// <summary>
    /// Gets a snapshot of the current queued jobs.
    /// </summary>
    /// <returns>A list of queued job details.</returns>
    public IReadOnlyList<PreTranscodeJob> GetQueuedJobs()
    {
        return _jobQueue.ToArray().ToList().AsReadOnly();
    }

    private bool HasSufficientDiskSpace()
    {
        try
        {
            string cacheDir = _cacheManager.GetCacheDirectory();
            Directory.CreateDirectory(cacheDir);
            DriveInfo driveInfo = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(cacheDir)) ?? "/");

            // Require at least 1 GB free disk space
            const long minFreeBytes = 1L * 1024 * 1024 * 1024;
            if (driveInfo.AvailableFreeSpace < minFreeBytes)
            {
                _logger.LogWarning(
                    "Low disk space on {Drive}: {FreeMb} MB available (minimum {MinMb} MB required)",
                    driveInfo.Name,
                    driveInfo.AvailableFreeSpace / (1024 * 1024),
                    minFreeBytes / (1024 * 1024));
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not check disk space, proceeding with job");
            return true;
        }
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Queue processor started");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                int maxJobs = Plugin.Instance?.Configuration.MaxConcurrentJobs ?? 1;

                // Wait if at capacity
                while (_activeJobs.Count >= maxJobs && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                }

                if (_jobQueue.TryDequeue(out PreTranscodeJob? job))
                {
                    // Double-check: skip if already being transcoded
                    if (_activeJobs.Values.Any(a => a.Job.EpisodeId == job.EpisodeId))
                    {
                        continue;
                    }

                    string jobKey = $"{job.SessionId}:{job.EpisodeId}";
                    CancellationTokenSource jobCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    ActiveJob activeJob = new ActiveJob(job, jobCts);

                    if (_activeJobs.TryAdd(jobKey, activeJob))
                    {
                        Task jobTask = RunJobAsync(jobKey, activeJob);
                        _runningTasks.TryAdd(jobKey, jobTask);
                    }
                    else
                    {
                        jobCts.Dispose();
                    }
                }
                else
                {
                    // No jobs in queue, wait before checking again
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in queue processor loop");
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
        }

        _logger.LogDebug("Queue processor stopped");
    }

    private async Task RunJobAsync(string jobKey, ActiveJob activeJob)
    {
        try
        {
            _logger.LogInformation(
                "Starting pre-transcode job for episode {EpisodeId}",
                activeJob.Job.EpisodeId);

            string? outputPath = await _transcodeWorker
                .TranscodeAsync(activeJob.Job, activeJob.CancellationTokenSource.Token)
                .ConfigureAwait(false);

            if (outputPath != null)
            {
                _logger.LogInformation(
                    "Pre-transcode completed for episode {EpisodeId}: {OutputPath}",
                    activeJob.Job.EpisodeId,
                    outputPath);
            }
            else
            {
                _logger.LogWarning(
                    "Pre-transcode returned no output for episode {EpisodeId}",
                    activeJob.Job.EpisodeId);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "Pre-transcode job cancelled for episode {EpisodeId}",
                activeJob.Job.EpisodeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Pre-transcode job failed for episode {EpisodeId}",
                activeJob.Job.EpisodeId);
        }
        finally
        {
            _activeJobs.TryRemove(jobKey, out _);
            _runningTasks.TryRemove(jobKey, out _);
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
            _processingCts?.Cancel();
            _processingCts?.Dispose();

            // Active job CTS disposal is handled by StopAsync.
            // Only dispose here if StopAsync was never called.
            foreach (KeyValuePair<string, ActiveJob> kvp in _activeJobs)
            {
                try
                {
                    kvp.Value.CancellationTokenSource.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed by StopAsync
                }
            }

            _activeJobs.Clear();
            _runningTasks.Clear();
        }

        _disposed = true;
    }

    private sealed class ActiveJob
    {
        public ActiveJob(PreTranscodeJob job, CancellationTokenSource cts)
        {
            Job = job;
            CancellationTokenSource = cts;
        }

        public PreTranscodeJob Job { get; }

        public CancellationTokenSource CancellationTokenSource { get; }
    }
}
