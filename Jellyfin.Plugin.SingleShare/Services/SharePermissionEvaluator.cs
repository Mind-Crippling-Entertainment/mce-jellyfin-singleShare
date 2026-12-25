namespace Jellyfin.Plugin.SingleShare.Services;

/// <summary>
/// Evaluates and updates per-user single-session share permissions based on plugin configuration
/// and explicit per-user allow/deny overrides.
/// </summary>
public static class SharePermissionEvaluator
{
    public static bool CanUserCreateShares(
        Guid userId,
        bool isAdministrator,
        bool pluginEnabled,
        bool allowAllNonAdminUsers,
        IEnumerable<string>? allowedUserIds,
        IEnumerable<string>? deniedUserIds = null)
    {
        if (!pluginEnabled)
        {
            return false;
        }

        if (isAdministrator)
        {
            return true;
        }

        if (ContainsUserId(deniedUserIds, userId))
        {
            return false;
        }

        if (allowAllNonAdminUsers)
        {
            return true;
        }

        return ContainsUserId(allowedUserIds, userId);
    }

    /// <summary>
    /// Applies a per-user grant or revoke decision to the <paramref name="allowedUserIds"/> and
    /// <paramref name="deniedUserIds"/> lists cleanly across any GUID string format.
    /// </summary>
    public static void SetUserSharePermission(
        Guid userId,
        bool canCreateShares,
        bool allowAllNonAdminUsers,
        List<string> allowedUserIds,
        List<string> deniedUserIds)
    {
        ArgumentNullException.ThrowIfNull(allowedUserIds);
        ArgumentNullException.ThrowIfNull(deniedUserIds);

        RemoveUserId(allowedUserIds, userId);
        RemoveUserId(deniedUserIds, userId);

        var formattedId = userId.ToString("D");

        if (canCreateShares)
        {
            allowedUserIds.Add(formattedId);
        }
        else if (allowAllNonAdminUsers)
        {
            deniedUserIds.Add(formattedId);
        }
    }

    private static bool ContainsUserId(IEnumerable<string>? userIds, Guid targetUserId)
    {
        if (userIds is null)
        {
            return false;
        }

        foreach (var rawId in userIds)
        {
            if (Guid.TryParse(rawId, out var parsed) && parsed == targetUserId)
            {
                return true;
            }
        }

        return false;
    }

    private static void RemoveUserId(List<string> userIds, Guid targetUserId)
    {
        userIds.RemoveAll(rawId => Guid.TryParse(rawId, out var parsed) && parsed == targetUserId);
    }
}
