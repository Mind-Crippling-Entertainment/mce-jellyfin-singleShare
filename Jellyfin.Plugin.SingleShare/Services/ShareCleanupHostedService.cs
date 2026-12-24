using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SingleShare.Services;

/// <summary>
/// Periodically purges expired, ended, and revoked share records past their retention window.
/// </summary>
public sealed class ShareCleanupHostedService : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetentionAfterTermination = TimeSpan.FromHours(24);

    private readonly ISingleShareService _shareService;
    private readonly ILogger<ShareCleanupHostedService> _logger;

    public ShareCleanupHostedService(
        ISingleShareService shareService,
        ILogger<ShareCleanupHostedService> logger)
    {
        _shareService = shareService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CleanupInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                var purged = _shareService.PurgeStaleShares(RetentionAfterTermination);
                if (purged > 0)
                {
                    _logger.LogInformation("Purged {Count} stale Single Session Share records", purged);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
