using System;
using System.Collections.Generic;
using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PreTranscode.Tests;

public class CreditsDetectionServiceTests
{
    private readonly Mock<IChapterManager> _mockChapterManager;
    private readonly Mock<ILogger<CreditsDetectionService>> _mockLogger;
    private readonly CreditsDetectionService _service;

    public CreditsDetectionServiceTests()
    {
        _mockChapterManager = new Mock<IChapterManager>();
        _mockLogger = new Mock<ILogger<CreditsDetectionService>>();
        _service = new CreditsDetectionService(_mockChapterManager.Object, _mockLogger.Object);
    }

    [Fact]
    public void GetCreditsStartTicks_WithCreditsChapter_ReturnsChapterPosition()
    {
        // Arrange
        Episode episode = new Episode
        {
            Name = "Test Episode",
            RunTimeTicks = TimeSpan.FromMinutes(42).Ticks
        };

        long expectedTicks = TimeSpan.FromMinutes(38).Ticks;
        List<ChapterInfo> chapters = new List<ChapterInfo>
        {
            new ChapterInfo { Name = "Introduction", StartPositionTicks = 0 },
            new ChapterInfo { Name = "Act 1", StartPositionTicks = TimeSpan.FromMinutes(5).Ticks },
            new ChapterInfo { Name = "Credits", StartPositionTicks = expectedTicks }
        };

        _mockChapterManager.Setup(r => r.GetChapters(episode.Id)).Returns(chapters);

        // Act
        long? result = _service.GetCreditsStartTicks(episode);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(expectedTicks, result.Value);
    }

    [Fact]
    public void GetCreditsStartTicks_WithEndCreditsChapter_ReturnsChapterPosition()
    {
        // Arrange
        Episode episode = new Episode
        {
            Name = "Test Episode",
            RunTimeTicks = TimeSpan.FromMinutes(42).Ticks
        };

        long expectedTicks = TimeSpan.FromMinutes(39).Ticks;
        List<ChapterInfo> chapters = new List<ChapterInfo>
        {
            new ChapterInfo { Name = "End Credits", StartPositionTicks = expectedTicks }
        };

        _mockChapterManager.Setup(r => r.GetChapters(episode.Id)).Returns(chapters);

        // Act
        long? result = _service.GetCreditsStartTicks(episode);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(expectedTicks, result.Value);
    }

    [Fact]
    public void GetCreditsStartTicks_NoChapters_FallsBackToPercentage()
    {
        // Arrange
        long runtimeTicks = TimeSpan.FromMinutes(40).Ticks;
        Episode episode = new Episode
        {
            Name = "Test Episode",
            RunTimeTicks = runtimeTicks
        };

        _mockChapterManager.Setup(r => r.GetChapters(episode.Id)).Returns(new List<ChapterInfo>());

        // Act - Plugin.Instance is null, so it defaults to 90%
        long? result = _service.GetCreditsStartTicks(episode);

        // Assert
        Assert.NotNull(result);
        long expected = runtimeTicks * 90 / 100;
        Assert.Equal(expected, result.Value);
    }

    [Fact]
    public void GetCreditsStartTicks_NoRuntime_ReturnsNull()
    {
        // Arrange
        Episode episode = new Episode
        {
            Name = "Test Episode",
            RunTimeTicks = null
        };

        _mockChapterManager.Setup(r => r.GetChapters(episode.Id)).Returns(new List<ChapterInfo>());

        // Act
        long? result = _service.GetCreditsStartTicks(episode);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public void GetCreditsStartTicks_ThrowsOnNull()
    {
        Assert.Throws<ArgumentNullException>(() => _service.GetCreditsStartTicks(null!));
    }

    [Fact]
    public void IsInCredits_BeforeCredits_ReturnsFalse()
    {
        // Arrange
        long runtimeTicks = TimeSpan.FromMinutes(40).Ticks;
        Episode episode = new Episode
        {
            Name = "Test Episode",
            RunTimeTicks = runtimeTicks
        };

        _mockChapterManager.Setup(r => r.GetChapters(episode.Id)).Returns(new List<ChapterInfo>());

        long positionTicks = TimeSpan.FromMinutes(20).Ticks; // 50%, well before 90%

        // Act
        bool result = _service.IsInCredits(episode, positionTicks);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IsInCredits_DuringCredits_ReturnsTrue()
    {
        // Arrange
        long runtimeTicks = TimeSpan.FromMinutes(40).Ticks;
        Episode episode = new Episode
        {
            Name = "Test Episode",
            RunTimeTicks = runtimeTicks
        };

        _mockChapterManager.Setup(r => r.GetChapters(episode.Id)).Returns(new List<ChapterInfo>());

        long positionTicks = TimeSpan.FromMinutes(37).Ticks; // ~92.5%, past 90%

        // Act
        bool result = _service.IsInCredits(episode, positionTicks);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void GetCreditsStartTicks_ChapterNameCaseInsensitive()
    {
        // Arrange
        Episode episode = new Episode
        {
            Name = "Test Episode",
            RunTimeTicks = TimeSpan.FromMinutes(42).Ticks
        };

        long expectedTicks = TimeSpan.FromMinutes(38).Ticks;
        List<ChapterInfo> chapters = new List<ChapterInfo>
        {
            new ChapterInfo { Name = "CREDITS", StartPositionTicks = expectedTicks }
        };

        _mockChapterManager.Setup(r => r.GetChapters(episode.Id)).Returns(chapters);

        // Act
        long? result = _service.GetCreditsStartTicks(episode);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(expectedTicks, result.Value);
    }
}
