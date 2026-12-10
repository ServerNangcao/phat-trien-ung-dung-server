using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Orders.Internal.PaymentServices;

namespace Orders.Internal.Application.Payment;

internal sealed class WebhookRetentionWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<PaymentOptions> _options;
    private readonly ILogger<WebhookRetentionWorker> _logger;

    public WebhookRetentionWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<PaymentOptions> options,
        ILogger<WebhookRetentionWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Skip if retention days is 0 (disabled)
        if (_options.Value.WebhookRetention.RetentionDays <= 0)
        {
            _logger.LogInformation("Webhook retention cleanup is disabled (RetentionDays <= 0)");
            return;
        }

        // Run once at startup
        await CleanupAsync(stoppingToken);

        // Then run on interval
        using var timer = new PeriodicTimer(_options.Value.WebhookRetention.RunInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CleanupAsync(stoppingToken);
        }
    }

    private async Task CleanupAsync(CancellationToken ct)
    {
        var retentionDays = _options.Value.WebhookRetention.RetentionDays;
        var batchSize = _options.Value.WebhookRetention.BatchSize;
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);

        _logger.LogInformation("Starting webhook retention cleanup: deleting logs older than {Days} days (before {Cutoff})", retentionDays, cutoff);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();

        int totalDeleted = 0;
        while (true)
        {
            var ids = await db.PaymentWebhookLogs
                .Where(w => w.ReceivedAt < cutoff)
                .OrderBy(w => w.ReceivedAt)
                .Take(batchSize)
                .Select(w => w.Id)
                .ToListAsync(ct);

            if (ids.Count == 0)
                break;

            await db.PaymentWebhookLogs
                .Where(w => ids.Contains(w.Id))
                .ExecuteDeleteAsync(ct);

            totalDeleted += ids.Count;
            _logger.LogInformation("Deleted {Count} webhook logs older than {Days} days", ids.Count, retentionDays);
        }

        if (totalDeleted > 0)
            _logger.LogInformation("Webhook retention cleanup completed: {Total} logs deleted", totalDeleted);
        else
            _logger.LogInformation("Webhook retention cleanup completed: no logs to delete");
    }
}