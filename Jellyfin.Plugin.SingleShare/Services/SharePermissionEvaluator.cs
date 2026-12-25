namespace Jellyfin.Plugin.SingleShare.Services;

/// <summary>
/// Evaluates whether a Jellyfin user is permitted to create single-session shares
/// based on plugin configuration and per-user allowlist settings.
/// </summary>
public static class SharePermissionEvaluator
{
    public static bool CanUserCreateShares(
        Guid userId,
        bool isAdministrator,
        bool pluginEnabled,
        bool allowAllNonAdminUsers,
        IEnumerable<string>? allowedUserIds)
    {
        if (!pluginEnabled)
        {
            return false;
        }

        if (isAdministrator || allowAllNonAdminUsers)
        {
            return true;
        }

        if (allowedUserIds is null)
        {
            return false;
        }

        foreach (var rawId in allowedUserIds)
        {
            if (Guid.TryParse(rawId, out var parsed) && parsed == userId)
            {
                return true;
            }
        }

        return false;
    }
}
