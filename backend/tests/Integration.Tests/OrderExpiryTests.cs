using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orders.Internal.Api;
using Orders.Internal.Application;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Xunit;

namespace Integration.Tests;

public sealed class OrderExpiryTests : IDisposable
{
    private readonly SqliteConnection _ordersConn;
    private readonly OrdersDbContext _ordersDb;

    public OrderExpiryTests()
    {
        _ordersConn = new SqliteConnection("DataSource=:memory:");
        _ordersConn.Open();
        _ordersDb = new OrdersDbContext(
            new DbContextOptionsBuilder<OrdersDbContext>().UseSqlite(_ordersConn).Options);
        _ordersDb.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _ordersDb.Dispose();
        _ordersConn.Dispose();
    }

    [Fact]
    public async Task OrderExpiryWorker_ShouldExpirePendingOrders_WhenReservationIsReleasedOrExpired()
    {
        var now = DateTime.UtcNow;
        var eventId = Guid.NewGuid();
        var ticketTypeId = Guid.NewGuid();

        var releasedOrder = CreateOrder(eventId, "released@example.test", now.AddMinutes(-2));
        var expiredActiveOrder = CreateOrder(eventId, "expired-active@example.test", now.AddMinutes(-12));
        var validActiveOrder = CreateOrder(eventId, "active@example.test", now.AddMinutes(-3));
        var confirmedOrder = CreateOrder(eventId, "confirmed@example.test", now.AddMinutes(-15));
        var paidOrder = CreateOrder(eventId, "paid@example.test", now.AddDays(-2));
        paidOrder.MarkPaid();

        _ordersDb.Orders.AddRange(releasedOrder, expiredActiveOrder, validActiveOrder, confirmedOrder, paidOrder);
        await _ordersDb.SaveChangesAsync();

        var stubTicketing = new StubTicketingModuleApi(new Dictionary<Guid, ReservationDto>
        {
            [releasedOrder.ReservationId] = new(releasedOrder.ReservationId, eventId, ticketTypeId, releasedOrder.CustomerId, 1, 100_000m, now.AddMinutes(-1), "Released"),
            [expiredActiveOrder.ReservationId] = new(expiredActiveOrder.ReservationId, eventId, ticketTypeId, expiredActiveOrder.CustomerId, 1, 100_000m, now.AddMinutes(-1), "Active"),
            [validActiveOrder.ReservationId] = new(validActiveOrder.ReservationId, eventId, ticketTypeId, validActiveOrder.CustomerId, 1, 100_000m, now.AddMinutes(5), "Active"),
            [confirmedOrder.ReservationId] = new(confirmedOrder.ReservationId, eventId, ticketTypeId, confirmedOrder.CustomerId, 1, 100_000m, now.AddMinutes(-5), "Confirmed"),
        });

        await using var provider = BuildServiceProvider(stubTicketing);
        var worker = new OrderExpiryWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OrderExpiryWorker>.Instance);

        var expiredCount = await worker.ExpireStaleOrdersAsync(CancellationToken.None);

        Assert.Equal(2, expiredCount);

        _ordersDb.ChangeTracker.Clear();
        var statuses = await _ordersDb.Orders
            .AsNoTracking()
            .ToDictionaryAsync(o => o.Id, o => o.Status);

        Assert.Equal(OrderStatus.Expired, statuses[releasedOrder.Id]);
        Assert.Equal(OrderStatus.Expired, statuses[expiredActiveOrder.Id]);
        Assert.Equal(OrderStatus.Pending, statuses[validActiveOrder.Id]);
        Assert.Equal(OrderStatus.Pending, statuses[confirmedOrder.Id]);
        Assert.Equal(OrderStatus.Paid, statuses[paidOrder.Id]);
    }

    [Fact]
    public async Task OrderExpiryWorker_ShouldExpirePendingOrder_WhenReservationMissingAndPastFallbackWindow()
    {
        var eventId = Guid.NewGuid();
        var order = CreateOrder(eventId, "missing-res@example.test", DateTime.UtcNow.AddMinutes(-2));

        _ordersDb.Orders.Add(order);
        await _ordersDb.SaveChangesAsync();

        var stubTicketing = new StubTicketingModuleApi(new Dictionary<Guid, ReservationDto>());
        await using var provider = BuildServiceProvider(stubTicketing);
        var worker = new OrderExpiryWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OrderExpiryWorker>.Instance);

        var beforeWindowCount = await worker.ExpireStaleOrdersAsync(
            CancellationToken.None,
            fallbackExpiryWindow: TimeSpan.FromMinutes(10));

        Assert.Equal(0, beforeWindowCount);

        var afterWindowCount = await worker.ExpireStaleOrdersAsync(
            CancellationToken.None,
            fallbackExpiryWindow: TimeSpan.Zero);

        Assert.Equal(1, afterWindowCount);

        _ordersDb.ChangeTracker.Clear();
        var refreshed = await _ordersDb.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Expired, refreshed.Status);
    }

    [Theory]
    [InlineData(OrderStatus.Paid, "Paid")]
    [InlineData(OrderStatus.Pending, "Pending")]
    [InlineData(OrderStatus.Expired, "Expired")]
    [InlineData(OrderStatus.Cancelled, "Cancelled")]
    [InlineData(OrderStatus.Refunded, "Refunded")]
    [InlineData(OrderStatus.PaidAfterExpiry, "Refunded")]
    public void MapPaymentStatus_ShouldDistinguishExpiredAndCancelledFromPending(string orderStatus, string expected)
    {
        Assert.Equal(expected, OrderFormatting.MapPaymentStatus(orderStatus));
    }

    private ServiceProvider BuildServiceProvider(ITicketingModuleApi ticketingApi)
    {
        var services = new ServiceCollection();
        services.AddDbContext<OrdersDbContext>(opts => opts.UseSqlite(_ordersConn));
        services.AddSingleton(ticketingApi);
        return services.BuildServiceProvider();
    }

    private static Order CreateOrder(Guid eventId, string email, DateTime createdAtUtc)
    {
        var order = Order.Create(
            Guid.NewGuid(),
            eventId,
            Guid.NewGuid(),
            "Test Buyer",
            email,
            100_000m);
        order.CreatedAt = createdAtUtc;
        return order;
    }

    private sealed class StubTicketingModuleApi(
        IReadOnlyDictionary<Guid, ReservationDto> reservations) : ITicketingModuleApi
    {
        public Task<ReservationDto?> GetReservationAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(reservations.TryGetValue(id, out var dto) ? dto : null);

        public Task<IReadOnlyList<TicketTypeDto>> GetTypesAsync(Guid eventId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ReservationDto> ReserveAsync(Guid customerId, Guid eventId, Guid ticketTypeId, int quantity, string idempotencyKey, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task MarkPaymentPendingAsync(Guid id, Guid customerId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> ConfirmReservationAsync(Guid id, Guid customerId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task ReleaseAsync(Guid id, Guid customerId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RedeemTicketResult> RedeemTicketAsync(string qrPayload, Guid eventId, string staffId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RedeemTicketResult> RedeemTicketByCodeAsync(string ticketCode, Guid eventId, string staffId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<TicketDto>> GetTicketsByOrderIdsAsync(IEnumerable<Guid> orderIds, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<TicketDto>> GetMyTicketsAsync(Guid customerId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<int> GetTotalIssuedTicketsCountAsync(Guid eventId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<TicketTypeSummaryDto>> GetTicketTypesByEventIdAsync(Guid eventId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<TicketDto>> IssueTicketsForOrderAsync(Guid orderId, Guid eventId, Guid customerId, string customerEmail, string customerName, string eventTitle, Guid ticketTypeId, string ticketTypeName, decimal unitPrice, int quantity, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<int> CancelTicketsForOrderAsync(Guid orderId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
