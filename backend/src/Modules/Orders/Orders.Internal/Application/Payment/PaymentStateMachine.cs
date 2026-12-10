using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Events.Contracts;

namespace Orders.Internal.Application.Payment;

/// <summary>
/// Centralized payment state machine — all providers route successful payments through here.
/// Extracts duplicate logic from VnPayIpnHandler and MoMoIpnHandler.
/// </summary>
internal sealed class PaymentStateMachine
{
    private readonly OrdersDbContext _db;
    private readonly ITicketingModuleApi _ticketing;
    private readonly IEventsModuleApi _events;
    private readonly ILogger<PaymentStateMachine> _logger;

    public PaymentStateMachine(
        OrdersDbContext db,
        ITicketingModuleApi ticketing,
        IEventsModuleApi events,
        ILogger<PaymentStateMachine> logger)
    {
        _db = db;
        _ticketing = ticketing;
        _events = events;
        _logger = logger;
    }

    /// <summary>
    /// Process a successful payment through the state machine.
    /// Called only after signature + amount validation passed.
    /// </summary>
    public async Task<PaymentStateResult> ProcessSuccessfulPaymentAsync(
        Order order,
        string provider,
        string providerTransactionId,
        string rawPayload,
        CancellationToken ct)
    {
        return order.Status switch
        {
            OrderStatus.Pending => await HandlePendingOrderAsync(order, provider, providerTransactionId, rawPayload, ct),
            OrderStatus.Expired => await HandleExpiredOrderAsync(order, provider, providerTransactionId, rawPayload, ct),
            OrderStatus.Cancelled => PaymentStateResult.Swallowed("Late capture on cancelled order (idempotent)"),
            OrderStatus.Paid => PaymentStateResult.AlreadyProcessed(OrderStatus.Paid),
            OrderStatus.PaidAfterExpiry => PaymentStateResult.AlreadyProcessed(OrderStatus.PaidAfterExpiry),
            OrderStatus.Refunded => PaymentStateResult.AlreadyProcessed(OrderStatus.Refunded),
            _ => PaymentStateResult.InvalidState(order.Status)
        };
    }

    /// <summary>
    /// Pending → Paid + issue tickets + create Payment record.
    /// </summary>
    private async Task<PaymentStateResult> HandlePendingOrderAsync(
        Order order,
        string provider,
        string providerTransactionId,
        string rawPayload,
        CancellationToken ct)
    {
        // Confirm reservation atomically
        var confirmed = await _ticketing.ConfirmReservationAsync(order.ReservationId, order.CustomerId, ct);
        if (!confirmed)
        {
            order.MarkExpired();
            await _db.SaveChangesAsync(ct);
            _logger.LogWarning("Payment state machine: reservation expired for order {OrderId}", order.Id);
            return PaymentStateResult.ReservationExpired();
        }

        order.MarkPaid();

        var payment = Domain.Payment.Create(order.Id, provider, providerTransactionId, order.TotalAmount);
        payment.MarkSucceeded(providerTransactionId, rawPayload);
        _db.Payments.Add(payment);

        await _db.SaveChangesAsync(ct);

        // Issue tickets
        var eventInfo = await _events.GetEventByIdAsync(order.EventId, ct);
        var eventTitle = !string.IsNullOrWhiteSpace(eventInfo?.Title) ? eventInfo.Title : "Sự kiện";

        foreach (var item in order.Items)
        {
            await _ticketing.IssueTicketsForOrderAsync(
                order.Id,
                order.EventId,
                order.CustomerId,
                order.CustomerEmail,
                order.CustomerName,
                eventTitle,
                item.TicketTypeId,
                item.TicketTypeName,
                item.UnitPrice,
                item.Quantity,
                ct);
        }

        _logger.LogInformation("Payment state machine: order {OrderId} paid, tickets issued (provider: {Provider})", order.Id, provider);
        return new PaymentStateResult
        {
            Success = true,
            Message = "Order paid and tickets issued",
            UpdatedOrder = order,
            CreatedPayment = payment
        };
    }

    /// <summary>
    /// Expired → PaidAfterExpiry + auto RefundRequest (ADR-0003).
    /// </summary>
    private async Task<PaymentStateResult> HandleExpiredOrderAsync(
        Order order,
        string provider,
        string providerTransactionId,
        string rawPayload,
        CancellationToken ct)
    {
        order.MarkPaidAfterExpiry();

        var payment = Domain.Payment.Create(order.Id, provider, providerTransactionId, order.TotalAmount);
        payment.MarkSucceeded(providerTransactionId, rawPayload);
        _db.Payments.Add(payment);

        var refund = RefundRequest.Create(order.Id, payment.Id, order.TotalAmount, "Thanh toán sau khi đơn hết hạn - tự động hoàn tiền");
        _db.RefundRequests.Add(refund);

        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Payment state machine: order {OrderId} paid after expiry, refund created (provider: {Provider})", order.Id, provider);
        return new PaymentStateResult
        {
            Success = true,
            Message = "Order paid after expiry, refund request created",
            UpdatedOrder = order,
            CreatedPayment = payment,
            CreatedRefund = refund
        };
    }
}