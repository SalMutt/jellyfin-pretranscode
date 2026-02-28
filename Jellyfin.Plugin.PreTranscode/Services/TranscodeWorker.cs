using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PreTranscode.Services;

/// <summary>
/// Wraps FFmpeg to perform background transcoding of episodes.
/// </summary>
public class TranscodeWorker
{
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILibraryManager _libraryManager;
    private readonly TranscodeCacheManager _cacheManager;
    private readonly ILogger<TranscodeWorker> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeWorker"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Jellyfin media encoder (FFmpeg wrapper).</param>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    /// <param name="cacheManager">Transcode cache manager.</param>
    /// <param name="logger">Logger instance.</param>
    public TranscodeWorker(
        IMediaEncoder mediaEncoder,
        ILibraryManager libraryManager,
        TranscodeCacheManager cacheManager,
        ILogger<TranscodeWorker> logger)
    {
        _mediaEncoder = mediaEncoder;
        _libraryManager = libraryManager;
        _cacheManager = cacheManager;
        _logger = logger;
    }

    /// <summary>
    /// Pre-transcodes the specified episode for the given duration.
    /// </summary>
    /// <param name="job">The transcode job to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The path to the transcoded file on success, or null on failure.</returns>
    public async Task<string?> TranscodeAsync(PreTranscodeJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        // Resolve the episode from the library
        MediaBrowser.Controller.Entities.BaseItem? item = _libraryManager.GetItemById(job.EpisodeId);
        if (item == null)
        {
            _logger.LogWarning("Episode {EpisodeId} not found in library", job.EpisodeId);
            return null;
        }

        string? sourcePath = item.Path;
        if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
        {
            _logger.LogWarning("Source file not found for episode {EpisodeId}: {Path}", job.EpisodeId, sourcePath);
            return null;
        }

        // Create output path in cache
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        string outputFileName = string.Format(
            CultureInfo.InvariantCulture,
            "{0}_{1}min.mp4",
            job.EpisodeId,
            job.DurationMinutes);
        string outputPath = Path.Combine(cacheDir, outputFileName);

        // Skip if already cached
        if (File.Exists(outputPath))
        {
            _logger.LogDebug("Pre-transcode already cached for episode {EpisodeId}: {Path}", job.EpisodeId, outputPath);
            return outputPath;
        }

        string ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpegPath))
        {
            _logger.LogError("FFmpeg encoder path is not configured");
            return null;
        }

        // Build FFmpeg arguments for transcoding the first N minutes
        // Try NVIDIA hardware encoding first (much faster), fall back to software
        string duration = TimeSpan.FromMinutes(job.DurationMinutes)
            .ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

        string[] ffmpegArgs = BuildFfmpegArgs(sourcePath, outputPath, duration);

        _logger.LogInformation(
            "Starting FFmpeg pre-transcode for episode {EpisodeId}: duration={Duration}",
            job.EpisodeId,
            duration);

        try
        {
            int exitCode = await RunFfmpegAsync(ffmpegPath, ffmpegArgs, cancellationToken).ConfigureAwait(false);

            // If NVENC failed and we haven't confirmed it's unavailable, fall back to software
            if (exitCode != 0 && _nvencAvailable != false)
            {
                _logger.LogWarning(
                    "NVENC encoding failed for episode {EpisodeId}, falling back to software encoding",
                    job.EpisodeId);
                _nvencAvailable = false;
                TryDeleteFile(outputPath);

                ffmpegArgs = BuildFfmpegArgs(sourcePath, outputPath, duration);
                exitCode = await RunFfmpegAsync(ffmpegPath, ffmpegArgs, cancellationToken).ConfigureAwait(false);
            }
            else if (exitCode == 0 && _nvencAvailable == null)
            {
                _nvencAvailable = true;
                _logger.LogInformation("NVIDIA NVENC hardware encoding confirmed available");
            }

            if (exitCode != 0)
            {
                _logger.LogError(
                    "FFmpeg exited with code {ExitCode} for episode {EpisodeId}",
                    exitCode,
                    job.EpisodeId);

                // Clean up partial output
                TryDeleteFile(outputPath);
                return null;
            }

            // Register in cache with duration metadata
            long durationTicks = TimeSpan.FromMinutes(job.DurationMinutes).Ticks;
            _cacheManager.RegisterCacheEntry(job.EpisodeId, outputPath, durationTicks);

            _logger.LogInformation(
                "Pre-transcode completed for episode {EpisodeId}: {OutputPath}",
                job.EpisodeId,
                outputPath);

            return outputPath;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Pre-transcode cancelled for episode {EpisodeId}", job.EpisodeId);
            TryDeleteFile(outputPath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pre-transcode failed for episode {EpisodeId}", job.EpisodeId);
            TryDeleteFile(outputPath);
            return null;
        }
    }

    /// <summary>
    /// Whether NVENC hardware encoding is available. Null means not yet tested.
    /// </summary>
    private bool? _nvencAvailable;

    private string[] BuildFfmpegArgs(string sourcePath, string outputPath, string duration)
    {
        // Try NVIDIA NVENC if available (much faster than software encoding)
        if (_nvencAvailable != false)
        {
            return new[]
            {
                "-hwaccel", "cuda",
                "-hwaccel_output_format", "cuda",
                "-i", sourcePath,
                "-t", duration,
                "-c:v", "h264_nvenc",
                "-preset", "p4",
                "-rc", "vbr",
                "-cq", "24",
                "-b:v", "0",
                "-c:a", "aac",
                "-b:a", "128k",
                "-movflags", "+faststart",
                "-y", outputPath
            };
        }

        // Software fallback
        return new[]
        {
            "-i", sourcePath,
            "-t", duration,
            "-c:v", "libx264",
            "-preset", "fast",
            "-crf", "22",
            "-c:a", "aac",
            "-b:a", "128k",
            "-movflags", "+faststart",
            "-y", outputPath
        };
    }

    private async Task<int> RunFfmpegAsync(string ffmpegPath, string[] args, CancellationToken cancellationToken)
    {
        using Process process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = true
        };

        foreach (string arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        process.Start();

        // Set process to below-normal priority to avoid impacting active streams
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not set FFmpeg process priority to BelowNormal");
        }

        // Read stderr for FFmpeg progress/errors (FFmpeg outputs to stderr)
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error killing FFmpeg process on cancellation");
            }

            // Drain stderr to avoid unobserved task exception from the disposed Process
            try
            {
                await stderrTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Expected - process was killed, pipe may be broken
            }

            throw;
        }

        string stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            _logger.LogDebug("FFmpeg stderr: {StdErr}", stderr);
        }

        return process.ExitCode;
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
            _logger.LogWarning(ex, "Failed to delete partial transcode file: {Path}", path);
        }
    }
}

/// <summary>
/// Represents a pre-transcode job.
/// </summary>
public class PreTranscodeJob
{
    /// <summary>
    /// Gets or sets the episode ID to transcode.
    /// </summary>
    public Guid EpisodeId { get; set; }

    /// <summary>
    /// Gets or sets the user ID requesting the transcode.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Gets or sets the session ID that triggered the job.
    /// </summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the number of minutes to transcode.
    /// </summary>
    public int DurationMinutes { get; set; } = 5;

    /// <summary>
    /// Gets or sets the device profile identifier for transcode settings.
    /// </summary>
    public string? DeviceProfileId { get; set; }

    /// <summary>
    /// Gets the time this job was created.
    /// </summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}
