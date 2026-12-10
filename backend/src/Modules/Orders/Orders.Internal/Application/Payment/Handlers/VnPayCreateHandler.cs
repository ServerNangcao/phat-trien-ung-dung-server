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
/// Handler xử lý tạo URL thanh toán VNPay.
/// </summary>
internal sealed class VnPayCreateHandler
{
    private readonly OrdersDbContext _db;
    private readonly ITicketingModuleApi _ticketing;
    private readonly VnPayPaymentService _vnpay;
    private readonly ILogger<VnPayCreateHandler> _logger;

    public VnPayCreateHandler(
        OrdersDbContext db,
        ITicketingModuleApi ticketing,
        VnPayPaymentService vnpay,
        ILogger<VnPayCreateHandler> logger)
    {
        _db = db;
        _ticketing = ticketing;
        _vnpay = vnpay;
        _logger = logger;
    }

    public async Task<CreateVnPayPaymentResult> HandleAsync(CreateVnPayPaymentCommand command, CancellationToken ct)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == command.OrderId, ct);
        if (order is null)
        {
            _logger.LogWarning("Create VNPay payment: order not found {OrderId}", command.OrderId);
            throw new InvalidOperationException("Không tìm thấy đơn hàng.");
        }

        if (order.Status != OrderStatus.Pending)
        {
            _logger.LogWarning("Create VNPay payment: order not in Pending status {OrderId} status {Status}", command.OrderId, order.Status);
            throw new InvalidOperationException("Đơn hàng không ở trạng thái chờ thanh toán.");
        }

        var reservation = await _ticketing.GetReservationAsync(order.ReservationId, ct);
        if (reservation is null || reservation.ExpiresAtUtc <= DateTime.UtcNow)
        {
            _logger.LogWarning("Create VNPay payment: reservation expired or not found {ReservationId}", order.ReservationId);
            throw new InvalidOperationException("Lượt giữ vé đã hết hạn.");
        }

        var paymentUrl = _vnpay.CreatePaymentUrl(
            txnRef: order.Id.ToString("N"),
            amountVnd: order.TotalAmount,
            orderInfo: $"Thanh toán đơn {FormatOrderCode(order.Id)} - {order.CustomerName}",
            returnUrl: command.ReturnUrl,
            ipnUrl: command.IpvUrl,
            bankCode: command.BankCode);

        _logger.LogInformation("Create VNPay payment success: {OrderId}, url: {PaymentUrl}", command.OrderId, paymentUrl);
        return CreateVnPayPaymentResult.Success(paymentUrl);
    }

    private static string FormatOrderCode(Guid orderId) =>
        $"ORD-{orderId.ToString("N")[..8].ToUpperInvariant()}";
}