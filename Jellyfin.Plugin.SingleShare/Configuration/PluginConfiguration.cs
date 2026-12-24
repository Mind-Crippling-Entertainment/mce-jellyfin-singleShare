using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SingleShare.Configuration;

/// <summary>
/// Configuration settings for the Single Session Share plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether single-session sharing is enabled globally.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether non-administrator Jellyfin users may create shares
    /// for items they have permission to view.
    /// </summary>
    public bool AllowNonAdminUsers { get; set; } = true;

    /// <summary>
    /// Gets or sets the default lifetime (in hours) for a newly created share link.
    /// </summary>
    public int DefaultExpirationHours { get; set; } = 4;

    /// <summary>
    /// Gets or sets the maximum lifetime (in hours) allowed when creating a share link.
    /// </summary>
    public int MaxExpirationHours { get; set; } = 48;

    /// <summary>
    /// Gets or sets the idle timeout (in minutes) after a viewer claims a share session.
    /// When no playback or heartbeat activity occurs for this duration, the session ends permanently.
    /// </summary>
    public int IdleTimeoutMinutes { get; set; } = 45;

    /// <summary>
    /// Gets or sets the maximum number of active or waiting shares a single user may have at once.
    /// </summary>
    public int MaxActiveSharesPerUser { get; set; } = 5;

    /// <summary>
    /// Gets or sets a value indicating whether share creators are allowed to enable file downloads
    /// for guest viewers.
    /// </summary>
    public bool AllowDownloads { get; set; } = false;

    /// <summary>
    /// Gets or sets an optional public base URL override (for example, https://media.example.com)
    /// used when constructing shareable links behind a reverse proxy.
    /// </summary>
    public string PublicBaseUrl { get; set; } = string.Empty;
}
