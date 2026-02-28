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
    public void EvictOldest_MultipleEvictions_RemovesInLruOrder()
    {
        // Arrange: add 4 entries, access them in a specific order
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        Guid[] ids = new Guid[4];
        for (int i = 0; i < 4; i++)
        {
            ids[i] = Guid.NewGuid();
            string path = Path.Combine(cacheDir, $"{ids[i]}_5min.mp4");
            File.WriteAllBytes(path, new byte[256]);
            _cacheManager.RegisterCacheEntry(ids[i], path, TimeSpan.FromMinutes(5).Ticks);
        }

        // Access ids[2] and ids[3] to make ids[0] and ids[1] LRU candidates
        _cacheManager.TryGetCachedFile(ids[2], out _);
        _cacheManager.TryGetCachedFile(ids[3], out _);

        // Act: evict twice
        _cacheManager.EvictOldest(); // should remove ids[0]
        _cacheManager.EvictOldest(); // should remove ids[1]

        // Assert
        Assert.False(_cacheManager.TryGetCachedFile(ids[0], out _));
        Assert.False(_cacheManager.TryGetCachedFile(ids[1], out _));
        Assert.True(_cacheManager.TryGetCachedFile(ids[2], out _));
        Assert.True(_cacheManager.TryGetCachedFile(ids[3], out _));
    }

    [Fact]
    public void EvictOldest_EmptyCache_DoesNotThrow()
    {
        // Should be safe to call on empty cache
        _cacheManager.EvictOldest();
        Assert.Equal(0, _cacheManager.GetCacheSizeBytes());
    }

    [Fact]
    public void EvictOldest_AccessUpdatesLruOrder()
    {
        // Arrange: add two entries, oldest first
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        Guid oldId = Guid.NewGuid();
        string oldPath = Path.Combine(cacheDir, $"{oldId}_5min.mp4");
        File.WriteAllBytes(oldPath, new byte[512]);
        _cacheManager.RegisterCacheEntry(oldId, oldPath, TimeSpan.FromMinutes(5).Ticks);

        Guid newId = Guid.NewGuid();
        string newPath = Path.Combine(cacheDir, $"{newId}_5min.mp4");
        File.WriteAllBytes(newPath, new byte[512]);
        _cacheManager.RegisterCacheEntry(newId, newPath, TimeSpan.FromMinutes(5).Ticks);

        // Access the OLD entry to make it most-recently-accessed
        _cacheManager.TryGetCachedFile(oldId, out _);

        // Act: evict oldest — should now remove the "new" entry (least recently accessed)
        _cacheManager.EvictOldest();

        // Assert
        Assert.True(_cacheManager.TryGetCachedFile(oldId, out _)); // survived because we accessed it
        Assert.False(_cacheManager.TryGetCachedFile(newId, out _)); // evicted
    }

    [Fact]
    public void GetCacheSizeBytes_AccumulatesAcrossEntries()
    {
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        long totalExpected = 0;
        for (int i = 0; i < 5; i++)
        {
            Guid id = Guid.NewGuid();
            int size = (i + 1) * 1024; // 1KB, 2KB, 3KB, 4KB, 5KB
            string path = Path.Combine(cacheDir, $"{id}_5min.mp4");
            File.WriteAllBytes(path, new byte[size]);
            _cacheManager.RegisterCacheEntry(id, path, TimeSpan.FromMinutes(5).Ticks);
            totalExpected += size;
        }

        Assert.Equal(totalExpected, _cacheManager.GetCacheSizeBytes());
    }

    [Fact]
    public void GetCacheSizeBytes_DecreasesAfterEviction()
    {
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        Guid id1 = Guid.NewGuid();
        string path1 = Path.Combine(cacheDir, $"{id1}_5min.mp4");
        File.WriteAllBytes(path1, new byte[2048]);
        _cacheManager.RegisterCacheEntry(id1, path1, TimeSpan.FromMinutes(5).Ticks);

        Guid id2 = Guid.NewGuid();
        string path2 = Path.Combine(cacheDir, $"{id2}_5min.mp4");
        File.WriteAllBytes(path2, new byte[4096]);
        _cacheManager.RegisterCacheEntry(id2, path2, TimeSpan.FromMinutes(5).Ticks);

        Assert.Equal(2048 + 4096, _cacheManager.GetCacheSizeBytes());

        // Access id2 so id1 gets evicted
        _cacheManager.TryGetCachedFile(id2, out _);
        _cacheManager.EvictOldest();

        Assert.Equal(4096, _cacheManager.GetCacheSizeBytes());
    }

    [Fact]
    public void CleanupOrphans_RemovesFilesWithNoEntry()
    {
        string cacheDir = _cacheManager.GetCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        // Create a registered file
        Guid registeredId = Guid.NewGuid();
        string registeredPath = Path.Combine(cacheDir, $"{registeredId}_5min.mp4");
        File.WriteAllBytes(registeredPath, new byte[512]);
        _cacheManager.RegisterCacheEntry(registeredId, registeredPath, TimeSpan.FromMinutes(5).Ticks);

        // Create an orphaned file (not registered)
        string orphanPath = Path.Combine(cacheDir, "orphan_file.mp4");
        File.WriteAllBytes(orphanPath, new byte[256]);

        // Act
        _cacheManager.CleanupOrphans();

        // Assert
        Assert.True(File.Exists(registeredPath)); // registered file should survive
        Assert.False(File.Exists(orphanPath)); // orphan should be deleted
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
