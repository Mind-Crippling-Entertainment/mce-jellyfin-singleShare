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

    public SingleShareManagementController(
        ISingleShareService shareService,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ISessionManager sessionManager)
    {
        _shareService = shareService;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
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
    public ActionResult<IReadOnlyList<ShareSummaryDto>> ListShares()
    {
        var user = GetCurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var isAdmin = IsAdministrator(user);
        var shares = _shareService.ListShares(isAdmin ? null : user.Id);
        var now = DateTimeOffset.UtcNow;
        var baseUrl = ResolvePublicBaseUrl();

        var dtos = shares.Select(s => ToSummaryDto(s, baseUrl, now)).ToList();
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
    public ActionResult<ShareSummaryDto> CreateShare([FromBody] CreateShareRequest request)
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
        if (!isAdmin && !config.AllowNonAdminUsers)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only administrators are allowed to create share links on this server." });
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

            var dto = ToSummaryDto(share, ResolvePublicBaseUrl(), DateTimeOffset.UtcNow);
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

    private static PluginConfiguration GetConfiguration()
    {
        return Plugin.Instance?.Configuration ?? new PluginConfiguration();
    }

    private string ResolvePublicBaseUrl()
    {
        var configured = GetConfiguration().PublicBaseUrl?.Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        var scheme = Request.Scheme;
        var host = Request.Host.Value;
        var pathBase = Request.PathBase.Value?.TrimEnd('/') ?? string.Empty;
        return $"{scheme}://{host}{pathBase}";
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

    private static ShareSummaryDto ToSummaryDto(ShareSession share, string baseUrl, DateTimeOffset now) => new()
    {
        Id = share.Id,
        ShareUrl = $"{baseUrl}/SingleShare/Watch/{share.Token}",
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
