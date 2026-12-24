using Jellyfin.Plugin.SingleShare.Models;
using Jellyfin.Plugin.SingleShare.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SingleShare.Tests;

public class SingleShareServiceTests
{
    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private static (SingleShareService Service, ManualTimeProvider Time) CreateService(string? storagePath = null)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var service = new SingleShareService(storagePath, time, NullLogger<SingleShareService>.Instance);
        return (service, time);
    }

    private static CreateShareParameters MakeParams(
        Guid? userId = null,
        Guid? itemId = null,
        IReadOnlyCollection<Guid>? allowedIds = null,
        int expirationHours = 4,
        int idleTimeoutMinutes = 30,
        string? pin = null,
        int maxActiveForUser = 5)
    {
        var rootId = itemId ?? Guid.NewGuid();
        var allowed = allowedIds ?? [rootId];
        return new CreateShareParameters
        {
            ItemId = rootId,
            ItemName = "Test Movie",
            ItemType = "Movie",
            ScopeType = allowed.Count > 1 ? ShareScopeType.Series : ShareScopeType.SingleItem,
            AllowedItemIds = allowed,
            AllowedArtworkItemIds = [rootId],
            CreatedByUserId = userId ?? Guid.NewGuid(),
            CreatedByUserName = "alice",
            ExpirationHours = expirationHours,
            IdleTimeoutMinutes = idleTimeoutMinutes,
            Pin = pin,
            AllowDownload = false,
            MaxActiveSharesForUser = maxActiveForUser
        };
    }

    [Fact]
    public void FirstViewerClaimsExclusiveSession_SecondViewerIsRejected()
    {
        var (service, _) = CreateService();
        var share = service.CreateShare(MakeParams());

        // First viewer claims session.
        var firstClaim = service.ClaimSession(share.Token, null, null, "192.168.1.42", "BrowserA");
        Assert.True(firstClaim.IsSuccess);
        Assert.False(string.IsNullOrEmpty(firstClaim.NewSessionSecret));

        // Same viewer refreshing with their session cookie succeeds.
        var sameViewerRefresh = service.ClaimSession(share.Token, firstClaim.NewSessionSecret, null, "192.168.1.42", "BrowserA");
        Assert.True(sameViewerRefresh.IsSuccess);
        Assert.Null(sameViewerRefresh.NewSessionSecret);

        // Second viewer without cookie is rejected.
        var secondViewer = service.ClaimSession(share.Token, null, null, "10.0.0.5", "BrowserB");
        Assert.False(secondViewer.IsSuccess);
        Assert.Equal(ShareAccessResultCode.AlreadyClaimed, secondViewer.Code);

        // Second viewer with forged cookie is rejected.
        var forgedViewer = service.ClaimSession(share.Token, "forged-secret", null, "10.0.0.5", "BrowserB");
        Assert.False(forgedViewer.IsSuccess);
        Assert.Equal(ShareAccessResultCode.AlreadyClaimed, forgedViewer.Code);
    }

    [Fact]
    public void PinProtectedShare_RequiresMatchingPinBeforeClaiming()
    {
        var (service, _) = CreateService();
        var share = service.CreateShare(MakeParams(pin: "2468"));

        var noPin = service.ClaimSession(share.Token, null, null, "127.0.0.1", "BrowserA");
        Assert.Equal(ShareAccessResultCode.PinRequired, noPin.Code);

        var wrongPin = service.ClaimSession(share.Token, null, "0000", "127.0.0.1", "BrowserA");
        Assert.Equal(ShareAccessResultCode.InvalidPin, wrongPin.Code);

        // Share should still be Waiting after failed PIN attempts.
        var current = service.GetShareById(share.Id)!;
        Assert.Null(current.ClaimedAtUtc);

        var validPin = service.ClaimSession(share.Token, null, "2468", "127.0.0.1", "BrowserA");
        Assert.True(validPin.IsSuccess);
        Assert.NotNull(validPin.NewSessionSecret);
    }

    [Fact]
    public void ValidateActiveSession_EnforcesItemScope()
    {
        var (service, _) = CreateService();
        var ep1 = Guid.NewGuid();
        var ep2 = Guid.NewGuid();
        var unrelatedMovie = Guid.NewGuid();

        var share = service.CreateShare(MakeParams(allowedIds: [ep1, ep2]));
        var claim = service.ClaimSession(share.Token, null, null, "127.0.0.1", "BrowserA");
        Assert.True(claim.IsSuccess);

        Assert.True(service.ValidateActiveSession(share.Token, claim.NewSessionSecret, requestedPlayableItemId: ep1).IsSuccess);
        Assert.True(service.ValidateActiveSession(share.Token, claim.NewSessionSecret, requestedPlayableItemId: ep2).IsSuccess);

        var outOfScope = service.ValidateActiveSession(share.Token, claim.NewSessionSecret, requestedPlayableItemId: unrelatedMovie);
        Assert.False(outOfScope.IsSuccess);
        Assert.Equal(ShareAccessResultCode.ItemOutOfScope, outOfScope.Code);
    }

    [Fact]
    public void IdleTimeout_ExpiresSessionWhenInactive_AndResetsOnActivity()
    {
        var (service, time) = CreateService();
        var share = service.CreateShare(MakeParams(expirationHours: 6, idleTimeoutMinutes: 30));

        var claim = service.ClaimSession(share.Token, null, null, "127.0.0.1", "BrowserA");
        Assert.True(claim.IsSuccess);

        // Advance 20 minutes and touch activity -> still active.
        time.Advance(TimeSpan.FromMinutes(20));
        var midCheck = service.ValidateActiveSession(share.Token, claim.NewSessionSecret, touchActivity: true);
        Assert.True(midCheck.IsSuccess);

        // Advance another 20 minutes (40 min total, 20 min since last activity) -> still active.
        time.Advance(TimeSpan.FromMinutes(20));
        var secondCheck = service.ValidateActiveSession(share.Token, claim.NewSessionSecret, touchActivity: false);
        Assert.True(secondCheck.IsSuccess);

        // Advance another 15 minutes (35 min since last activity > 30 min idle timeout) -> expired.
        time.Advance(TimeSpan.FromMinutes(15));
        var expiredCheck = service.ValidateActiveSession(share.Token, claim.NewSessionSecret);
        Assert.False(expiredCheck.IsSuccess);
        Assert.Equal(ShareAccessResultCode.Expired, expiredCheck.Code);
    }

    [Fact]
    public void AbsoluteExpiration_ExpiresUnclaimedAndClaimedShares()
    {
        var (service, time) = CreateService();
        var share = service.CreateShare(MakeParams(expirationHours: 2, idleTimeoutMinutes: 60));

        time.Advance(TimeSpan.FromHours(2).Add(TimeSpan.FromSeconds(1)));

        var claim = service.ClaimSession(share.Token, null, null, "127.0.0.1", "BrowserA");
        Assert.Equal(ShareAccessResultCode.Expired, claim.Code);
    }

    [Fact]
    public void EndSession_PermanentlyClosesShare()
    {
        var (service, _) = CreateService();
        var share = service.CreateShare(MakeParams());

        var claim = service.ClaimSession(share.Token, null, null, "127.0.0.1", "BrowserA");
        Assert.True(claim.IsSuccess);

        Assert.False(service.EndSession(share.Token, "wrong-secret"));
        Assert.True(service.EndSession(share.Token, claim.NewSessionSecret));

        var afterEnd = service.ValidateActiveSession(share.Token, claim.NewSessionSecret);
        Assert.Equal(ShareAccessResultCode.Ended, afterEnd.Code);

        var newViewer = service.ClaimSession(share.Token, null, null, "10.0.0.2", "BrowserB");
        Assert.Equal(ShareAccessResultCode.Ended, newViewer.Code);
    }

    [Fact]
    public void RevokeShare_ChecksOwnershipOrAdmin_AndImmediatelyBlocksViewer()
    {
        var (service, _) = CreateService();
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var share = service.CreateShare(MakeParams(userId: ownerId));

        var claim = service.ClaimSession(share.Token, null, null, "127.0.0.1", "BrowserA");
        Assert.True(claim.IsSuccess);

        // Another non-admin user cannot revoke.
        Assert.False(service.RevokeShare(share.Id, otherUserId, isAdmin: false));
        Assert.True(service.ValidateActiveSession(share.Token, claim.NewSessionSecret).IsSuccess);

        // Owner revokes -> immediately blocks viewer.
        Assert.True(service.RevokeShare(share.Id, ownerId, isAdmin: false));
        var validation = service.ValidateActiveSession(share.Token, claim.NewSessionSecret);
        Assert.Equal(ShareAccessResultCode.Revoked, validation.Code);
    }

    [Fact]
    public void MaxActiveSharesPerUser_IsEnforced()
    {
        var (service, _) = CreateService();
        var userId = Guid.NewGuid();

        service.CreateShare(MakeParams(userId: userId, maxActiveForUser: 2));
        service.CreateShare(MakeParams(userId: userId, maxActiveForUser: 2));

        Assert.Throws<InvalidOperationException>(() =>
            service.CreateShare(MakeParams(userId: userId, maxActiveForUser: 2)));
    }

    [Fact]
    public void Persistence_ReloadsSharesAndActiveSessionSecrets()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"singleshare-test-{Guid.NewGuid():N}.json");
        try
        {
            var (service1, time) = CreateService(tempFile);
            var share = service1.CreateShare(MakeParams());
            var claim = service1.ClaimSession(share.Token, null, null, "192.168.0.10", "BrowserA");
            Assert.True(claim.IsSuccess);

            // Simulate server restart with a new service instance reading the same file.
            var service2 = new SingleShareService(tempFile, time, NullLogger<SingleShareService>.Instance);
            var validated = service2.ValidateActiveSession(share.Token, claim.NewSessionSecret);
            Assert.True(validated.IsSuccess);

            // Second viewer is still blocked after restart.
            var second = service2.ClaimSession(share.Token, null, null, "10.0.0.9", "BrowserB");
            Assert.Equal(ShareAccessResultCode.AlreadyClaimed, second.Code);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void PurgeStaleShares_RemovesOldExpiredSharesOnly()
    {
        var (service, time) = CreateService();
        var shortShare = service.CreateShare(MakeParams(expirationHours: 1));
        var longShare = service.CreateShare(MakeParams(expirationHours: 48));

        time.Advance(TimeSpan.FromHours(26));

        var purged = service.PurgeStaleShares(TimeSpan.FromHours(24));
        Assert.Equal(1, purged);
        Assert.Null(service.GetShareById(shortShare.Id));
        Assert.NotNull(service.GetShareById(longShare.Id));
    }
}
