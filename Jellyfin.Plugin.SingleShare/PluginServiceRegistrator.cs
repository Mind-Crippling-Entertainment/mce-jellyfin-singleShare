using Jellyfin.Plugin.SingleShare.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SingleShare;

/// <summary>
/// Registers Single Session Share services into Jellyfin's dependency injection container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ISingleShareService, SingleShareService>();
        serviceCollection.AddHostedService<ShareCleanupHostedService>();
    }
}
