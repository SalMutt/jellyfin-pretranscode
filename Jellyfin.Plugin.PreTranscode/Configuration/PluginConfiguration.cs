using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.PreTranscode.Configuration;

/// <summary>
/// Configuration for the Pre-Transcode plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether pre-transcoding is enabled.
    /// </summary>
    public bool EnablePreTranscoding { get; set; } = true;

    /// <summary>
    /// Gets or sets the credits detection threshold as a percentage of total runtime.
    /// When playback reaches this percentage and no chapter markers are found, credits are assumed to have started.
    /// </summary>
    public int CreditsThresholdPercent { get; set; } = 90;

    /// <summary>
    /// Gets or sets the maximum cache size in gigabytes.
    /// </summary>
    public int MaxCacheSizeGb { get; set; } = 10;

    /// <summary>
    /// Gets or sets the maximum number of concurrent pre-transcode jobs.
    /// </summary>
    public int MaxConcurrentJobs { get; set; } = 1;

    /// <summary>
    /// Gets or sets the number of minutes to pre-transcode from the beginning of the next episode.
    /// </summary>
    public int PreTranscodeMinutes { get; set; } = 5;

    /// <summary>
    /// Gets or sets the cache directory path. If empty, defaults to a subdirectory within the Jellyfin cache folder.
    /// </summary>
    public string CacheDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether already-watched episodes should be skipped.
    /// </summary>
    public bool SkipWatchedEpisodes { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether pre-transcoded files should be
    /// advertised as direct-play media sources for instant playback.
    /// </summary>
    public bool EnableDirectPlayInjection { get; set; } = true;
}
