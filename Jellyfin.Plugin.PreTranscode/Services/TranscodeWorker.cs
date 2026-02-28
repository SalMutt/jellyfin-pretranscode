using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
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

        // Detect subtitle streams for burn-in
        SubtitleInfo? subtitleInfo = DetectSubtitleStream(item);
        if (subtitleInfo != null)
        {
            _logger.LogInformation(
                "Burning in subtitles for episode {EpisodeId}: stream index {SubIndex}, type {SubType}",
                job.EpisodeId,
                subtitleInfo.StreamIndex,
                subtitleInfo.IsImageBased ? "image-based" : "text-based");
        }

        string[] ffmpegArgs = BuildFfmpegArgs(sourcePath, outputPath, duration, subtitleInfo);

        _logger.LogInformation(
            "Starting FFmpeg pre-transcode for episode {EpisodeId}: duration={Duration}",
            job.EpisodeId,
            duration);

        try
        {
            int exitCode = await RunFfmpegAsync(ffmpegPath, ffmpegArgs, cancellationToken).ConfigureAwait(false);

            // Handle NVENC failure with fallback logic
            if (exitCode != 0 && _nvencAvailable != false)
            {
                TryDeleteFile(outputPath);

                if (subtitleInfo != null)
                {
                    // Subtitle filter may have caused the failure, not NVENC itself.
                    // Don't poison _nvencAvailable — retry with software for this job only.
                    _logger.LogWarning(
                        "NVENC + subtitle burn-in failed for episode {EpisodeId}, retrying with software encoding",
                        job.EpisodeId);
                }
                else
                {
                    // No subs involved — NVENC itself is unavailable
                    _logger.LogWarning(
                        "NVENC encoding failed for episode {EpisodeId}, falling back to software encoding",
                        job.EpisodeId);
                    _nvencAvailable = false;
                }

                // Force software for this retry
                bool savedNvenc = _nvencAvailable ?? true;
                _nvencAvailable = false;
                ffmpegArgs = BuildFfmpegArgs(sourcePath, outputPath, duration, subtitleInfo);
                _nvencAvailable = subtitleInfo != null ? savedNvenc : false;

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

            // Probe the output file to get actual media metadata
            await ProbeAndUpdateCacheEntry(job.EpisodeId, outputPath, cancellationToken).ConfigureAwait(false);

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
    /// Probes the transcoded output file to extract actual media metadata
    /// (frame rate, audio channels, sample rate) and updates the cache entry.
    /// </summary>
    private async Task ProbeAndUpdateCacheEntry(Guid episodeId, string outputPath, CancellationToken cancellationToken)
    {
        try
        {
            MediaInfoRequest request = new MediaInfoRequest
            {
                MediaSource = new MediaSourceInfo
                {
                    Path = outputPath,
                    Protocol = MediaProtocol.File,
                    Container = "mp4"
                },
                MediaType = MediaBrowser.Model.Dlna.DlnaProfileType.Video
            };

            MediaInfo mediaInfo = await _mediaEncoder.GetMediaInfo(request, cancellationToken).ConfigureAwait(false);
            if (mediaInfo == null)
            {
                _logger.LogDebug("GetMediaInfo returned null for {Path}, using default metadata", outputPath);
                return;
            }

            CacheEntry? entry = _cacheManager.GetCacheEntry(episodeId);
            if (entry == null)
            {
                return;
            }

            // Extract video stream metadata
            MediaStream? videoStream = mediaInfo.MediaStreams?
                .FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (videoStream != null)
            {
                entry.FrameRate = videoStream.AverageFrameRate ?? videoStream.RealFrameRate ?? 0;
            }

            // Extract audio stream metadata
            MediaStream? audioStream = mediaInfo.MediaStreams?
                .FirstOrDefault(s => s.Type == MediaStreamType.Audio);
            if (audioStream != null)
            {
                entry.AudioChannels = audioStream.Channels ?? 0;
                entry.AudioSampleRate = audioStream.SampleRate ?? 0;
            }

            _logger.LogInformation(
                "Probed metadata for episode {EpisodeId}: FrameRate={FrameRate}, AudioChannels={AudioChannels}, SampleRate={SampleRate}",
                episodeId,
                entry.FrameRate,
                entry.AudioChannels,
                entry.AudioSampleRate);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to probe metadata for {Path}, using default values", outputPath);
        }
    }

    /// <summary>
    /// Whether NVENC hardware encoding is available. Null means not yet tested.
    /// </summary>
    internal bool? _nvencAvailable;

    internal string[] BuildFfmpegArgs(string sourcePath, string outputPath, string duration, SubtitleInfo? subtitleInfo)
    {
        List<string> args = new List<string>();

        bool useNvenc = _nvencAvailable != false;

        // Hardware acceleration input (NVENC)
        if (useNvenc)
        {
            args.Add("-hwaccel");
            args.Add("cuda");
            args.Add("-hwaccel_output_format");
            args.Add("cuda");
        }

        // Input file
        args.Add("-i");
        args.Add(sourcePath);
        args.Add("-t");
        args.Add(duration);

        // Video encoding with subtitle burn-in filter
        if (subtitleInfo != null)
        {
            string escapedPath = sourcePath.Replace("'", "'\\''").Replace(":", "\\:");

            if (useNvenc)
            {
                if (subtitleInfo.IsImageBased)
                {
                    // PGS/VOBSUB: upload sub to GPU, overlay on GPU using overlay_cuda
                    // Matches Jellyfin's proven approach for NVENC + image-based subs
                    string filterComplex = string.Format(
                        CultureInfo.InvariantCulture,
                        "[0:{0}]scale,format=yuva420p,hwupload=derive_device=cuda[sub];"
                        + "[0:v]scale_cuda=format=yuv420p[main];"
                        + "[main][sub]overlay_cuda=eof_action=pass:repeatlast=0[v]",
                        subtitleInfo.StreamIndex);
                    args.Add("-filter_complex");
                    args.Add(filterComplex);
                    args.Add("-map");
                    args.Add("[v]");
                }
                else
                {
                    // Text subs (SRT/ASS): download from GPU, burn subs on CPU, encode with NVENC
                    string vf = string.Format(
                        CultureInfo.InvariantCulture,
                        "hwdownload,format=nv12,subtitles='{0}':si={1}",
                        escapedPath,
                        subtitleInfo.RelativeIndex);
                    args.Add("-vf");
                    args.Add(vf);
                    args.Add("-map");
                    args.Add("0:v");
                }
            }
            else
            {
                if (subtitleInfo.IsImageBased)
                {
                    string filterComplex = string.Format(
                        CultureInfo.InvariantCulture,
                        "[0:v][0:{0}]overlay[v]",
                        subtitleInfo.StreamIndex);
                    args.Add("-filter_complex");
                    args.Add(filterComplex);
                    args.Add("-map");
                    args.Add("[v]");
                }
                else
                {
                    string vf = string.Format(
                        CultureInfo.InvariantCulture,
                        "subtitles='{0}':si={1}",
                        escapedPath,
                        subtitleInfo.RelativeIndex);
                    args.Add("-vf");
                    args.Add(vf);
                    args.Add("-map");
                    args.Add("0:v");
                }
            }

            args.Add("-map");
            args.Add("0:a");
        }

        // Video encoder
        if (useNvenc)
        {
            args.Add("-c:v");
            args.Add("h264_nvenc");
            args.Add("-preset");
            args.Add("p4");
            args.Add("-rc");
            args.Add("vbr");
            args.Add("-cq");
            args.Add("24");
            args.Add("-b:v");
            args.Add("0");
        }
        else
        {
            args.Add("-c:v");
            args.Add("libx264");
            args.Add("-preset");
            args.Add("fast");
            args.Add("-crf");
            args.Add("22");
        }

        // Audio and output
        args.Add("-c:a");
        args.Add("aac");
        args.Add("-b:a");
        args.Add("128k");
        args.Add("-movflags");
        args.Add("+faststart");
        args.Add("-y");
        args.Add(outputPath);

        return args.ToArray();
    }

    /// <summary>
    /// Detects the default or first subtitle stream for burn-in.
    /// </summary>
    internal static SubtitleInfo? DetectSubtitleStream(BaseItem item)
    {
        IReadOnlyList<MediaStream>? streams = item.GetMediaStreams();
        if (streams == null || streams.Count == 0)
        {
            return null;
        }

        // Find subtitle streams
        List<MediaStream> subtitleStreams = streams
            .Where(s => s.Type == MediaStreamType.Subtitle)
            .ToList();

        if (subtitleStreams.Count == 0)
        {
            return null;
        }

        // Prefer: default stream → first forced stream → first stream
        MediaStream? selected = subtitleStreams.FirstOrDefault(s => s.IsDefault)
            ?? subtitleStreams.FirstOrDefault(s => s.IsForced)
            ?? subtitleStreams.First();

        // Determine if image-based (PGS, VOBSUB) vs text-based (SRT, ASS, SSA)
        bool isImageBased = string.Equals(selected.Codec, "hdmv_pgs_subtitle", StringComparison.OrdinalIgnoreCase)
            || string.Equals(selected.Codec, "pgssub", StringComparison.OrdinalIgnoreCase)
            || string.Equals(selected.Codec, "dvd_subtitle", StringComparison.OrdinalIgnoreCase)
            || string.Equals(selected.Codec, "dvdsub", StringComparison.OrdinalIgnoreCase);

        // Relative subtitle index (0-based among subtitle streams only, for -si parameter)
        int relativeIndex = subtitleStreams.IndexOf(selected);

        return new SubtitleInfo
        {
            StreamIndex = selected.Index,
            RelativeIndex = relativeIndex,
            IsImageBased = isImageBased,
            Codec = selected.Codec ?? string.Empty
        };
    }

    /// <summary>
    /// Information about a detected subtitle stream for burn-in.
    /// </summary>
    internal sealed class SubtitleInfo
    {
        /// <summary>
        /// Gets or sets the absolute stream index in the container.
        /// </summary>
        public int StreamIndex { get; set; }

        /// <summary>
        /// Gets or sets the relative index among subtitle streams (for FFmpeg -si).
        /// </summary>
        public int RelativeIndex { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the subtitle is image-based (PGS/VOBSUB).
        /// </summary>
        public bool IsImageBased { get; set; }

        /// <summary>
        /// Gets or sets the subtitle codec name.
        /// </summary>
        public string Codec { get; set; } = string.Empty;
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
