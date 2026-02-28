using System;
using System.IO;
using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PreTranscode.Tests;

public class TranscodeWorkerTests : IDisposable
{
    private readonly TranscodeWorker _worker;
    private readonly string _tempDir;

    public TranscodeWorkerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pretranscode_worker_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        Mock<IMediaEncoder> mockEncoder = new Mock<IMediaEncoder>();
        Mock<ILibraryManager> mockLibrary = new Mock<ILibraryManager>();
        Mock<IApplicationPaths> mockPaths = new Mock<IApplicationPaths>();
        mockPaths.Setup(p => p.CachePath).Returns(_tempDir);
        TranscodeCacheManager cacheManager = new TranscodeCacheManager(
            mockPaths.Object,
            new Mock<ILogger<TranscodeCacheManager>>().Object);
        Mock<ILogger<TranscodeWorker>> mockLogger = new Mock<ILogger<TranscodeWorker>>();

        _worker = new TranscodeWorker(
            mockEncoder.Object,
            mockLibrary.Object,
            cacheManager,
            mockLogger.Object);
    }

    // NOTE: DetectSubtitleStream is not unit-testable because BaseItem.GetMediaStreams()
    // requires Jellyfin's internal DI (MediaSourceManager). Subtitle detection is tested
    // indirectly through BuildFfmpegArgs, which takes SubtitleInfo as a parameter.

    // --- BuildFfmpegArgs tests ---

    [Fact]
    public void BuildFfmpegArgs_NvencNoSubs_ContainsHwaccelAndH264Nvenc()
    {
        _worker._nvencAvailable = null; // null = not yet tested, defaults to trying NVENC

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", null);

        Assert.Contains("-hwaccel", args);
        Assert.Contains("cuda", args);
        Assert.Contains("-hwaccel_output_format", args);
        Assert.Contains("h264_nvenc", args);
        Assert.Contains("-preset", args);
        Assert.Contains("p4", args);
        Assert.Contains("-i", args);
        Assert.Contains("/input.mkv", args);
        Assert.Contains("-t", args);
        Assert.Contains("00:05:00", args);
        Assert.Contains("-c:a", args);
        Assert.Contains("aac", args);
        Assert.Contains("-movflags", args);
        Assert.Contains("+faststart", args);
        Assert.Contains("-y", args);
        Assert.Contains("/output.mp4", args);
    }

    [Fact]
    public void BuildFfmpegArgs_SoftwareNoSubs_ContainsLibx264NoCuda()
    {
        _worker._nvencAvailable = false; // software encoding

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", null);

        Assert.DoesNotContain("-hwaccel", args);
        Assert.DoesNotContain("cuda", args);
        Assert.Contains("libx264", args);
        Assert.Contains("-preset", args);
        Assert.Contains("fast", args);
        Assert.Contains("-crf", args);
        Assert.Contains("22", args);
        Assert.Contains("-c:a", args);
        Assert.Contains("aac", args);
    }

    [Fact]
    public void BuildFfmpegArgs_NvencWithImageBasedSubs_UsesOverlayCuda()
    {
        _worker._nvencAvailable = null;

        TranscodeWorker.SubtitleInfo subInfo = new TranscodeWorker.SubtitleInfo
        {
            StreamIndex = 3,
            RelativeIndex = 0,
            IsImageBased = true,
            Codec = "hdmv_pgs_subtitle"
        };

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", subInfo);

        Assert.Contains("-filter_complex", args);
        // Should contain overlay_cuda for GPU-based overlay
        string filterArg = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.Contains("overlay_cuda", filterArg);
        Assert.Contains("[0:3]", filterArg); // subtitle stream index
        Assert.Contains("hwupload", filterArg);
        Assert.Contains("h264_nvenc", args);
    }

    [Fact]
    public void BuildFfmpegArgs_NvencWithTextSubs_UsesHwdownloadAndSubtitles()
    {
        _worker._nvencAvailable = null;

        TranscodeWorker.SubtitleInfo subInfo = new TranscodeWorker.SubtitleInfo
        {
            StreamIndex = 2,
            RelativeIndex = 0,
            IsImageBased = false,
            Codec = "srt"
        };

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", subInfo);

        Assert.Contains("-vf", args);
        string vfArg = args[Array.IndexOf(args, "-vf") + 1];
        Assert.Contains("hwdownload", vfArg);
        Assert.Contains("subtitles=", vfArg);
        Assert.Contains(":si=0", vfArg); // relative index
        Assert.Contains("h264_nvenc", args);
    }

    [Fact]
    public void BuildFfmpegArgs_SoftwareWithImageBasedSubs_UsesOverlay()
    {
        _worker._nvencAvailable = false;

        TranscodeWorker.SubtitleInfo subInfo = new TranscodeWorker.SubtitleInfo
        {
            StreamIndex = 4,
            RelativeIndex = 1,
            IsImageBased = true,
            Codec = "dvd_subtitle"
        };

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", subInfo);

        Assert.Contains("-filter_complex", args);
        string filterArg = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.Contains("[0:v][0:4]overlay[v]", filterArg);
        Assert.DoesNotContain("overlay_cuda", filterArg);
        Assert.Contains("libx264", args);
    }

    [Fact]
    public void BuildFfmpegArgs_SoftwareWithTextSubs_UsesSubtitlesFilter()
    {
        _worker._nvencAvailable = false;

        TranscodeWorker.SubtitleInfo subInfo = new TranscodeWorker.SubtitleInfo
        {
            StreamIndex = 2,
            RelativeIndex = 0,
            IsImageBased = false,
            Codec = "ass"
        };

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", subInfo);

        Assert.Contains("-vf", args);
        string vfArg = args[Array.IndexOf(args, "-vf") + 1];
        Assert.Contains("subtitles=", vfArg);
        Assert.DoesNotContain("hwdownload", vfArg); // software mode, no hwdownload
        Assert.Contains(":si=0", vfArg);
        Assert.Contains("libx264", args);
    }

    [Fact]
    public void BuildFfmpegArgs_WithSubs_MapsAudioSeparately()
    {
        _worker._nvencAvailable = false;

        TranscodeWorker.SubtitleInfo subInfo = new TranscodeWorker.SubtitleInfo
        {
            StreamIndex = 2,
            RelativeIndex = 0,
            IsImageBased = false,
            Codec = "srt"
        };

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", subInfo);

        // When subtitles are used, audio should be explicitly mapped
        Assert.Contains("-map", args);
        Assert.Contains("0:a", args);
    }

    [Fact]
    public void BuildFfmpegArgs_AudioSettings_AlwaysAacWith128kBitrate()
    {
        _worker._nvencAvailable = false;

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", null);

        int audioCodecIdx = Array.IndexOf(args, "-c:a");
        Assert.True(audioCodecIdx >= 0);
        Assert.Equal("aac", args[audioCodecIdx + 1]);

        int bitrateIdx = Array.IndexOf(args, "-b:a");
        Assert.True(bitrateIdx >= 0);
        Assert.Equal("128k", args[bitrateIdx + 1]);
    }

    [Fact]
    public void BuildFfmpegArgs_OutputAlwaysHasFaststartAndOverwrite()
    {
        _worker._nvencAvailable = true;

        string[] args = _worker.BuildFfmpegArgs("/input.mkv", "/output.mp4", "00:05:00", null);

        Assert.Contains("+faststart", args);
        Assert.Contains("-y", args);
        // Output path should be the last argument
        Assert.Equal("/output.mp4", args[^1]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Cleanup is best-effort
        }
    }
}
