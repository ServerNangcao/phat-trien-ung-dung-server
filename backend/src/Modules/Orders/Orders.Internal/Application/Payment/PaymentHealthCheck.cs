// Plan 09: Payment health check for observability
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orders.Internal.Infrastructure;
using Orders.Internal.PaymentServices;
using Orders.Internal.Domain;

namespace Orders.Internal.Application.Payment;

/// <summary>
/// Health check for payment module - verifies DB connectivity, gateway config, and recent webhook activity.
/// </summary>
internal sealed class PaymentHealthCheck : IHealthCheck
{
    private readonly OrdersDbContext _db;
    private readonly IOptions<PaymentOptions> _options;
    private readonly ILogger<PaymentHealthCheck> _logger;

    public PaymentHealthCheck(OrdersDbContext db, IOptions<PaymentOptions> options, ILogger<PaymentHealthCheck> logger)
    {
        _db = db;
        _options = options;
        _logger = logger;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var data = new Dictionary<string, object>();

        // 1. DB connectivity
        try
        {
            await _db.Database.CanConnectAsync(ct);
            data["db"] = "healthy";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Payment health check: DB connectivity failed");
            return HealthCheckResult.Unhealthy("DB unreachable", ex, data);
        }

        // 2. VNPay config
        var vnPay = _options.Value.VnPay;
        var vnPayConfigured = !string.IsNullOrWhiteSpace(vnPay.TmnCode) && !string.IsNullOrWhiteSpace(vnPay.HashSecret);
        data["vnpay_configured"] = vnPayConfigured;
        if (!vnPayConfigured)
        {
            var missing = new[] { "TmnCode", "HashSecret" }
                .Where(k => string.IsNullOrWhiteSpace(vnPay.GetType().GetProperty(k)?.GetValue(vnPay)?.ToString()))
                .ToArray();
            data["vnpay_missing"] = missing;
        }

        // 3. MoMo config
        var momo = _options.Value.MoMo;
        var momoConfigured = !string.IsNullOrWhiteSpace(momo.PartnerCode) &&
                             !string.IsNullOrWhiteSpace(momo.AccessKey) &&
                             !string.IsNullOrWhiteSpace(momo.SecretKey);
        data["momo_configured"] = momoConfigured;
        if (!momoConfigured)
        {
            var missing = new[] { "PartnerCode", "AccessKey", "SecretKey" }
                .Where(k => string.IsNullOrWhiteSpace(momo.GetType().GetProperty(k)?.GetValue(momo)?.ToString()))
                .ToArray();
            data["momo_missing"] = missing;
        }

        // 4. Recent webhook activity (last 5 min)
        var cutoff = DateTime.UtcNow.AddMinutes(-5);
        var recentLogs = await _db.PaymentWebhookLogs
            .Where(w => w.ReceivedAt > cutoff)
            .CountAsync(ct);
        data["webhooks_last_5min"] = recentLogs;

        var status = (vnPayConfigured || momoConfigured) ? HealthStatus.Healthy : HealthStatus.Degraded;
        return new HealthCheckResult(status, data: data);
    }
}