using System.Net.Mime;
using System.Reflection;
using System.Text;
using Jellyfin.Plugin.SingleShare.Configuration;
using Jellyfin.Plugin.SingleShare.Models;
using Jellyfin.Plugin.SingleShare.Services;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SingleShare.Api;

/// <summary>
/// Anonymous, token-and-session-cookie-guarded endpoints powering the single-session guest player.
/// No Jellyfin user account or Jellyfin API token is ever created or exposed.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("SingleShare")]
public class SingleShareGuestController : ControllerBase
{
    private static readonly Lazy<string> PlayerHtml = new(() => LoadEmbeddedResource("Web.player.html"));
    private static readonly Lazy<string> ClientScriptJs = new(() => LoadEmbeddedResource("Web.client.js"));

    private readonly ISingleShareService _shareService;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<SingleShareGuestController> _logger;

    public SingleShareGuestController(
        ISingleShareService shareService,
        ILibraryManager libraryManager,
        ILogger<SingleShareGuestController> logger)
    {
        _shareService = shareService;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Serves the Jellyfin Web client enhancement script that adds Share buttons to browse lists,
    /// item context menus, detail pages, and the video player OSD for authorized users.
    /// </summary>
    [HttpGet("Web/client.js")]
    [Produces("application/javascript")]
    public IActionResult ClientScript()
    {
        Response.Headers.CacheControl = "public, max-age=3600";
        return Content(ClientScriptJs.Value, "application/javascript; charset=utf-8");
    }

    /// <summary>
    /// Serves the standalone HTML5 single-session guest player page.
    /// </summary>
    [HttpGet("Watch/{token}")]
    [Produces(MediaTypeNames.Text.Html)]
    public IActionResult WatchPage(string token)
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Content(PlayerHtml.Value, "text/html; charset=utf-8");
    }

    /// <summary>
    /// Claims the exclusive single session for the first viewer (or re-validates the existing viewer's cookie).
    /// </summary>
    [HttpPost("Guest/{token}/Claim")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<GuestSharePayloadDto> Claim(string token, [FromBody] ClaimShareRequest? request)
    {
        if (!IsPluginEnabled())
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = ShareAccessResultCode.PluginDisabled.ToString(), error = "Sharing is currently disabled on this server." });
        }

        var existingShare = _shareService.GetShareByToken(token);
        var existingSecret = existingShare is not null
            ? Request.Cookies[GetCookieName(existingShare.Id)]
            : null;

        var remoteIp = HttpContext.GetNormalizedRemoteIP()?.ToString()
            ?? HttpContext.Connection.RemoteIpAddress?.ToString();
        var userAgent = Request.Headers.UserAgent.ToString();

        var result = _shareService.ClaimSession(
            token,
            existingSecret,
            request?.Pin,
            remoteIp,
            userAgent);

        if (!result.IsSuccess || result.Share is null)
        {
            return MapAccessFailure(result.Code, result.ErrorMessage);
        }

        var share = result.Share;
        var pathBase = GetEffectivePathBase();
        var cookiePath = GetCookiePath(pathBase);
        if (!string.IsNullOrEmpty(result.NewSessionSecret))
        {
            Response.Cookies.Append(
                GetCookieName(share.Id),
                result.NewSessionSecret,
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = IsHttpsRequest(),
                    SameSite = SameSiteMode.Lax,
                    IsEssential = true,
                    Path = cookiePath,
                    Expires = share.ExpiresAtUtc
                });
        }

        var payload = BuildGuestPayload(share, token, pathBase);
        return Ok(payload);
    }

    /// <summary>
    /// Heartbeat endpoint that keeps the active session alive and reports remaining time.
    /// </summary>
    [HttpGet("Guest/{token}/Status")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<GuestSessionStatusDto> Status(string token)
    {
        if (!IsPluginEnabled())
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = ShareAccessResultCode.PluginDisabled.ToString(), error = "Sharing is disabled." });
        }

        var shareLookup = _shareService.GetShareByToken(token);
        var cookieSecret = shareLookup is not null ? Request.Cookies[GetCookieName(shareLookup.Id)] : null;

        var validation = _shareService.ValidateActiveSession(token, cookieSecret, touchActivity: true);
        if (!validation.IsSuccess || validation.Share is null)
        {
            return MapAccessFailure(validation.Code, validation.ErrorMessage);
        }

        var now = DateTimeOffset.UtcNow;
        var effectiveExpiry = validation.Share.GetEffectiveExpirationUtc();
        var remaining = Math.Max(0, (int)(effectiveExpiry - now).TotalSeconds);

        return Ok(new GuestSessionStatusDto
        {
            Active = true,
            Status = validation.Share.GetEffectiveStatus(now),
            EffectiveExpiresAtUtc = effectiveExpiry,
            RemainingSeconds = remaining
        });
    }

    /// <summary>
    /// Explicitly ends the viewer's single session and permanently invalidates the share link.
    /// </summary>
    [HttpPost("Guest/{token}/End")]
    public IActionResult EndSession(string token)
    {
        var shareLookup = _shareService.GetShareByToken(token);
        if (shareLookup is null)
        {
            return NotFound();
        }

        var cookieName = GetCookieName(shareLookup.Id);
        var cookieSecret = Request.Cookies[cookieName];

        if (!_shareService.EndSession(token, cookieSecret))
        {
            return Unauthorized();
        }

        Response.Cookies.Delete(cookieName, new CookieOptions { Path = GetCookiePath(GetEffectivePathBase()) });
        return NoContent();
    }

    /// <summary>
    /// Streams a video item strictly within the active single session's allowed scope, with HTTP Range support.
    /// </summary>
    [HttpGet("Guest/{token}/Stream/{itemId:guid}")]
    [HttpHead("Guest/{token}/Stream/{itemId:guid}")]
    public IActionResult StreamItem(string token, Guid itemId, [FromQuery] bool download = false)
    {
        if (!IsPluginEnabled())
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var shareLookup = _shareService.GetShareByToken(token);
        var cookieSecret = shareLookup is not null ? Request.Cookies[GetCookieName(shareLookup.Id)] : null;

        var validation = _shareService.ValidateActiveSession(
            token,
            cookieSecret,
            requestedPlayableItemId: itemId,
            touchActivity: true);

        if (!validation.IsSuccess || validation.Share is null)
        {
            _logger.LogWarning(
                "Guest stream denied for item {ItemId}: {Code} (cookiePresent={HasCookie}, isHttps={IsHttps})",
                itemId,
                validation.Code,
                !string.IsNullOrEmpty(cookieSecret),
                IsHttpsRequest());
            return MapAccessFailure(validation.Code, validation.ErrorMessage);
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null || string.IsNullOrEmpty(item.Path) || !System.IO.File.Exists(item.Path))
        {
            _logger.LogWarning("Guest stream file missing for item {ItemId} (path={Path})", itemId, item?.Path);
            return NotFound();
        }

        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        var contentType = GetVideoContentType(item.Path);
        var allowDownload = download && validation.Share.AllowDownload && GetConfiguration().AllowDownloads;

        if (allowDownload)
        {
            var fileName = Path.GetFileName(item.Path);
            return PhysicalFile(item.Path, contentType, fileName, enableRangeProcessing: true);
        }

        return PhysicalFile(item.Path, contentType, enableRangeProcessing: true);
    }

    /// <summary>
    /// Serves item artwork strictly within the active single session's allowed artwork scope.
    /// </summary>
    [HttpGet("Guest/{token}/Artwork/{itemId:guid}/{imageType}")]
    public IActionResult GetArtwork(string token, Guid itemId, string imageType)
    {
        if (!IsPluginEnabled())
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var shareLookup = _shareService.GetShareByToken(token);
        var cookieSecret = shareLookup is not null ? Request.Cookies[GetCookieName(shareLookup.Id)] : null;

        var validation = _shareService.ValidateActiveSession(
            token,
            cookieSecret,
            requestedArtworkItemId: itemId,
            touchActivity: false);

        if (!validation.IsSuccess)
        {
            return MapAccessFailure(validation.Code, validation.ErrorMessage);
        }

        if (!Enum.TryParse<ImageType>(imageType, ignoreCase: true, out var parsedType) ||
            parsedType is not (ImageType.Primary or ImageType.Backdrop or ImageType.Thumb))
        {
            return BadRequest();
        }

        var item = _libraryManager.GetItemById(itemId);
        var imageInfo = item?.GetImageInfo(parsedType, 0);
        if (imageInfo is null || string.IsNullOrEmpty(imageInfo.Path) || !System.IO.File.Exists(imageInfo.Path))
        {
            return NotFound();
        }

        var contentType = GetImageContentType(imageInfo.Path);
        Response.Headers.CacheControl = "private, max-age=300";
        return PhysicalFile(imageInfo.Path, contentType);
    }

    /// <summary>
    /// Serves an external text subtitle track (converted to WebVTT if SRT) for a shared item.
    /// </summary>
    [HttpGet("Guest/{token}/Subtitles/{itemId:guid}/{streamIndex:int}")]
    public async Task<IActionResult> GetSubtitles(string token, Guid itemId, int streamIndex, CancellationToken cancellationToken)
    {
        if (!IsPluginEnabled())
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var shareLookup = _shareService.GetShareByToken(token);
        var cookieSecret = shareLookup is not null ? Request.Cookies[GetCookieName(shareLookup.Id)] : null;

        var validation = _shareService.ValidateActiveSession(
            token,
            cookieSecret,
            requestedPlayableItemId: itemId,
            touchActivity: false);

        if (!validation.IsSuccess)
        {
            return MapAccessFailure(validation.Code, validation.ErrorMessage);
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return NotFound();
        }

        var subtitleStream = item.GetMediaStreams()
            .FirstOrDefault(s =>
                s.Type == MediaStreamType.Subtitle &&
                s.Index == streamIndex &&
                s.IsExternal &&
                !string.IsNullOrEmpty(s.Path) &&
                System.IO.File.Exists(s.Path));

        if (subtitleStream is null)
        {
            return NotFound();
        }

        var ext = Path.GetExtension(subtitleStream.Path).ToLowerInvariant();
        if (ext is not (".vtt" or ".srt"))
        {
            return NotFound();
        }

        var rawText = await System.IO.File.ReadAllTextAsync(subtitleStream.Path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var vttText = ext == ".srt" ? SubtitleConverter.ConvertSrtToVtt(rawText) : rawText;

        Response.Headers.CacheControl = "private, no-store";
        return Content(vttText, "text/vtt; charset=utf-8");
    }

    private GuestSharePayloadDto BuildGuestPayload(ShareSession share, string token, string pathBase)
    {
        var rootItem = _libraryManager.GetItemById(share.ItemId);
        var encodedToken = Uri.EscapeDataString(token);
        var allowDownload = share.AllowDownload && GetConfiguration().AllowDownloads;

        var playableItems = new List<BaseItem>();
        foreach (var id in share.AllowedItemIds)
        {
            var item = _libraryManager.GetItemById(id);
            if (item is not null && !string.IsNullOrEmpty(item.Path) && System.IO.File.Exists(item.Path))
            {
                playableItems.Add(item);
            }
        }

        // Order episodes naturally by Season -> Episode -> Name.
        var ordered = playableItems
            .OrderBy(i => i is Episode ep ? ep.ParentIndexNumber ?? 0 : 0)
            .ThenBy(i => i is Episode ep ? ep.IndexNumber ?? 0 : 0)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var itemDtos = ordered.Select(item =>
        {
            var ep = item as Episode;
            var subtitles = item.GetMediaStreams()
                .Where(s =>
                    s.Type == MediaStreamType.Subtitle &&
                    s.IsExternal &&
                    !string.IsNullOrEmpty(s.Path) &&
                    System.IO.File.Exists(s.Path) &&
                    Path.GetExtension(s.Path).ToLowerInvariant() is ".vtt" or ".srt")
                .Select(s => new GuestSubtitleTrackDto
                {
                    Index = s.Index,
                    Language = string.IsNullOrWhiteSpace(s.Language) ? "und" : s.Language,
                    DisplayTitle = string.IsNullOrWhiteSpace(s.DisplayTitle)
                        ? (string.IsNullOrWhiteSpace(s.Language) ? $"Subtitle {s.Index}" : s.Language.ToUpperInvariant())
                        : s.DisplayTitle,
                    IsDefault = s.IsDefault,
                    Url = $"{pathBase}/SingleShare/Guest/{encodedToken}/Subtitles/{item.Id:N}/{s.Index}"
                })
                .ToList();

            var streamUrl = $"{pathBase}/SingleShare/Guest/{encodedToken}/Stream/{item.Id:N}";
            return new GuestPlayableItemDto
            {
                Id = item.Id,
                Name = item.Name,
                Type = item.GetBaseItemKind().ToString(),
                Overview = item.Overview,
                ProductionYear = item.ProductionYear,
                SeriesName = ep?.SeriesName,
                SeasonNumber = ep?.ParentIndexNumber,
                EpisodeNumber = ep?.IndexNumber,
                RunTimeTicks = item.RunTimeTicks,
                StreamUrl = streamUrl,
                DownloadUrl = allowDownload ? $"{streamUrl}?download=true" : null,
                PosterUrl = HasImage(item, ImageType.Primary)
                    ? $"{pathBase}/SingleShare/Guest/{encodedToken}/Artwork/{item.Id:N}/Primary"
                    : null,
                BackdropUrl = HasImage(item, ImageType.Backdrop)
                    ? $"{pathBase}/SingleShare/Guest/{encodedToken}/Artwork/{item.Id:N}/Backdrop"
                    : null,
                Subtitles = subtitles
            };
        }).ToList();

        return new GuestSharePayloadDto
        {
            ShareId = share.Id,
            Title = share.ItemName,
            ItemType = share.ItemType,
            ScopeType = share.ScopeType,
            Overview = rootItem?.Overview,
            ProductionYear = rootItem?.ProductionYear,
            PosterUrl = rootItem is not null && HasImage(rootItem, ImageType.Primary)
                ? $"{pathBase}/SingleShare/Guest/{encodedToken}/Artwork/{rootItem.Id:N}/Primary"
                : null,
            BackdropUrl = rootItem is not null && HasImage(rootItem, ImageType.Backdrop)
                ? $"{pathBase}/SingleShare/Guest/{encodedToken}/Artwork/{rootItem.Id:N}/Backdrop"
                : null,
            AllowDownload = allowDownload,
            ExpiresAtUtc = share.ExpiresAtUtc,
            EffectiveExpiresAtUtc = share.GetEffectiveExpirationUtc(),
            IdleTimeoutMinutes = share.IdleTimeoutMinutes,
            Items = itemDtos
        };
    }

    private string GetEffectivePathBase()
    {
        var raw = Request.PathBase.HasValue
            ? Request.PathBase.Value
            : Request.Headers["X-Forwarded-Prefix"].FirstOrDefault()?.Split(',')[0].Trim();

        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : $"/{trimmed}";
    }

    private bool IsHttpsRequest()
    {
        if (Request.IsHttps)
        {
            return true;
        }

        var forwardedProto = Request.Headers["X-Forwarded-Proto"].FirstOrDefault()?.Split(',')[0].Trim();
        if (string.Equals(forwardedProto, "https", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var forwarded = Request.Headers["Forwarded"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            var firstEntry = forwarded.Split(',')[0];
            foreach (var part in firstEntry.Split(';'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 &&
                    kv[0].Trim().Equals("proto", StringComparison.OrdinalIgnoreCase) &&
                    kv[1].Trim().Trim('"').Equals("https", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private ActionResult MapAccessFailure(ShareAccessResultCode code, string? message)
    {
        var payload = new { code = code.ToString(), error = message ?? "Access denied." };
        return code switch
        {
            ShareAccessResultCode.NotFound => NotFound(payload),
            ShareAccessResultCode.PinRequired => StatusCode(StatusCodes.Status401Unauthorized, payload),
            ShareAccessResultCode.InvalidPin => StatusCode(StatusCodes.Status401Unauthorized, payload),
            ShareAccessResultCode.AlreadyClaimed => StatusCode(StatusCodes.Status409Conflict, payload),
            ShareAccessResultCode.Expired or ShareAccessResultCode.Revoked or ShareAccessResultCode.Ended
                => StatusCode(StatusCodes.Status410Gone, payload),
            ShareAccessResultCode.ItemOutOfScope => StatusCode(StatusCodes.Status403Forbidden, payload),
            _ => StatusCode(StatusCodes.Status401Unauthorized, payload)
        };
    }

    private static bool HasImage(BaseItem item, ImageType type)
    {
        var info = item.GetImageInfo(type, 0);
        return info is not null && !string.IsNullOrEmpty(info.Path) && System.IO.File.Exists(info.Path);
    }

    private static string GetCookieName(Guid shareId) => $"jf_singleshare_{shareId:N}";

    private static string GetCookiePath(string pathBase) => string.IsNullOrEmpty(pathBase) ? "/" : pathBase;

    private static bool IsPluginEnabled() => GetConfiguration().Enabled;

    private static PluginConfiguration GetConfiguration() => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private static string GetVideoContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo",
        ".ts" or ".m2ts" => "video/mp2t",
        ".ogv" => "video/ogg",
        _ => "application/octet-stream"
    };

    private static string GetImageContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "application/octet-stream"
    };

    private static string LoadEmbeddedResource(string relativeName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = $"{typeof(Plugin).Namespace}.{relativeName}";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
