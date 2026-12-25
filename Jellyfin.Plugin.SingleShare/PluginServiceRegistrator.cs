using Jellyfin.Plugin.SingleShare.Services;
using Jellyfin.Plugin.SingleShare.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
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
        serviceCollection.AddSingleton<IPublicUrlResolver, PublicUrlResolver>();
        serviceCollection.AddHostedService<ShareCleanupHostedService>();
        serviceCollection.AddTransient<IStartupFilter, WebClientInjectionStartupFilter>();
    }
}
