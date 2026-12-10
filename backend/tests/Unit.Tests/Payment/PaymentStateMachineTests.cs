using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Orders.Internal.Application.Payment;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Events.Contracts;
using Xunit;

namespace Unit.Tests.Payment;

public class PaymentStateMachineTests
{
    private readonly OrdersDbContext _db;
    private readonly Mock<ITicketingModuleApi> _ticketingMock;
    private readonly Mock<IEventsModuleApi> _eventsMock;
    private readonly PaymentStateMachine _stateMachine;

    public PaymentStateMachineTests()
    {
        // Setup InMemory DB
        var services = new ServiceCollection();
        services.AddEntityFrameworkInMemoryDatabase();
        services.AddDbContext<OrdersDbContext>(opts => opts.UseInMemoryDatabase("PaymentStateMachineTests"));
        var provider = services.BuildServiceProvider();
        _db = provider.GetRequiredService<OrdersDbContext>();

        _ticketingMock = new Mock<ITicketingModuleApi>();
        _eventsMock = new Mock<IEventsModuleApi>();

        // Default mocks
        _ticketingMock.Setup(x => x.ConfirmReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _eventsMock.Setup(x => x.GetEventByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EventBriefDto(Guid.NewGuid(), "Test Event", null, DateTime.UtcNow.AddDays(1), "Venue", "City"));

        _stateMachine = new PaymentStateMachine(_db, _ticketingMock.Object, _eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
    }

    private Order CreatePendingOrder()
    {
        var order = Order.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Test Customer",
            "test@example.com",
            100_000m);
        order.AddItem(Guid.NewGuid(), "VIP", 100_000m, 1);
        _db.Orders.Add(order);
        _db.SaveChanges();
        return order;
    }

    private Order CreateExpiredOrder()
    {
        var order = CreatePendingOrder();
        order.MarkExpired();
        _db.SaveChanges();
        return order;
    }

    private Order CreateCancelledOrder()
    {
        var order = CreatePendingOrder();
        order.Cancel();
        _db.SaveChanges();
        return order;
    }

    private Order CreatePaidOrder()
    {
        var order = CreatePendingOrder();
        order.MarkPaid();
        _db.SaveChanges();
        return order;
    }

    [Fact]
    public async Task ProcessSuccessfulPayment_PendingOrder_ReturnsPaidWithTickets()
    {
        // Arrange
        var order = CreatePendingOrder();
        const string provider = "VNPAY";
        const string providerTxnId = "TXN123";
        const string rawPayload = "{}";

        // Act
        var result = await _stateMachine.ProcessSuccessfulPaymentAsync(order, provider, providerTxnId, rawPayload, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.Message.Should().Be("Order paid and tickets issued");
        result.UpdatedOrder.Should().NotBeNull();
        result.UpdatedOrder!.Status.Should().Be(OrderStatus.Paid);
        result.CreatedPayment.Should().NotBeNull();
        result.CreatedPayment!.Provider.Should().Be(provider);
        result.CreatedPayment.TxnRef.Should().Be(providerTxnId);
        result.CreatedPayment.Status.Should().Be(PaymentStatus.Succeeded);

        // Verify DB state
        var refreshedOrder = await _db.Orders.FindAsync(order.Id);
        refreshedOrder!.Status.Should().Be(OrderStatus.Paid);
        refreshedOrder.PaidAt.Should().NotBeNull();

        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == order.Id);
        payment.Should().NotBeNull();
        payment!.Status.Should().Be(PaymentStatus.Succeeded);

        // Verify Ticketing calls
        _ticketingMock.Verify(x => x.ConfirmReservationAsync(order.ReservationId, order.CustomerId, It.IsAny<CancellationToken>()), Times.Once);
        _ticketingMock.Verify(x => x.IssueTicketsForOrderAsync(
            order.Id, order.EventId, order.CustomerId, order.CustomerEmail, order.CustomerName,
            "Test Event", order.Items.First().TicketTypeId, order.Items.First().TicketTypeName,
            order.Items.First().UnitPrice, order.Items.First().Quantity, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessSuccessfulPayment_ExpiredOrder_ReturnsPaidAfterExpiryWithRefund()
    {
        // Arrange
        var order = CreateExpiredOrder();
        const string provider = "MOMO";
        const string providerTxnId = "MOMO456";
        const string rawPayload = "{}";

        // Act
        var result = await _stateMachine.ProcessSuccessfulPaymentAsync(order, provider, providerTxnId, rawPayload, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.Message.Should().Be("Order paid after expiry, refund request created");
        result.UpdatedOrder.Should().NotBeNull();
        result.UpdatedOrder!.Status.Should().Be(OrderStatus.PaidAfterExpiry);
        result.CreatedPayment.Should().NotBeNull();
        result.CreatedPayment!.Provider.Should().Be(provider);
        result.CreatedRefund.Should().NotBeNull();
        result.CreatedRefund!.Reason.Should().Contain("hết hạn");

        // Verify DB state
        var refreshedOrder = await _db.Orders.FindAsync(order.Id);
        refreshedOrder!.Status.Should().Be(OrderStatus.PaidAfterExpiry);

        var refund = await _db.RefundRequests.FirstOrDefaultAsync(r => r.OrderId == order.Id);
        refund.Should().NotBeNull();
        refund!.Status.Should().Be(RefundStatus.Pending);
    }

    [Fact]
    public async Task ProcessSuccessfulPayment_CancelledOrder_ReturnsSwallowed()
    {
        // Arrange
        var order = CreateCancelledOrder();
        const string provider = "VNPAY";
        const string providerTxnId = "TXN789";
        const string rawPayload = "{}";

        // Act
        var result = await _stateMachine.ProcessSuccessfulPaymentAsync(order, provider, providerTxnId, rawPayload, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.Message.Should().Contain("cancelled");

        // Order status unchanged
        var refreshedOrder = await _db.Orders.FindAsync(order.Id);
        refreshedOrder!.Status.Should().Be(OrderStatus.Cancelled);

        // No payment created
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == order.Id);
        payment.Should().BeNull();

        // Ticketing NOT called for cancelled orders
        _ticketingMock.Verify(x => x.ConfirmReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessSuccessfulPayment_AlreadyPaidOrder_ReturnsAlreadyProcessed()
    {
        // Arrange
        var order = CreatePaidOrder();
        const string provider = "VNPAY";
        const string providerTxnId = "TXN999";
        const string rawPayload = "{}";

        // Act
        var result = await _stateMachine.ProcessSuccessfulPaymentAsync(order, provider, providerTxnId, rawPayload, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.Message.Should().Contain("Already Paid");

        // No new payment created (idempotent)
        var payments = await _db.Payments.Where(p => p.OrderId == order.Id).ToListAsync();
        payments.Should().HaveCount(0); // Original order has no payment record yet in this test setup
    }

    [Fact]
    public async Task ProcessSuccessfulPayment_ReservationConfirmationFails_MarksOrderExpired()
    {
        // Arrange
        var order = CreatePendingOrder();
        _ticketingMock.Setup(x => x.ConfirmReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false); // Reservation expired

        const string provider = "VNPAY";
        const string providerTxnId = "TXN000";
        const string rawPayload = "{}";

        // Act
        var result = await _stateMachine.ProcessSuccessfulPaymentAsync(order, provider, providerTxnId, rawPayload, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.Message.Should().Be("Reservation expired");

        var refreshedOrder = await _db.Orders.FindAsync(order.Id);
        refreshedOrder!.Status.Should().Be(OrderStatus.Expired);
    }
}