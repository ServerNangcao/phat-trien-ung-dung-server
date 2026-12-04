using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Ticketing.SharedKernel;

namespace Orders.Internal.Application;

/// <summary>
/// Worker nền định kỳ chuyển các đơn hàng <see cref="OrderStatus.Pending"/> đã quá hạn giữ chỗ
/// sang <see cref="OrderStatus.Expired"/>, đồng bộ trạng thái sau khi lượt giữ vé hết hạn 10 phút.
/// </summary>
internal sealed class OrderExpiryWorker : BackgroundService
{
    internal static readonly TimeSpan FallbackExpiryWindow = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OrderExpiryWorker> _logger;

    public OrderExpiryWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<OrderExpiryWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ExpireStaleOrdersAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi xảy ra khi quét các đơn hàng Pending quá hạn lúc khởi động.");
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ExpireStaleOrdersAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi xảy ra trong quá trình quét các đơn hàng Pending quá hạn.");
            }
        }
    }

    internal async Task<int> ExpireStaleOrdersAsync(
        CancellationToken ct,
        TimeSpan? fallbackExpiryWindow = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        var ticketingApi = scope.ServiceProvider.GetService<ITicketingModuleApi>();
        var clock = scope.ServiceProvider.GetService<IClock>();

        var now = clock?.UtcNow ?? DateTime.UtcNow;
        var expiryWindow = fallbackExpiryWindow ?? FallbackExpiryWindow;

        var pendingOrders = await db.Orders
            .Where(o => o.Status == OrderStatus.Pending)
            .OrderBy(o => o.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        if (pendingOrders.Count == 0)
        {
            return 0;
        }

        var expiredCount = 0;
        var isRelational = db.Database.IsRelational();

        foreach (var order in pendingOrders)
        {
            var shouldExpire = await ShouldExpireOrderAsync(order, ticketingApi, now, expiryWindow, ct);
            if (!shouldExpire)
            {
                continue;
            }

            if (isRelational)
            {
                var rowsUpdated = await db.Orders
                    .Where(o => o.Id == order.Id && o.Status == OrderStatus.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.Status, OrderStatus.Expired)
                        .SetProperty(o => o.UpdatedAt, now), ct);

                if (rowsUpdated == 1)
                {
                    expiredCount++;
                }
            }
            else
            {
                order.MarkExpired();
                await db.SaveChangesAsync(ct);
                expiredCount++;
            }
        }

        if (expiredCount > 0)
        {
            _logger.LogInformation("Đã tự động chuyển {Count} đơn hàng Pending quá hạn sang Expired.", expiredCount);
        }

        return expiredCount;
    }

    private static async Task<bool> ShouldExpireOrderAsync(
        Order order,
        ITicketingModuleApi? ticketingApi,
        DateTime now,
        TimeSpan expiryWindow,
        CancellationToken ct)
    {
        if (ticketingApi is null)
        {
            return order.CreatedAt <= now.Subtract(expiryWindow);
        }

        var reservation = await ticketingApi.GetReservationAsync(order.ReservationId, ct);
        if (reservation is null)
        {
            return order.CreatedAt <= now.Subtract(expiryWindow);
        }

        if (string.Equals(reservation.Status, "Confirmed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var isActiveOrPending =
            string.Equals(reservation.Status, "Active", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(reservation.Status, "PaymentPending", StringComparison.OrdinalIgnoreCase);

        return !isActiveOrPending || reservation.ExpiresAtUtc <= now;
    }
}
