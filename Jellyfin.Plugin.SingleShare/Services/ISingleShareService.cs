using Jellyfin.Plugin.SingleShare.Models;

namespace Jellyfin.Plugin.SingleShare.Services;

/// <summary>
/// Parameters for creating a new single-session share.
/// </summary>
public sealed class CreateShareParameters
{
    public required Guid ItemId { get; init; }

    public required string ItemName { get; init; }

    public required string ItemType { get; init; }

    public required ShareScopeType ScopeType { get; init; }

    public required IReadOnlyCollection<Guid> AllowedItemIds { get; init; }

    public required IReadOnlyCollection<Guid> AllowedArtworkItemIds { get; init; }

    public required Guid CreatedByUserId { get; init; }

    public required string CreatedByUserName { get; init; }

    public int ExpirationHours { get; init; }

    public int IdleTimeoutMinutes { get; init; }

    public string? Pin { get; init; }

    public bool AllowDownload { get; init; }

    public int MaxActiveSharesForUser { get; init; }
}

/// <summary>
/// Outcome of claiming a single-session share.
/// </summary>
public sealed record ClaimSessionResult(
    ShareAccessResultCode Code,
    ShareSession? Share = null,
    string? NewSessionSecret = null,
    string? ErrorMessage = null)
{
    public bool IsSuccess => Code == ShareAccessResultCode.Success;
}

/// <summary>
/// Outcome of validating an active guest session.
/// </summary>
public sealed record ValidateSessionResult(
    ShareAccessResultCode Code,
    ShareSession? Share = null,
    string? ErrorMessage = null)
{
    public bool IsSuccess => Code == ShareAccessResultCode.Success;
}

/// <summary>
/// Manages creation, single-session claiming, validation, revocation, and cleanup of share links.
/// </summary>
public interface ISingleShareService
{
    ShareSession CreateShare(CreateShareParameters parameters);

    ShareSession? GetShareByToken(string token);

    ShareSession? GetShareById(Guid shareId);

    IReadOnlyList<ShareSession> ListShares(Guid? createdByUserId = null);

    ClaimSessionResult ClaimSession(
        string token,
        string? existingSessionSecret,
        string? pin,
        string? remoteIp,
        string? userAgent);

    ValidateSessionResult ValidateActiveSession(
        string token,
        string? sessionSecret,
        Guid? requestedPlayableItemId = null,
        Guid? requestedArtworkItemId = null,
        bool touchActivity = true);

    bool EndSession(string token, string? sessionSecret);

    bool RevokeShare(Guid shareId, Guid requestingUserId, bool isAdmin);

    int PurgeStaleShares(TimeSpan retentionAfterTermination);
}
