using System;
using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PreTranscode.Tests;

public class NextEpisodeResolverTests
{
    private readonly Mock<ILibraryManager> _mockLibraryManager;
    private readonly Mock<IUserDataManager> _mockUserDataManager;
    private readonly Mock<IUserManager> _mockUserManager;
    private readonly Mock<ILogger<NextEpisodeResolver>> _mockLogger;
    private readonly NextEpisodeResolver _resolver;

    public NextEpisodeResolverTests()
    {
        _mockLibraryManager = new Mock<ILibraryManager>();
        _mockUserDataManager = new Mock<IUserDataManager>();
        _mockUserManager = new Mock<IUserManager>();
        _mockLogger = new Mock<ILogger<NextEpisodeResolver>>();
        _resolver = new NextEpisodeResolver(
            _mockLibraryManager.Object,
            _mockUserDataManager.Object,
            _mockUserManager.Object,
            _mockLogger.Object);
    }

    [Fact]
    public void GetNextEpisode_ThrowsOnNull()
    {
        Assert.Throws<ArgumentNullException>(() => _resolver.GetNextEpisode(null!));
    }

    [Fact]
    public void ClearCache_DoesNotThrow()
    {
        // Verify that clearing cache on empty state works
        _resolver.ClearCache();
        _resolver.ClearCache(Guid.NewGuid());
    }
}
