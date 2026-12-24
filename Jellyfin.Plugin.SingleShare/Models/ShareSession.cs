using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.SingleShare.Models;

/// <summary>
/// Lifecycle status of a single-session share.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ShareStatus
{
    /// <summary>
    /// Created and waiting for the first viewer to claim the session.
    /// </summary>
    Waiting = 0,

    /// <summary>
    /// Claimed by a single viewer and currently active.
    /// </summary>
    Active = 1,

    /// <summary>
    /// Explicitly ended by the viewer.
    /// </summary>
    Ended = 2,

    /// <summary>
    /// Expired due to reaching its absolute lifetime or idle timeout.
    /// </summary>
    Expired = 3,

    /// <summary>
    /// Revoked by the share creator or an administrator.
    /// </summary>
    Revoked = 4
}

/// <summary>
/// Scope of media accessible through a share link.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ShareScopeType
{
    /// <summary>
    /// A single playable item (Movie, Episode, or Video).
    /// </summary>
    SingleItem = 0,

    /// <summary>
    /// All episodes belonging to a single Season.
    /// </summary>
    Season = 1,

    /// <summary>
    /// All episodes belonging to a Series.
    /// </summary>
    Series = 2
}

/// <summary>
/// Result codes when attempting to claim or validate a single-session share.
/// </summary>
public enum ShareAccessResultCode
{
    Success = 0,
    PluginDisabled = 1,
    NotFound = 2,
    Expired = 3,
    Revoked = 4,
    Ended = 5,
    AlreadyClaimed = 6,
    PinRequired = 7,
    InvalidPin = 8,
    SessionRequired = 9,
    InvalidSession = 10,
    ItemOutOfScope = 11
}

/// <summary>
/// Represents a single-session share record.
/// </summary>
public class ShareSession
{
    public Guid Id { get; set; }

    public string Token { get; set; } = string.Empty;

    public Guid ItemId { get; set; }

    public string ItemName { get; set; } = string.Empty;

    public string ItemType { get; set; } = string.Empty;

    public ShareScopeType ScopeType { get; set; }

    /// <summary>
    /// Gets or sets the exact set of playable item IDs permitted within this share.
    /// </summary>
    public HashSet<Guid> AllowedItemIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the set of container/artwork item IDs permitted for artwork requests
    /// (for example, the parent Series/Season poster in addition to playable items).
    /// </summary>
    public HashSet<Guid> AllowedArtworkItemIds { get; set; } = [];

    public Guid CreatedByUserId { get; set; }

    public string CreatedByUserName { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public int IdleTimeoutMinutes { get; set; } = 45;

    public bool AllowDownload { get; set; }

    public string? PinSalt { get; set; }

    public string? PinHash { get; set; }

    [JsonIgnore]
    public bool HasPin => !string.IsNullOrEmpty(PinHash);

    public DateTimeOffset? ClaimedAtUtc { get; set; }

    public DateTimeOffset? LastActivityAtUtc { get; set; }

    public string? SessionSecretHash { get; set; }

    public string? ViewerUserAgent { get; set; }

    public string? ViewerRemoteIp { get; set; }

    public bool IsRevoked { get; set; }

    public bool IsEnded { get; set; }

    public DateTimeOffset? EndedAtUtc { get; set; }

    /// <summary>
    /// Computes the current effective status of the share at the given UTC timestamp.
    /// </summary>
    public ShareStatus GetEffectiveStatus(DateTimeOffset utcNow)
    {
        if (IsRevoked)
        {
            return ShareStatus.Revoked;
        }

        if (IsEnded)
        {
            return ShareStatus.Ended;
        }

        if (utcNow >= ExpiresAtUtc)
        {
            return ShareStatus.Expired;
        }

        if (ClaimedAtUtc.HasValue)
        {
            var lastTouch = LastActivityAtUtc ?? ClaimedAtUtc.Value;
            if (IdleTimeoutMinutes > 0 && utcNow >= lastTouch.AddMinutes(IdleTimeoutMinutes))
            {
                return ShareStatus.Expired;
            }

            return ShareStatus.Active;
        }

        return ShareStatus.Waiting;
    }

    /// <summary>
    /// Computes the effective expiration timestamp, taking idle timeout into account when claimed.
    /// </summary>
    public DateTimeOffset GetEffectiveExpirationUtc()
    {
        if (ClaimedAtUtc.HasValue && IdleTimeoutMinutes > 0)
        {
            var idleDeadline = (LastActivityAtUtc ?? ClaimedAtUtc.Value).AddMinutes(IdleTimeoutMinutes);
            return idleDeadline < ExpiresAtUtc ? idleDeadline : ExpiresAtUtc;
        }

        return ExpiresAtUtc;
    }
}
