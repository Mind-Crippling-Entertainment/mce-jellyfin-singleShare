using Jellyfin.Plugin.SingleShare.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.SingleShare;

/// <summary>
/// Main entry point for the Single Session Share Jellyfin plugin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Unique identifier for the Single Session Share plugin.
    /// </summary>
    public static readonly Guid PluginId = Guid.Parse("e7b4a8c2-9d31-4f6a-8e15-3c2a9b7d4e01");

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin application paths.</param>
    /// <param name="xmlSerializer">XML serializer for plugin configuration.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Single Session Share";

    /// <inheritdoc />
    public override Guid Id => PluginId;

    /// <inheritdoc />
    public override string Description =>
        "Create single-session, login-free share links for a movie, episode, season, or series.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        var ns = GetType().Namespace;
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = $"{ns}.Configuration.configPage.html"
            },
            new PluginPageInfo
            {
                Name = "SingleShareManager",
                DisplayName = "Single Session Shares",
                EnableInMainMenu = true,
                MenuSection = "server",
                MenuIcon = "share",
                EmbeddedResourcePath = $"{ns}.Configuration.shareManagerPage.html"
            }
        ];
    }
}
