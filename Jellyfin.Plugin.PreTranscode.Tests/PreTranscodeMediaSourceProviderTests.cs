using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PreTranscode.Tests;

public class PreTranscodeMediaSourceProviderTests : IDisposable
{
    private readonly Mock<IApplicationPaths> _mockPaths;
    private readonly Mock<ILogger<TranscodeCacheManager>> _mockCacheLogger;
    private readonly Mock<ILogger<PreTranscodeMediaSourceProvider>> _mockProviderLogger;
    private readonly string _tempDir;
    private readonly TranscodeCacheManager _cacheManager;
    private readonly PreTranscodeMediaSourceProvider _provider;

    public PreTranscodeMediaSourceProviderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pretranscode_provider_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _mockPaths = new Mock<IApplicationPaths>();
        _mockPaths.Setup(p => p.CachePath).Returns(_tempDir);
        _mockCacheLogger = new Mock<ILogger<TranscodeCacheManager>>();
        _cacheManager = new TranscodeCacheManager(_mockPaths.Object, _mockCacheLogger.Object);

        _mockProviderLogger = new Mock<ILogger<PreTranscodeMediaSourceProvider>>();
        _provider = new PreTranscodeMediaSourceProvider(_cacheManager, _mockProviderLogger.Object);

        // Set up Plugin.Instance so GetMediaSources doesn't early-return
        TestHelper.SetPluginInstance();
    }

    [Fact]
    public async Task GetMediaSources_NonEpisode_ReturnsEmpty()
    {
        // A non-Episode item should return no sources
        BaseItem movie = new Mock<BaseItem>().Object;
        IEnumerable<MediaSourceInfo> result = await _provider.GetMediaSources(movie, CancellationToken.None);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetMediaSources_NoCachedFile_ReturnsEmpty()
    {
        Episode episode = new Episode { Id = Guid.NewGuid() };
        IEnumerable<MediaSourceInfo> result = await _provider.GetMediaSources(episode, CancellationToken.None);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetMediaSources_WithCachedFile_ReturnsSource()
    {
        // Arrange
        Guid episodeId = Guid.NewGuid();
        Episode episode = new Episode { Id = episodeId };

        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_full.mp4");
        File.WriteAllBytes(filePath, new byte[10240]); // 10 KB

        long durationTicks = TimeSpan.FromMinutes(5).Ticks;
        _cacheManager.RegisterCacheEntry(episodeId, filePath, durationTicks);

        // Act
        IEnumerable<MediaSourceInfo> result = await _provider.GetMediaSources(episode, CancellationToken.None);
        List<MediaSourceInfo> sources = result.ToList();

        // Assert
        Assert.Single(sources);
        MediaSourceInfo source = sources[0];

        // ID should match episode GUID without dashes (for auto-play source selection)
        Assert.Equal(episodeId.ToString("N"), source.Id);
        Assert.Equal(filePath, source.Path);
        Assert.Equal("mp4", source.Container);
        Assert.True(source.SupportsDirectPlay);
        Assert.True(source.SupportsDirectStream);
        Assert.Equal(durationTicks, source.RunTimeTicks);
    }

    [Fact]
    public async Task GetMediaSources_SourceHasWidth1921()
    {
        // Width=1921 is intentional to sort before the original source (Width=1920)
        Guid episodeId = Guid.NewGuid();
        Episode episode = new Episode { Id = episodeId };

        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_full.mp4");
        File.WriteAllBytes(filePath, new byte[10240]);

        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        IEnumerable<MediaSourceInfo> result = await _provider.GetMediaSources(episode, CancellationToken.None);
        MediaSourceInfo source = result.First();

        MediaStream videoStream = source.MediaStreams.First(s => s.Type == MediaStreamType.Video);
        Assert.Equal(1921, videoStream.Width);
        Assert.Equal("h264", videoStream.Codec);
        Assert.True(videoStream.IsAVC);
    }

    [Fact]
    public async Task GetMediaSources_SourceHasCorrectAudioMetadata()
    {
        Guid episodeId = Guid.NewGuid();
        Episode episode = new Episode { Id = episodeId };

        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_full.mp4");
        File.WriteAllBytes(filePath, new byte[10240]);

        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        IEnumerable<MediaSourceInfo> result = await _provider.GetMediaSources(episode, CancellationToken.None);
        MediaSourceInfo source = result.First();

        MediaStream audioStream = source.MediaStreams.First(s => s.Type == MediaStreamType.Audio);
        Assert.Equal("aac", audioStream.Codec);
        Assert.Equal(128000, audioStream.BitRate);
    }

    [Fact]
    public async Task GetMediaSources_UsesCacheEntryMetadata()
    {
        // When CacheEntry has metadata (FrameRate, AudioChannels, etc.),
        // the provider should use those values instead of defaults
        Guid episodeId = Guid.NewGuid();
        Episode episode = new Episode { Id = episodeId };

        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_full.mp4");
        File.WriteAllBytes(filePath, new byte[10240]);

        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        // Update cache entry with probed metadata
        CacheEntry? entry = _cacheManager.GetCacheEntry(episodeId);
        Assert.NotNull(entry);
        entry.FrameRate = 29.97f;
        entry.AudioChannels = 6;
        entry.AudioSampleRate = 48000;

        IEnumerable<MediaSourceInfo> result = await _provider.GetMediaSources(episode, CancellationToken.None);
        MediaSourceInfo source = result.First();

        MediaStream videoStream = source.MediaStreams.First(s => s.Type == MediaStreamType.Video);
        Assert.Equal(29.97f, videoStream.AverageFrameRate);

        MediaStream audioStream = source.MediaStreams.First(s => s.Type == MediaStreamType.Audio);
        Assert.Equal(6, audioStream.Channels);
        Assert.Equal(48000, audioStream.SampleRate);
        Assert.Equal("5.1", audioStream.ChannelLayout);
    }

    [Fact]
    public void OpenMediaSource_ThrowsNotSupported()
    {
        Assert.Throws<NotSupportedException>(() =>
            _provider.OpenMediaSource("token", new List<ILiveStream>(), CancellationToken.None).GetAwaiter().GetResult());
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
