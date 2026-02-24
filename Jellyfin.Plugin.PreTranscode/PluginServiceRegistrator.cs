using Jellyfin.Plugin.PreTranscode.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PreTranscode;

/// <summary>
/// Registers plugin services into the Jellyfin DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<CreditsDetectionService>();
        serviceCollection.AddSingleton<NextEpisodeResolver>();
        serviceCollection.AddSingleton<TranscodeCacheManager>();
        serviceCollection.AddSingleton<TranscodeWorker>();

        // PreTranscodeScheduler is both a singleton (for DI injection) and a hosted service (for background processing)
        serviceCollection.AddSingleton<PreTranscodeScheduler>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<PreTranscodeScheduler>());

        // PlaybackProgressHandler and PlaybackDeliveryHandler are singletons wired as hosted services
        // (same pattern as PreTranscodeScheduler) to ensure the instance that subscribes to events
        // is the same one that unsubscribes in Dispose.
        serviceCollection.AddSingleton<PlaybackProgressHandler>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<PlaybackProgressHandler>());

        serviceCollection.AddSingleton<PlaybackDeliveryHandler>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<PlaybackDeliveryHandler>());
    }
}
