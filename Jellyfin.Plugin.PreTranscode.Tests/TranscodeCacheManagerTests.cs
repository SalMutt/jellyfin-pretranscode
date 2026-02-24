using System;
using System.IO;
using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PreTranscode.Tests;

public class TranscodeCacheManagerTests : IDisposable
{
    private readonly Mock<IApplicationPaths> _mockPaths;
    private readonly Mock<ILogger<TranscodeCacheManager>> _mockLogger;
    private readonly string _tempDir;
    private readonly TranscodeCacheManager _cacheManager;

    public TranscodeCacheManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pretranscode_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _mockPaths = new Mock<IApplicationPaths>();
        _mockPaths.Setup(p => p.CachePath).Returns(_tempDir);
        _mockLogger = new Mock<ILogger<TranscodeCacheManager>>();
        _cacheManager = new TranscodeCacheManager(_mockPaths.Object, _mockLogger.Object);
    }

    [Fact]
    public void GetCacheDirectory_Default_ReturnsCacheSubdirectory()
    {
        // Plugin.Instance is null, so it should use default path
        string result = _cacheManager.GetCacheDirectory();
        Assert.Equal(Path.Combine(_tempDir, "pretranscode"), result);
    }

    [Fact]
    public void GetCacheSizeBytes_EmptyCache_ReturnsZero()
    {
        long size = _cacheManager.GetCacheSizeBytes();
        Assert.Equal(0, size);
    }

    [Fact]
    public void RegisterCacheEntry_ValidFile_TracksEntry()
    {
        // Arrange
        Guid episodeId = Guid.NewGuid();
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_5min.mp4");
        File.WriteAllBytes(filePath, new byte[1024]);

        // Act
        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        // Assert
        Assert.Equal(1024, _cacheManager.GetCacheSizeBytes());
        Assert.True(_cacheManager.TryGetCachedFile(episodeId, out string? cachedPath));
        Assert.Equal(filePath, cachedPath);
    }

    [Fact]
    public void TryGetCachedFile_NotInCache_ReturnsFalse()
    {
        Guid episodeId = Guid.NewGuid();
        bool result = _cacheManager.TryGetCachedFile(episodeId, out string? filePath);
        Assert.False(result);
        Assert.Null(filePath);
    }

    [Fact]
    public void TryGetCachedFile_InCache_UpdatesAccessTime()
    {
        // Arrange
        Guid episodeId = Guid.NewGuid();
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_5min.mp4");
        File.WriteAllBytes(filePath, new byte[512]);
        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        // Act
        bool result = _cacheManager.TryGetCachedFile(episodeId, out _);

        // Assert
        Assert.True(result);
        Assert.Equal(1, _cacheManager.CacheHits);
        Assert.Equal(0, _cacheManager.CacheMisses);
    }

    [Fact]
    public void TryGetCachedFile_Miss_IncrementsMissCounter()
    {
        _cacheManager.TryGetCachedFile(Guid.NewGuid(), out _);
        Assert.Equal(0, _cacheManager.CacheHits);
        Assert.Equal(1, _cacheManager.CacheMisses);
    }

    [Fact]
    public void RemoveEntry_RemovesFromCacheAndDisk()
    {
        // Arrange
        Guid episodeId = Guid.NewGuid();
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_5min.mp4");
        File.WriteAllBytes(filePath, new byte[1024]);
        _cacheManager.RegisterCacheEntry(episodeId, filePath, TimeSpan.FromMinutes(5).Ticks);

        // Act
        _cacheManager.RemoveEntry(episodeId);

        // Assert
        Assert.False(_cacheManager.TryGetCachedFile(episodeId, out _));
        Assert.False(File.Exists(filePath));
        Assert.Equal(0, _cacheManager.GetCacheSizeBytes());
    }

    [Fact]
    public void EvictOldest_RemovesLeastRecentlyAccessed()
    {
        // Arrange
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        Guid oldEpisodeId = Guid.NewGuid();
        string oldPath = Path.Combine(cacheDir, $"{oldEpisodeId}_5min.mp4");
        File.WriteAllBytes(oldPath, new byte[512]);
        _cacheManager.RegisterCacheEntry(oldEpisodeId, oldPath, TimeSpan.FromMinutes(5).Ticks);

        Guid newEpisodeId = Guid.NewGuid();
        string newPath = Path.Combine(cacheDir, $"{newEpisodeId}_5min.mp4");
        File.WriteAllBytes(newPath, new byte[512]);
        _cacheManager.RegisterCacheEntry(newEpisodeId, newPath, TimeSpan.FromMinutes(5).Ticks);

        // Access the newer one to make the old one the LRU candidate
        _cacheManager.TryGetCachedFile(newEpisodeId, out _);

        // Act
        _cacheManager.EvictOldest();

        // Assert - old entry should be evicted
        Assert.False(_cacheManager.TryGetCachedFile(oldEpisodeId, out _));
        Assert.True(_cacheManager.TryGetCachedFile(newEpisodeId, out _));
    }

    [Fact]
    public void GetCacheEntry_ReturnsEntryWithDuration()
    {
        // Arrange
        Guid episodeId = Guid.NewGuid();
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);
        string filePath = Path.Combine(cacheDir, $"{episodeId}_5min.mp4");
        File.WriteAllBytes(filePath, new byte[1024]);
        long durationTicks = TimeSpan.FromMinutes(5).Ticks;
        _cacheManager.RegisterCacheEntry(episodeId, filePath, durationTicks);

        // Act
        CacheEntry? entry = _cacheManager.GetCacheEntry(episodeId);

        // Assert
        Assert.NotNull(entry);
        Assert.Equal(episodeId, entry.EpisodeId);
        Assert.Equal(durationTicks, entry.DurationTicks);
        Assert.Equal(1024, entry.SizeBytes);
    }

    [Fact]
    public void GetCacheEntry_NotFound_ReturnsNull()
    {
        CacheEntry? entry = _cacheManager.GetCacheEntry(Guid.NewGuid());
        Assert.Null(entry);
    }

    [Fact]
    public void ClearCache_RemovesAllEntries()
    {
        // Arrange
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        for (int i = 0; i < 3; i++)
        {
            Guid id = Guid.NewGuid();
            string path = Path.Combine(cacheDir, $"{id}_5min.mp4");
            File.WriteAllBytes(path, new byte[256]);
            _cacheManager.RegisterCacheEntry(id, path, TimeSpan.FromMinutes(5).Ticks);
        }

        Assert.Equal(3, _cacheManager.GetAllEntries().Count);

        // Act
        _cacheManager.ClearCache();

        // Assert
        Assert.Empty(_cacheManager.GetAllEntries());
        Assert.Equal(0, _cacheManager.GetCacheSizeBytes());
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
            // Cleanup is best-effort in tests
        }
    }
}
