using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PreTranscode.Tests;

public class PlaybackDeliveryHandlerTests : IDisposable
{
    private readonly Mock<ISessionManager> _mockSessionManager;
    private readonly Mock<IApplicationPaths> _mockPaths;
    private readonly Mock<ILogger<TranscodeCacheManager>> _mockCacheLogger;
    private readonly Mock<ILogger<PlaybackDeliveryHandler>> _mockLogger;
    private readonly string _tempDir;
    private readonly TranscodeCacheManager _cacheManager;
    private readonly PlaybackDeliveryHandler _handler;

    public PlaybackDeliveryHandlerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pretranscode_delivery_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _mockPaths = new Mock<IApplicationPaths>();
        _mockPaths.Setup(p => p.CachePath).Returns(_tempDir);
        _mockCacheLogger = new Mock<ILogger<TranscodeCacheManager>>();
        _cacheManager = new TranscodeCacheManager(_mockPaths.Object, _mockCacheLogger.Object);

        _mockSessionManager = new Mock<ISessionManager>();
        _mockLogger = new Mock<ILogger<PlaybackDeliveryHandler>>();

        _handler = new PlaybackDeliveryHandler(
            _mockSessionManager.Object,
            _cacheManager,
            _mockLogger.Object);

        // Set up Plugin.Instance so OnPlaybackStart doesn't early-return
        TestHelper.SetPluginInstance();
    }

    [Fact]
    public async Task StartAsync_SubscribesToPlaybackEvents()
    {
        await _handler.StartAsync(CancellationToken.None);

        // Verify event subscriptions by checking the mock was accessed
        _mockSessionManager.VerifyAdd(s => s.PlaybackStart += It.IsAny<EventHandler<PlaybackProgressEventArgs>>(), Times.Once);
        _mockSessionManager.VerifyAdd(s => s.PlaybackStopped += It.IsAny<EventHandler<PlaybackStopEventArgs>>(), Times.Once);
    }

    [Fact]
    public async Task StopAsync_UnsubscribesFromPlaybackEvents()
    {
        await _handler.StartAsync(CancellationToken.None);
        await _handler.StopAsync(CancellationToken.None);

        _mockSessionManager.VerifyRemove(s => s.PlaybackStart -= It.IsAny<EventHandler<PlaybackProgressEventArgs>>(), Times.Once);
        _mockSessionManager.VerifyRemove(s => s.PlaybackStopped -= It.IsAny<EventHandler<PlaybackStopEventArgs>>(), Times.Once);
    }

    [Fact]
    public async Task OnPlaybackStopped_WithCachedSession_RemovesCacheEntry()
    {
        // Arrange: register a cached file
        Guid episodeId = Guid.NewGuid();
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_5min.mp4");
        File.WriteAllBytes(filePath, new byte[10240]);
        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        // Verify cache entry exists
        Assert.True(_cacheManager.TryGetCachedFile(episodeId, out _));

        // Simulate: start handler, trigger playback start (to track session), then stop
        EventHandler<PlaybackProgressEventArgs>? playbackStartHandler = null;
        EventHandler<PlaybackStopEventArgs>? playbackStoppedHandler = null;
        _mockSessionManager.SetupAdd(s => s.PlaybackStart += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => playbackStartHandler = h);
        _mockSessionManager.SetupAdd(s => s.PlaybackStopped += It.IsAny<EventHandler<PlaybackStopEventArgs>>())
            .Callback<EventHandler<PlaybackStopEventArgs>>(h => playbackStoppedHandler = h);

        await _handler.StartAsync(CancellationToken.None);

        Episode episode = new Episode { Id = episodeId };
        SessionInfo session = new SessionInfo(new Mock<ISessionManager>().Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "session-1"
        };

        // Fire playback start event
        PlaybackProgressEventArgs startArgs = new PlaybackProgressEventArgs
        {
            Item = episode,
            Session = session
        };
        playbackStartHandler?.Invoke(this, startArgs);

        // Fire playback stopped event
        PlaybackStopEventArgs stopArgs = new PlaybackStopEventArgs
        {
            Item = episode,
            Session = session
        };
        playbackStoppedHandler?.Invoke(this, stopArgs);

        // Assert: cache entry should be removed after stop
        Assert.False(_cacheManager.TryGetCachedFile(episodeId, out _));
        Assert.False(File.Exists(filePath));
    }

    [Fact]
    public async Task OnPlaybackStopped_NonEpisode_DoesNothing()
    {
        // Arrange: register a cached file
        Guid episodeId = Guid.NewGuid();
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_5min.mp4");
        File.WriteAllBytes(filePath, new byte[10240]);
        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        EventHandler<PlaybackStopEventArgs>? playbackStoppedHandler = null;
        _mockSessionManager.SetupAdd(s => s.PlaybackStopped += It.IsAny<EventHandler<PlaybackStopEventArgs>>())
            .Callback<EventHandler<PlaybackStopEventArgs>>(h => playbackStoppedHandler = h);

        await _handler.StartAsync(CancellationToken.None);

        // Fire event with a non-Episode item (use a mock BaseItem)
        PlaybackStopEventArgs stopArgs = new PlaybackStopEventArgs
        {
            Item = new Mock<MediaBrowser.Controller.Entities.BaseItem>().Object
        };
        playbackStoppedHandler?.Invoke(this, stopArgs);

        // Assert: cache should still exist
        Assert.True(_cacheManager.TryGetCachedFile(episodeId, out _));
    }

    [Fact]
    public async Task OnPlaybackStopped_NoCachedContent_DoesNothing()
    {
        // Arrange: no cache entry
        Guid episodeId = Guid.NewGuid();

        EventHandler<PlaybackProgressEventArgs>? playbackStartHandler = null;
        EventHandler<PlaybackStopEventArgs>? playbackStoppedHandler = null;
        _mockSessionManager.SetupAdd(s => s.PlaybackStart += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => playbackStartHandler = h);
        _mockSessionManager.SetupAdd(s => s.PlaybackStopped += It.IsAny<EventHandler<PlaybackStopEventArgs>>())
            .Callback<EventHandler<PlaybackStopEventArgs>>(h => playbackStoppedHandler = h);

        await _handler.StartAsync(CancellationToken.None);

        Episode episode = new Episode { Id = episodeId };
        SessionInfo session = new SessionInfo(new Mock<ISessionManager>().Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "session-1"
        };

        // Fire start + stop — should not throw
        PlaybackProgressEventArgs startArgs = new PlaybackProgressEventArgs
        {
            Item = episode,
            Session = session
        };
        playbackStartHandler?.Invoke(this, startArgs);

        PlaybackStopEventArgs stopArgs = new PlaybackStopEventArgs
        {
            Item = episode,
            Session = session
        };
        playbackStoppedHandler?.Invoke(this, stopArgs);

        // No assertions needed — test verifies no exceptions thrown
    }

    [Fact]
    public async Task MultiUser_IndependentSessionTracking()
    {
        // Arrange: two different episodes cached for two different users
        Guid episode1Id = Guid.NewGuid();
        Guid episode2Id = Guid.NewGuid();
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        string file1 = Path.Combine(cacheDir, $"{episode1Id}_5min.mp4");
        string file2 = Path.Combine(cacheDir, $"{episode2Id}_5min.mp4");
        File.WriteAllBytes(file1, new byte[10240]);
        File.WriteAllBytes(file2, new byte[10240]);
        _cacheManager.RegisterCacheEntry(episode1Id, file1, TimeSpan.FromMinutes(5).Ticks);
        _cacheManager.RegisterCacheEntry(episode2Id, file2, TimeSpan.FromMinutes(5).Ticks);

        EventHandler<PlaybackProgressEventArgs>? playbackStartHandler = null;
        EventHandler<PlaybackStopEventArgs>? playbackStoppedHandler = null;
        _mockSessionManager.SetupAdd(s => s.PlaybackStart += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => playbackStartHandler = h);
        _mockSessionManager.SetupAdd(s => s.PlaybackStopped += It.IsAny<EventHandler<PlaybackStopEventArgs>>())
            .Callback<EventHandler<PlaybackStopEventArgs>>(h => playbackStoppedHandler = h);

        await _handler.StartAsync(CancellationToken.None);

        Episode episode1 = new Episode { Id = episode1Id };
        Episode episode2 = new Episode { Id = episode2Id };

        SessionInfo session1 = new SessionInfo(new Mock<ISessionManager>().Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "user1-session"
        };
        SessionInfo session2 = new SessionInfo(new Mock<ISessionManager>().Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "user2-session"
        };

        // Both users start playback
        playbackStartHandler?.Invoke(this, new PlaybackProgressEventArgs { Item = episode1, Session = session1 });
        playbackStartHandler?.Invoke(this, new PlaybackProgressEventArgs { Item = episode2, Session = session2 });

        // User 1 stops — only their cache entry should be removed
        playbackStoppedHandler?.Invoke(this, new PlaybackStopEventArgs { Item = episode1, Session = session1 });

        Assert.False(_cacheManager.TryGetCachedFile(episode1Id, out _));
        Assert.True(_cacheManager.TryGetCachedFile(episode2Id, out _));

        // User 2 stops — their cache entry should also be removed
        playbackStoppedHandler?.Invoke(this, new PlaybackStopEventArgs { Item = episode2, Session = session2 });

        Assert.False(_cacheManager.TryGetCachedFile(episode2Id, out _));
    }

    [Fact]
    public async Task Dispose_CleansUpEventHandlers()
    {
        await _handler.StartAsync(CancellationToken.None);
        _handler.Dispose();

        // Should not throw when disposed
        _handler.Dispose(); // Double-dispose should be safe
    }

    public void Dispose()
    {
        _handler.Dispose();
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
