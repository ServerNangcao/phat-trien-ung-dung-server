using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orders.Internal.Application.Payment.Commands;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Orders.Internal.PaymentServices;
using Ticketing.Contracts;

namespace Orders.Internal.Application.Payment.Handlers;

/// <summary>
/// Handler xử lý tạo yêu cầu thanh toán MoMo.
/// </summary>
internal sealed class MoMoCreateHandler
{
    private readonly OrdersDbContext _db;
    private readonly ITicketingModuleApi _ticketing;
    private readonly MoMoPaymentService _momo;
    private readonly ILogger<MoMoCreateHandler> _logger;

    public MoMoCreateHandler(
        OrdersDbContext db,
        ITicketingModuleApi ticketing,
        MoMoPaymentService momo,
        ILogger<MoMoCreateHandler> logger)
    {
        _db = db;
        _ticketing = ticketing;
        _momo = momo;
        _logger = logger;
    }

    public async Task<CreateMoMoPaymentResult> HandleAsync(CreateMoMoPaymentCommand command, CancellationToken ct)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == command.OrderId, ct);
        if (order is null)
        {
            _logger.LogWarning("Create MoMo payment: order not found {OrderId}", command.OrderId);
            throw new InvalidOperationException("Không tìm thấy đơn hàng.");
        }

        if (order.Status != OrderStatus.Pending)
        {
            _logger.LogWarning("Create MoMo payment: order not in Pending status {OrderId} status {Status}", command.OrderId, order.Status);
            throw new InvalidOperationException("Đơn hàng không ở trạng thái chờ thanh toán.");
        }

        var reservation = await _ticketing.GetReservationAsync(order.ReservationId, ct);
        if (reservation is null || reservation.ExpiresAtUtc <= DateTime.UtcNow)
        {
            _logger.LogWarning("Create MoMo payment: reservation expired or not found {ReservationId}", order.ReservationId);
            throw new InvalidOperationException("Lượt giữ vé đã hết hạn.");
        }

        var result = _momo.CreatePayment(
            orderId: order.Id.ToString("N"),
            amountVnd: order.TotalAmount,
            orderInfo: $"Thanh toán đơn {FormatOrderCode(order.Id)} - {order.CustomerName}",
            redirectUrl: command.RedirectUrl,
            returnUrl: command.RedirectUrl,
            notifyUrl: command.NotifyUrl);

        _logger.LogInformation("Create MoMo payment success: {OrderId}, requestId: {RequestId}", command.OrderId, result.RequestId);
        return CreateMoMoPaymentResult.Success(
            result.CreateUrl,
            result.OrderId,
            result.RequestId,
            result.Amount,
            result.Signature,
            result.FormFields);
    }

    private static string FormatOrderCode(Guid orderId) =>
        $"ORD-{orderId.ToString("N")[..8].ToUpperInvariant()}";
}