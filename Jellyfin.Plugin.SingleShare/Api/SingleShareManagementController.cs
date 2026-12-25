using System.Net.Mime;
using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SingleShare.Configuration;
using Jellyfin.Plugin.SingleShare.Models;
using Jellyfin.Plugin.SingleShare.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SingleShare.Api;

/// <summary>
/// Authenticated management API for creating, listing, and revoking single-session shares.
/// </summary>
[ApiController]
[Authorize]
[Route("SingleShare/Api")]
[Produces(MediaTypeNames.Application.Json)]
public class SingleShareManagementController : ControllerBase
{
    private readonly ISingleShareService _shareService;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly IPublicUrlResolver _publicUrlResolver;

    public SingleShareManagementController(
        ISingleShareService shareService,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ISessionManager sessionManager,
        IPublicUrlResolver publicUrlResolver)
    {
        _shareService = shareService;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
        _publicUrlResolver = publicUrlResolver;
    }

    /// <summary>
    /// Returns the current user's share permissions and UI integration flags.
    /// </summary>
    [HttpGet("Permissions")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<SharePermissionsDto> GetPermissions()
    {
        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var config = GetConfiguration();
        var isAdmin = IsAdministrator(user);
        var canCreate = CanUserCreateShares(user, isAdmin, config);
        var maxHours = Math.Clamp(config.MaxExpirationHours, 1, 720);
        var defaultHours = Math.Clamp(config.DefaultExpirationHours, 1, maxHours);
        var idleMinutes = Math.Clamp(config.IdleTimeoutMinutes, 5, 1440);

        return Ok(new SharePermissionsDto
        {
            Enabled = config.Enabled,
            CanCreateShares = canCreate,
            IsAdministrator = isAdmin,
            EnableBrowseShareButtons = canCreate && config.EnableBrowseShareButtons,
            EnablePlayerShareButton = canCreate && config.EnablePlayerShareButton,
            AllowDownloads = config.AllowDownloads,
            DefaultExpirationHours = defaultHours,
            MaxExpirationHours = maxHours,
            IdleTimeoutMinutes = idleMinutes
        });
    }

    /// <summary>
    /// Gets a specific user's Single Session Share permission (administrators only).
    /// Used by the checkbox injected into Jellyfin's Admin Dashboard User Editor.
    /// </summary>
    [HttpGet("Users/{userId:guid}/Permission")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserSharePermissionDto> GetUserPermission(Guid userId)
    {
        var currentUser = GetCurrentUser();
        if (currentUser is null)
        {
            return Unauthorized();
        }

        if (!IsAdministrator(currentUser))
        {
            return Forbid();
        }

        var targetUser = _userManager.GetUserById(userId);
        if (targetUser is null)
        {
            return NotFound(new { error = "User not found." });
        }

        var config = GetConfiguration();
        var targetIsAdmin = IsAdministrator(targetUser);

        return Ok(new UserSharePermissionDto
        {
            UserId = targetUser.Id,
            UserName = targetUser.Username,
            IsAdministrator = targetIsAdmin,
            CanCreateShares = CanUserCreateShares(targetUser, targetIsAdmin, config),
            AllowAllNonAdminUsersByDefault = config.AllowNonAdminUsers,
            PluginEnabled = config.Enabled
        });
    }

    /// <summary>
    /// Grants or revokes Single Session Share permission for a specific existing user (administrators only).
    /// </summary>
    [HttpPut("Users/{userId:guid}/Permission")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<UserSharePermissionDto> UpdateUserPermission(
        Guid userId,
        [FromBody] UpdateUserSharePermissionRequest request)
    {
        var currentUser = GetCurrentUser();
        if (currentUser is null)
        {
            return Unauthorized();
        }

        if (!IsAdministrator(currentUser))
        {
            return Forbid();
        }

        var targetUser = _userManager.GetUserById(userId);
        if (targetUser is null)
        {
            return NotFound(new { error = "User not found." });
        }

        var plugin = Plugin.Instance;
        var config = plugin?.Configuration ?? new PluginConfiguration();
        var targetIsAdmin = IsAdministrator(targetUser);

        if (!targetIsAdmin)
        {
            config.AllowedUserIds ??= [];
            config.DeniedUserIds ??= [];

            SharePermissionEvaluator.SetUserSharePermission(
                targetUser.Id,
                request.CanCreateShares,
                config.AllowNonAdminUsers,
                config.AllowedUserIds,
                config.DeniedUserIds);

            plugin?.SaveConfiguration();
        }

        return Ok(new UserSharePermissionDto
        {
            UserId = targetUser.Id,
            UserName = targetUser.Username,
            IsAdministrator = targetIsAdmin,
            CanCreateShares = CanUserCreateShares(targetUser, targetIsAdmin, config),
            AllowAllNonAdminUsersByDefault = config.AllowNonAdminUsers,
            PluginEnabled = config.Enabled
        });
    }

    /// <summary>
    /// Returns the resolved public share base URL and remote access status for the management UI.
    /// </summary>
    [HttpGet("ServerInfo")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<ShareServerInfoDto>> GetServerInfo(CancellationToken cancellationToken)
    {
        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var config = GetConfiguration();
        var resolved = await _publicUrlResolver.ResolvePublicBaseUrlAsync(Request, cancellationToken).ConfigureAwait(false);
        return Ok(new ShareServerInfoDto
        {
            ResolvedBaseUrl = resolved.BaseUrl,
            UrlSource = resolved.Source.ToString(),
            IsLocalAddress = resolved.IsLocalAddress,
            RemoteAccessEnabled = _publicUrlResolver.IsRemoteAccessEnabled(),
            HasConfiguredPublicBaseUrl = !string.IsNullOrWhiteSpace(config.PublicBaseUrl),
            AutoDetectPublicIp = config.AutoDetectPublicIp
        });
    }

    /// <summary>
    /// Returns what the current user is actively watching so they can share it in one click.
    /// </summary>
    [HttpGet("NowPlaying")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<IReadOnlyList<ShareableItemDto>> GetNowPlaying()
    {
        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var results = new List<ShareableItemDto>();
        var seenIds = new HashSet<Guid>();

        foreach (var session in _sessionManager.Sessions)
        {
            if (session.UserId != user.Id || session.FullNowPlayingItem is null)
            {
                continue;
            }

            var item = session.FullNowPlayingItem;
            if (seenIds.Add(item.Id))
            {
                results.Add(ToShareableItemDto(item, session.DeviceName, session.Client));
            }

            // If watching an episode, also offer the parent series as a quick-share option.
            if (item is Episode episode && episode.SeriesId != Guid.Empty && seenIds.Add(episode.SeriesId))
            {
                var series = _libraryManager.GetItemById(episode.SeriesId);
                if (series is not null && series.IsVisible(user))
                {
                    results.Add(ToShareableItemDto(series, session.DeviceName, session.Client));
                }
            }
        }

        return Ok(results);
    }

    /// <summary>
    /// Searches movies, series, seasons, and episodes accessible to the current user.
    /// </summary>
    [HttpGet("Items/Search")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<IReadOnlyList<ShareableItemDto>> SearchItems([FromQuery] string? query)
    {
        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
        {
            return Ok(Array.Empty<ShareableItemDto>());
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            SearchTerm = query.Trim(),
            IncludeItemTypes =
            [
                BaseItemKind.Movie,
                BaseItemKind.Series,
                BaseItemKind.Season,
                BaseItemKind.Episode
            ],
            Recursive = true,
            Limit = 25
        });

        var dtos = items.Select(item => ToShareableItemDto(item, null, null)).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Lists shares visible to the current user (administrators see all shares; standard users see their own).
    /// </summary>
    [HttpGet("Shares")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<IReadOnlyList<ShareSummaryDto>>> ListShares(CancellationToken cancellationToken)
    {
        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var isAdmin = IsAdministrator(user);
        var shares = _shareService.ListShares(isAdmin ? null : user.Id);
        var now = DateTimeOffset.UtcNow;
        var resolvedUrl = await _publicUrlResolver.ResolvePublicBaseUrlAsync(Request, cancellationToken).ConfigureAwait(false);

        var dtos = shares.Select(s => ToSummaryDto(s, resolvedUrl, now)).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Creates a new single-session share link for a movie, episode, season, or series.
    /// </summary>
    [HttpPost("Shares")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ShareSummaryDto>> CreateShare(
        [FromBody] CreateShareRequest request,
        CancellationToken cancellationToken)
    {
        var config = GetConfiguration();
        if (!config.Enabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Single Session Share is currently disabled by the server administrator." });
        }

        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var isAdmin = IsAdministrator(user);
        if (!CanUserCreateShares(user, isAdmin, config))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Your account does not have permission to create share links on this server." });
        }

        if (request.ItemId == Guid.Empty)
        {
            return BadRequest(new { error = "A valid ItemId is required." });
        }

        var item = _libraryManager.GetItemById(request.ItemId);
        if (item is null || !item.IsVisible(user))
        {
            return NotFound(new { error = "Media item not found or not accessible to your account." });
        }

        var (scopeType, playableIds, artworkIds, itemTypeLabel) = ResolveShareScope(item, user);
        if (playableIds.Count == 0)
        {
            return BadRequest(new { error = "The selected item does not contain any playable video files." });
        }

        var maxHours = Math.Clamp(config.MaxExpirationHours, 1, 720);
        var defaultHours = Math.Clamp(config.DefaultExpirationHours, 1, maxHours);
        var requestedHours = request.ExpirationHours ?? defaultHours;
        var clampedHours = Math.Clamp(requestedHours, 1, maxHours);

        var idleMinutes = request.IdleTimeoutMinutes ?? config.IdleTimeoutMinutes;
        idleMinutes = Math.Clamp(idleMinutes, 5, 1440);

        var allowDownload = config.AllowDownloads && request.AllowDownload;

        try
        {
            var share = _shareService.CreateShare(new CreateShareParameters
            {
                ItemId = item.Id,
                ItemName = BuildDisplayName(item),
                ItemType = itemTypeLabel,
                ScopeType = scopeType,
                AllowedItemIds = playableIds,
                AllowedArtworkItemIds = artworkIds,
                CreatedByUserId = user.Id,
                CreatedByUserName = user.Username,
                ExpirationHours = clampedHours,
                IdleTimeoutMinutes = idleMinutes,
                Pin = request.Pin,
                AllowDownload = allowDownload,
                MaxActiveSharesForUser = isAdmin ? 0 : config.MaxActiveSharesPerUser
            });

            var resolvedUrl = await _publicUrlResolver.ResolvePublicBaseUrlAsync(Request, cancellationToken).ConfigureAwait(false);
            var dto = ToSummaryDto(share, resolvedUrl, DateTimeOffset.UtcNow);
            return Created(dto.ShareUrl, dto);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Immediately revokes an existing share, terminating any active guest session.
    /// </summary>
    [HttpDelete("Shares/{shareId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult RevokeShare(Guid shareId)
    {
        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var revoked = _shareService.RevokeShare(shareId, user.Id, IsAdministrator(user));
        return revoked ? NoContent() : NotFound();
    }

    private (ShareScopeType Scope, List<Guid> PlayableIds, List<Guid> ArtworkIds, string ItemTypeLabel) ResolveShareScope(
        BaseItem item,
        User user)
    {
        var playableIds = new List<Guid>();
        var artworkIds = new List<Guid> { item.Id };

        if (item is Series series)
        {
            var episodes = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                AncestorIds = [series.Id],
                IncludeItemTypes = [BaseItemKind.Episode],
                Recursive = true
            });

            foreach (var ep in episodes.OfType<Episode>())
            {
                if (!string.IsNullOrEmpty(ep.Path) && System.IO.File.Exists(ep.Path))
                {
                    playableIds.Add(ep.Id);
                    artworkIds.Add(ep.Id);
                    if (ep.SeasonId != Guid.Empty)
                    {
                        artworkIds.Add(ep.SeasonId);
                    }
                }
            }

            return (ShareScopeType.Series, playableIds, artworkIds, "Series");
        }

        if (item is Season season)
        {
            if (season.SeriesId != Guid.Empty)
            {
                artworkIds.Add(season.SeriesId);
            }

            var episodes = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                AncestorIds = [season.Id],
                IncludeItemTypes = [BaseItemKind.Episode],
                Recursive = true
            });

            foreach (var ep in episodes.OfType<Episode>())
            {
                if (!string.IsNullOrEmpty(ep.Path) && System.IO.File.Exists(ep.Path))
                {
                    playableIds.Add(ep.Id);
                    artworkIds.Add(ep.Id);
                }
            }

            return (ShareScopeType.Season, playableIds, artworkIds, "Season");
        }

        if (item is Episode singleEpisode)
        {
            if (singleEpisode.SeriesId != Guid.Empty)
            {
                artworkIds.Add(singleEpisode.SeriesId);
            }

            if (singleEpisode.SeasonId != Guid.Empty)
            {
                artworkIds.Add(singleEpisode.SeasonId);
            }

            if (!string.IsNullOrEmpty(singleEpisode.Path) && System.IO.File.Exists(singleEpisode.Path))
            {
                playableIds.Add(singleEpisode.Id);
            }

            return (ShareScopeType.SingleItem, playableIds, artworkIds, "Episode");
        }

        if (item is Video video)
        {
            if (!string.IsNullOrEmpty(video.Path) && System.IO.File.Exists(video.Path))
            {
                playableIds.Add(video.Id);
            }

            var label = item is Movie ? "Movie" : "Video";
            return (ShareScopeType.SingleItem, playableIds, artworkIds, label);
        }

        return (ShareScopeType.SingleItem, playableIds, artworkIds, item.GetBaseItemKind().ToString());
    }

    private User? GetCurrentUser()
    {
        var userIdClaim = User.FindFirstValue("Jellyfin-UserId")
            ?? User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        if (!Guid.TryParse(userIdClaim, out var userId) || userId == Guid.Empty)
        {
            return null;
        }

        return _userManager.GetUserById(userId);
    }

    private static bool IsAdministrator(User user)
    {
        return user.Permissions.Any(p => p.Kind == PermissionKind.IsAdministrator && p.Value);
    }

    internal static bool CanUserCreateShares(User user, bool isAdmin, PluginConfiguration config)
    {
        return SharePermissionEvaluator.CanUserCreateShares(
            user.Id,
            isAdmin,
            config.Enabled,
            config.AllowNonAdminUsers,
            config.AllowedUserIds,
            config.DeniedUserIds);
    }

    private static PluginConfiguration GetConfiguration()
    {
        return Plugin.Instance?.Configuration ?? new PluginConfiguration();
    }

    private static string BuildDisplayName(BaseItem item)
    {
        if (item is Episode ep && !string.IsNullOrWhiteSpace(ep.SeriesName))
        {
            var code = ep.ParentIndexNumber.HasValue && ep.IndexNumber.HasValue
                ? $"S{ep.ParentIndexNumber.Value:D2}E{ep.IndexNumber.Value:D2} - "
                : string.Empty;
            return $"{ep.SeriesName}: {code}{ep.Name}";
        }

        if (item is Season season && !string.IsNullOrWhiteSpace(season.SeriesName))
        {
            return $"{season.SeriesName} - {season.Name}";
        }

        return item.Name;
    }

    private static ShareableItemDto ToShareableItemDto(BaseItem item, string? deviceName, string? clientName)
    {
        var dto = new ShareableItemDto
        {
            Id = item.Id,
            Name = item.Name,
            Type = item.GetBaseItemKind().ToString(),
            ProductionYear = item.ProductionYear,
            DeviceName = deviceName,
            ClientName = clientName
        };

        if (item is Episode ep)
        {
            dto.SeriesName = ep.SeriesName;
            dto.SeasonNumber = ep.ParentIndexNumber;
            dto.EpisodeNumber = ep.IndexNumber;
        }
        else if (item is Season season)
        {
            dto.SeriesName = season.SeriesName;
            dto.SeasonNumber = season.IndexNumber;
        }

        return dto;
    }

    private static ShareSummaryDto ToSummaryDto(ShareSession share, ResolvedShareBaseUrl resolvedUrl, DateTimeOffset now) => new()
    {
        Id = share.Id,
        ShareUrl = $"{resolvedUrl.BaseUrl}/SingleShare/Watch/{share.Token}",
        LocalShareUrl = string.IsNullOrEmpty(resolvedUrl.LocalFallbackUrl)
            ? null
            : $"{resolvedUrl.LocalFallbackUrl}/SingleShare/Watch/{share.Token}",
        IsLocalAddress = resolvedUrl.IsLocalAddress,
        PublicUrlSource = resolvedUrl.Source.ToString(),
        ItemId = share.ItemId,
        ItemName = share.ItemName,
        ItemType = share.ItemType,
        ScopeType = share.ScopeType,
        PlayableItemCount = share.AllowedItemIds.Count,
        Status = share.GetEffectiveStatus(now),
        CreatedByUserName = share.CreatedByUserName,
        CreatedAtUtc = share.CreatedAtUtc,
        ExpiresAtUtc = share.ExpiresAtUtc,
        EffectiveExpiresAtUtc = share.GetEffectiveExpirationUtc(),
        IdleTimeoutMinutes = share.IdleTimeoutMinutes,
        HasPin = share.HasPin,
        AllowDownload = share.AllowDownload,
        ClaimedAtUtc = share.ClaimedAtUtc,
        LastActivityAtUtc = share.LastActivityAtUtc,
        ViewerRemoteIp = share.ViewerRemoteIp,
        ViewerUserAgent = share.ViewerUserAgent
    };
}
