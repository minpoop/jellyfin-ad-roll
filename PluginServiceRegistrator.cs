using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.AdRoll;

/// <summary>Registers Ad Roll's background services with Jellyfin.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // One MidRollService, shared by the playback watcher and the web API.
        serviceCollection.AddSingleton<MidRollService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<MidRollService>());
        serviceCollection.AddHostedService<WebClientInjector>();
        serviceCollection.AddHostedService<HideAdsLibraryService>();
    }
}
