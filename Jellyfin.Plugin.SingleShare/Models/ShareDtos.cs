namespace Jellyfin.Plugin.SingleShare.Models;

/// <summary>
/// Request payload for creating a new single-session share.
/// </summary>
public class CreateShareRequest
{
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the requested lifetime in hours. Defaults to plugin configuration when omitted.
    /// </summary>
    public int? ExpirationHours { get; set; }

    /// <summary>
    /// Gets or sets the requested idle timeout in minutes. Defaults to plugin configuration when omitted.
    /// </summary>
    public int? IdleTimeoutMinutes { get; set; }

    /// <summary>
    /// Gets or sets an optional PIN/passcode required to claim the share session.
    /// </summary>
    public string? Pin { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether downloads should be permitted for this share
    /// (only honored if allowed in plugin configuration).
    /// </summary>
    public bool AllowDownload { get; set; }
}

/// <summary>
/// Summary of a share returned to authenticated Jellyfin users in the management UI.
/// </summary>
public class ShareSummaryDto
{
    public Guid Id { get; set; }

    public string ShareUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional local-network share URL when the creator is on a LAN
    /// and <see cref="ShareUrl"/> was resolved to a separate external public address.
    /// </summary>
    public string? LocalShareUrl { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="ShareUrl"/> points to a local/private
    /// network address (meaning external viewers outside the LAN will not be able to reach it).
    /// </summary>
    public bool IsLocalAddress { get; set; }

    /// <summary>
    /// Gets or sets how <see cref="ShareUrl"/>'s base address was resolved.
    /// </summary>
    public string PublicUrlSource { get; set; } = string.Empty;

    public Guid ItemId { get; set; }

    public string ItemName { get; set; } = string.Empty;

    public string ItemType { get; set; } = string.Empty;

    public ShareScopeType ScopeType { get; set; }

    public int PlayableItemCount { get; set; }

    public ShareStatus Status { get; set; }

    public string CreatedByUserName { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public DateTimeOffset EffectiveExpiresAtUtc { get; set; }

    public int IdleTimeoutMinutes { get; set; }

    public bool HasPin { get; set; }

    public bool AllowDownload { get; set; }

    public DateTimeOffset? ClaimedAtUtc { get; set; }

    public DateTimeOffset? LastActivityAtUtc { get; set; }

    public string? ViewerRemoteIp { get; set; }

    public string? ViewerUserAgent { get; set; }
}

/// <summary>
/// Represents a media item that can be shared (returned by search and now-playing endpoints).
/// </summary>
public class ShareableItemDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string? SeriesName { get; set; }

    public int? ProductionYear { get; set; }

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }

    public string? DeviceName { get; set; }

    public string? ClientName { get; set; }
}

/// <summary>
/// Request payload sent by a guest viewer to claim a single-session share.
/// </summary>
public class ClaimShareRequest
{
    public string? Pin { get; set; }
}

/// <summary>
/// Subtitle track metadata exposed to the guest web player.
/// </summary>
public class GuestSubtitleTrackDto
{
    public int Index { get; set; }

    public string Language { get; set; } = string.Empty;

    public string DisplayTitle { get; set; } = string.Empty;

    public bool IsDefault { get; set; }

    public string Url { get; set; } = string.Empty;
}

/// <summary>
/// Playable media item metadata exposed strictly within a claimed single-session share.
/// </summary>
public class GuestPlayableItemDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string? Overview { get; set; }

    public int? ProductionYear { get; set; }

    public string? SeriesName { get; set; }

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }

    public long? RunTimeTicks { get; set; }

    public string StreamUrl { get; set; } = string.Empty;

    public string? DownloadUrl { get; set; }

    public string? PosterUrl { get; set; }

    public string? BackdropUrl { get; set; }

    public List<GuestSubtitleTrackDto> Subtitles { get; set; } = [];
}

/// <summary>
/// Response returned to a guest viewer after claiming or refreshing a share session.
/// </summary>
public class GuestSharePayloadDto
{
    public Guid ShareId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string ItemType { get; set; } = string.Empty;

    public ShareScopeType ScopeType { get; set; }

    public string? Overview { get; set; }

    public int? ProductionYear { get; set; }

    public string? PosterUrl { get; set; }

    public string? BackdropUrl { get; set; }

    public bool AllowDownload { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public DateTimeOffset EffectiveExpiresAtUtc { get; set; }

    public int IdleTimeoutMinutes { get; set; }

    public List<GuestPlayableItemDto> Items { get; set; } = [];
}

/// <summary>
/// Heartbeat/status payload for an active guest session.
/// </summary>
public class GuestSessionStatusDto
{
    public bool Active { get; set; }

    public ShareStatus Status { get; set; }

    public DateTimeOffset EffectiveExpiresAtUtc { get; set; }

    public int RemainingSeconds { get; set; }
}

/// <summary>
/// Admin view of a specific Jellyfin user's Single Session Share permission.
/// </summary>
public class UserSharePermissionDto
{
    public Guid UserId { get; set; }

    public string UserName { get; set; } = string.Empty;

    public bool IsAdministrator { get; set; }

    public bool CanCreateShares { get; set; }

    public bool AllowAllNonAdminUsersByDefault { get; set; }

    public bool PluginEnabled { get; set; }
}

/// <summary>
/// Request payload for an administrator to grant or revoke share permission for a specific user.
/// </summary>
public class UpdateUserSharePermissionRequest
{
    public bool CanCreateShares { get; set; }
}

/// <summary>
/// Describes the current user's share permissions and default creation limits for the web UI.
/// </summary>
public class SharePermissionsDto
{
    public bool Enabled { get; set; }

    public bool CanCreateShares { get; set; }

    public bool IsAdministrator { get; set; }

    public bool EnableBrowseShareButtons { get; set; }

    public bool EnablePlayerShareButton { get; set; }

    public bool AllowDownloads { get; set; }

    public int DefaultExpirationHours { get; set; }

    public int MaxExpirationHours { get; set; }

    public int IdleTimeoutMinutes { get; set; }
}

/// <summary>
/// Describes the resolved public share URL and remote-access status for the management UI.
/// </summary>
public class ShareServerInfoDto
{
    public string ResolvedBaseUrl { get; set; } = string.Empty;

    public string UrlSource { get; set; } = string.Empty;

    public bool IsLocalAddress { get; set; }

    public bool RemoteAccessEnabled { get; set; }

    public bool HasConfiguredPublicBaseUrl { get; set; }

    public bool AutoDetectPublicIp { get; set; }
}
