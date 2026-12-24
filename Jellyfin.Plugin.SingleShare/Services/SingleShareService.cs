using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.SingleShare.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SingleShare.Services;

/// <summary>
/// Thread-safe, file-backed implementation of <see cref="ISingleShareService"/> enforcing
/// single-session exclusive access per share link.
/// </summary>
public class SingleShareService : ISingleShareService
{
    private const int PinHashIterations = 100_000;
    private const int PinHashBytes = 32;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly Lock _syncLock = new();
    private readonly Dictionary<Guid, ShareSession> _sharesById = new();
    private readonly string? _storageFilePath;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SingleShareService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleShareService"/> class for Jellyfin DI.
    /// </summary>
    public SingleShareService(
        IApplicationPaths applicationPaths,
        ILogger<SingleShareService> logger)
        : this(
            Path.Combine(applicationPaths.DataPath, "singleshare", "shares.json"),
            TimeProvider.System,
            logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleShareService"/> class with explicit
    /// storage path and time provider (primarily for testing).
    /// </summary>
    public SingleShareService(
        string? storageFilePath,
        TimeProvider timeProvider,
        ILogger<SingleShareService> logger)
    {
        _storageFilePath = storageFilePath;
        _timeProvider = timeProvider;
        _logger = logger;

        LoadFromDisk();
    }

    /// <inheritdoc />
    public ShareSession CreateShare(CreateShareParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        if (parameters.AllowedItemIds.Count == 0)
        {
            throw new InvalidOperationException("Cannot create a share with no playable media items.");
        }

        var now = _timeProvider.GetUtcNow();

        lock (_syncLock)
        {
            if (parameters.MaxActiveSharesForUser > 0)
            {
                var activeCount = _sharesById.Values.Count(s =>
                    s.CreatedByUserId == parameters.CreatedByUserId &&
                    s.GetEffectiveStatus(now) is ShareStatus.Waiting or ShareStatus.Active);

                if (activeCount >= parameters.MaxActiveSharesForUser)
                {
                    throw new InvalidOperationException(
                        $"You already have {activeCount} active or waiting shares (maximum is {parameters.MaxActiveSharesForUser}). Revoke an existing share first.");
                }
            }

            var expirationHours = Math.Clamp(parameters.ExpirationHours, 1, 720);
            var idleMinutes = Math.Clamp(parameters.IdleTimeoutMinutes, 5, 1440);

            string? pinSalt = null;
            string? pinHash = null;
            if (!string.IsNullOrWhiteSpace(parameters.Pin))
            {
                var trimmedPin = parameters.Pin.Trim();
                var saltBytes = RandomNumberGenerator.GetBytes(16);
                pinSalt = Convert.ToBase64String(saltBytes);
                pinHash = HashPin(trimmedPin, saltBytes);
            }

            var artworkIds = new HashSet<Guid>(parameters.AllowedArtworkItemIds);
            artworkIds.Add(parameters.ItemId);
            foreach (var playableId in parameters.AllowedItemIds)
            {
                artworkIds.Add(playableId);
            }

            var share = new ShareSession
            {
                Id = Guid.NewGuid(),
                Token = GenerateSecureToken(),
                ItemId = parameters.ItemId,
                ItemName = parameters.ItemName,
                ItemType = parameters.ItemType,
                ScopeType = parameters.ScopeType,
                AllowedItemIds = [.. parameters.AllowedItemIds],
                AllowedArtworkItemIds = artworkIds,
                CreatedByUserId = parameters.CreatedByUserId,
                CreatedByUserName = parameters.CreatedByUserName,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddHours(expirationHours),
                IdleTimeoutMinutes = idleMinutes,
                AllowDownload = parameters.AllowDownload,
                PinSalt = pinSalt,
                PinHash = pinHash
            };

            _sharesById[share.Id] = share;
            SaveToDiskLocked();

            _logger.LogInformation(
                "Created single-session share {ShareId} for item {ItemName} ({ItemId}) by user {UserName}, expires at {ExpiresAtUtc}",
                share.Id,
                share.ItemName,
                share.ItemId,
                share.CreatedByUserName,
                share.ExpiresAtUtc);

            return Clone(share);
        }
    }

    /// <inheritdoc />
    public ShareSession? GetShareByToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        lock (_syncLock)
        {
            var share = FindByTokenLocked(token);
            return share is null ? null : Clone(share);
        }
    }

    /// <inheritdoc />
    public ShareSession? GetShareById(Guid shareId)
    {
        lock (_syncLock)
        {
            return _sharesById.TryGetValue(shareId, out var share) ? Clone(share) : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ShareSession> ListShares(Guid? createdByUserId = null)
    {
        lock (_syncLock)
        {
            IEnumerable<ShareSession> query = _sharesById.Values;
            if (createdByUserId.HasValue)
            {
                query = query.Where(s => s.CreatedByUserId == createdByUserId.Value);
            }

            return query
                .OrderByDescending(s => s.CreatedAtUtc)
                .Select(Clone)
                .ToList();
        }
    }

    /// <inheritdoc />
    public ClaimSessionResult ClaimSession(
        string token,
        string? existingSessionSecret,
        string? pin,
        string? remoteIp,
        string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new ClaimSessionResult(ShareAccessResultCode.NotFound, ErrorMessage: "Invalid share link.");
        }

        var now = _timeProvider.GetUtcNow();

        lock (_syncLock)
        {
            var share = FindByTokenLocked(token);
            if (share is null)
            {
                return new ClaimSessionResult(ShareAccessResultCode.NotFound, ErrorMessage: "This share link does not exist or has been removed.");
            }

            var status = share.GetEffectiveStatus(now);
            switch (status)
            {
                case ShareStatus.Revoked:
                    return new ClaimSessionResult(ShareAccessResultCode.Revoked, ErrorMessage: "This share link has been revoked by its owner.");
                case ShareStatus.Ended:
                    return new ClaimSessionResult(ShareAccessResultCode.Ended, ErrorMessage: "This single-session share has already ended.");
                case ShareStatus.Expired:
                    return new ClaimSessionResult(ShareAccessResultCode.Expired, ErrorMessage: "This share link has expired.");
            }

            // Already claimed: only the original viewer with the matching session cookie may continue.
            if (status == ShareStatus.Active)
            {
                if (!string.IsNullOrEmpty(existingSessionSecret) &&
                    VerifySessionSecret(existingSessionSecret, share.SessionSecretHash))
                {
                    share.LastActivityAtUtc = now;
                    SaveToDiskLocked();
                    return new ClaimSessionResult(ShareAccessResultCode.Success, Clone(share));
                }

                _logger.LogWarning(
                    "Rejected duplicate session claim attempt for share {ShareId} from {RemoteIp}",
                    share.Id,
                    MaskIp(remoteIp));

                return new ClaimSessionResult(
                    ShareAccessResultCode.AlreadyClaimed,
                    ErrorMessage: "This single-session share is already in use on another device or browser.");
            }

            // Status is Waiting: verify optional PIN before claiming.
            if (share.HasPin)
            {
                if (string.IsNullOrWhiteSpace(pin))
                {
                    return new ClaimSessionResult(
                        ShareAccessResultCode.PinRequired,
                        ErrorMessage: "A passcode is required to open this share.");
                }

                if (!VerifyPin(pin.Trim(), share.PinSalt, share.PinHash))
                {
                    return new ClaimSessionResult(
                        ShareAccessResultCode.InvalidPin,
                        ErrorMessage: "Incorrect passcode.");
                }
            }

            // Claim the single exclusive session.
            var sessionSecret = GenerateSecureToken();
            share.SessionSecretHash = ComputeSha256Hex(sessionSecret);
            share.ClaimedAtUtc = now;
            share.LastActivityAtUtc = now;
            share.ViewerRemoteIp = MaskIp(remoteIp);
            share.ViewerUserAgent = Truncate(userAgent, 160);
            SaveToDiskLocked();

            _logger.LogInformation(
                "Single-session share {ShareId} claimed by viewer {RemoteIp}",
                share.Id,
                share.ViewerRemoteIp);

            return new ClaimSessionResult(ShareAccessResultCode.Success, Clone(share), sessionSecret);
        }
    }

    /// <inheritdoc />
    public ValidateSessionResult ValidateActiveSession(
        string token,
        string? sessionSecret,
        Guid? requestedPlayableItemId = null,
        Guid? requestedArtworkItemId = null,
        bool touchActivity = true)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new ValidateSessionResult(ShareAccessResultCode.NotFound, ErrorMessage: "Invalid share link.");
        }

        var now = _timeProvider.GetUtcNow();

        lock (_syncLock)
        {
            var share = FindByTokenLocked(token);
            if (share is null)
            {
                return new ValidateSessionResult(ShareAccessResultCode.NotFound, ErrorMessage: "Share not found.");
            }

            var status = share.GetEffectiveStatus(now);
            switch (status)
            {
                case ShareStatus.Revoked:
                    return new ValidateSessionResult(ShareAccessResultCode.Revoked, ErrorMessage: "This share has been revoked.");
                case ShareStatus.Ended:
                    return new ValidateSessionResult(ShareAccessResultCode.Ended, ErrorMessage: "This share session has ended.");
                case ShareStatus.Expired:
                    return new ValidateSessionResult(ShareAccessResultCode.Expired, ErrorMessage: "This share has expired.");
                case ShareStatus.Waiting:
                    return new ValidateSessionResult(ShareAccessResultCode.SessionRequired, ErrorMessage: "Session must be claimed before accessing media.");
            }

            if (string.IsNullOrEmpty(sessionSecret) || !VerifySessionSecret(sessionSecret, share.SessionSecretHash))
            {
                return new ValidateSessionResult(ShareAccessResultCode.InvalidSession, ErrorMessage: "Invalid or unauthorized session.");
            }

            if (requestedPlayableItemId.HasValue && !share.AllowedItemIds.Contains(requestedPlayableItemId.Value))
            {
                return new ValidateSessionResult(ShareAccessResultCode.ItemOutOfScope, ErrorMessage: "Requested item is outside the scope of this share.");
            }

            if (requestedArtworkItemId.HasValue && !share.AllowedArtworkItemIds.Contains(requestedArtworkItemId.Value))
            {
                return new ValidateSessionResult(ShareAccessResultCode.ItemOutOfScope, ErrorMessage: "Requested artwork is outside the scope of this share.");
            }

            if (touchActivity)
            {
                // Throttle disk writes on rapid range requests by persisting at most once per 30 seconds.
                var shouldPersist = !share.LastActivityAtUtc.HasValue ||
                                    (now - share.LastActivityAtUtc.Value) >= TimeSpan.FromSeconds(30);
                share.LastActivityAtUtc = now;
                if (shouldPersist)
                {
                    SaveToDiskLocked();
                }
            }

            return new ValidateSessionResult(ShareAccessResultCode.Success, Clone(share));
        }
    }

    /// <inheritdoc />
    public bool EndSession(string token, string? sessionSecret)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sessionSecret))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();

        lock (_syncLock)
        {
            var share = FindByTokenLocked(token);
            if (share is null || share.GetEffectiveStatus(now) != ShareStatus.Active)
            {
                return false;
            }

            if (!VerifySessionSecret(sessionSecret, share.SessionSecretHash))
            {
                return false;
            }

            share.IsEnded = true;
            share.EndedAtUtc = now;
            SaveToDiskLocked();

            _logger.LogInformation("Single-session share {ShareId} ended by viewer", share.Id);
            return true;
        }
    }

    /// <inheritdoc />
    public bool RevokeShare(Guid shareId, Guid requestingUserId, bool isAdmin)
    {
        var now = _timeProvider.GetUtcNow();

        lock (_syncLock)
        {
            if (!_sharesById.TryGetValue(shareId, out var share))
            {
                return false;
            }

            if (!isAdmin && share.CreatedByUserId != requestingUserId)
            {
                return false;
            }

            if (share.IsRevoked)
            {
                return true;
            }

            share.IsRevoked = true;
            share.EndedAtUtc ??= now;
            SaveToDiskLocked();

            _logger.LogInformation(
                "Single-session share {ShareId} revoked by user {UserId}",
                share.Id,
                requestingUserId);

            return true;
        }
    }

    /// <inheritdoc />
    public int PurgeStaleShares(TimeSpan retentionAfterTermination)
    {
        var now = _timeProvider.GetUtcNow();
        var cutoff = now - retentionAfterTermination;

        lock (_syncLock)
        {
            var toRemove = new List<Guid>();
            foreach (var (id, share) in _sharesById)
            {
                var status = share.GetEffectiveStatus(now);
                if (status is ShareStatus.Waiting or ShareStatus.Active)
                {
                    continue;
                }

                var terminatedAt = share.EndedAtUtc ?? share.GetEffectiveExpirationUtc();
                if (terminatedAt <= cutoff)
                {
                    toRemove.Add(id);
                }
            }

            if (toRemove.Count == 0)
            {
                return 0;
            }

            foreach (var id in toRemove)
            {
                _sharesById.Remove(id);
            }

            SaveToDiskLocked();
            return toRemove.Count;
        }
    }

    private ShareSession? FindByTokenLocked(string token)
    {
        var candidateBytes = Encoding.UTF8.GetBytes(token);
        ShareSession? match = null;

        // Constant-time scan over active records to avoid timing side channels.
        foreach (var share in _sharesById.Values)
        {
            var storedBytes = Encoding.UTF8.GetBytes(share.Token);
            if (storedBytes.Length == candidateBytes.Length &&
                CryptographicOperations.FixedTimeEquals(storedBytes, candidateBytes))
            {
                match = share;
            }
        }

        return match;
    }

    private void LoadFromDisk()
    {
        if (string.IsNullOrWhiteSpace(_storageFilePath) || !File.Exists(_storageFilePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_storageFilePath);
            var items = JsonSerializer.Deserialize<List<ShareSession>>(json, JsonOptions);
            if (items is null)
            {
                return;
            }

            lock (_syncLock)
            {
                _sharesById.Clear();
                foreach (var item in items)
                {
                    _sharesById[item.Id] = item;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load persisted Single Session Share records from {Path}", _storageFilePath);
        }
    }

    private void SaveToDiskLocked()
    {
        if (string.IsNullOrWhiteSpace(_storageFilePath))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_storageFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = _storageFilePath + ".tmp";
            var json = JsonSerializer.Serialize(_sharesById.Values.ToList(), JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _storageFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Single Session Share records to {Path}", _storageFilePath);
        }
    }

    private static string GenerateSecureToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static string ComputeSha256Hex(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash);
    }

    private static bool VerifySessionSecret(string candidateSecret, string? expectedHashHex)
    {
        if (string.IsNullOrEmpty(expectedHashHex))
        {
            return false;
        }

        var candidateHash = ComputeSha256Hex(candidateSecret);
        var a = Encoding.ASCII.GetBytes(candidateHash);
        var b = Encoding.ASCII.GetBytes(expectedHashHex);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string HashPin(string pin, byte[] salt)
    {
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            pin,
            salt,
            PinHashIterations,
            HashAlgorithmName.SHA256,
            PinHashBytes);
        return Convert.ToBase64String(derived);
    }

    private static bool VerifyPin(string candidatePin, string? saltBase64, string? expectedHashBase64)
    {
        if (string.IsNullOrEmpty(saltBase64) || string.IsNullOrEmpty(expectedHashBase64))
        {
            return false;
        }

        var salt = Convert.FromBase64String(saltBase64);
        var expected = Convert.FromBase64String(expectedHashBase64);
        var actual = Rfc2898DeriveBytes.Pbkdf2(
            candidatePin,
            salt,
            PinHashIterations,
            HashAlgorithmName.SHA256,
            expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string? MaskIp(string? remoteIp)
    {
        if (string.IsNullOrWhiteSpace(remoteIp))
        {
            return null;
        }

        if (remoteIp.Contains('.', StringComparison.Ordinal))
        {
            var parts = remoteIp.Split('.');
            if (parts.Length == 4)
            {
                return $"{parts[0]}.{parts[1]}.*.*";
            }
        }
        else if (remoteIp.Contains(':', StringComparison.Ordinal))
        {
            var parts = remoteIp.Split(':');
            if (parts.Length >= 3)
            {
                return $"{parts[0]}:{parts[1]}::*";
            }
        }

        return remoteIp;
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static ShareSession Clone(ShareSession s) => new()
    {
        Id = s.Id,
        Token = s.Token,
        ItemId = s.ItemId,
        ItemName = s.ItemName,
        ItemType = s.ItemType,
        ScopeType = s.ScopeType,
        AllowedItemIds = [.. s.AllowedItemIds],
        AllowedArtworkItemIds = [.. s.AllowedArtworkItemIds],
        CreatedByUserId = s.CreatedByUserId,
        CreatedByUserName = s.CreatedByUserName,
        CreatedAtUtc = s.CreatedAtUtc,
        ExpiresAtUtc = s.ExpiresAtUtc,
        IdleTimeoutMinutes = s.IdleTimeoutMinutes,
        AllowDownload = s.AllowDownload,
        PinSalt = s.PinSalt,
        PinHash = s.PinHash,
        ClaimedAtUtc = s.ClaimedAtUtc,
        LastActivityAtUtc = s.LastActivityAtUtc,
        SessionSecretHash = s.SessionSecretHash,
        ViewerUserAgent = s.ViewerUserAgent,
        ViewerRemoteIp = s.ViewerRemoteIp,
        IsRevoked = s.IsRevoked,
        IsEnded = s.IsEnded,
        EndedAtUtc = s.EndedAtUtc
    };
}
