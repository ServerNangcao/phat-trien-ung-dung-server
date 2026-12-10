using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orders.Internal.Application.Payment.Commands;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Orders.Internal.PaymentServices;
using Ticketing.Contracts;
using Events.Contracts;

namespace Orders.Internal.Application.Payment.Handlers;

/// <summary>
/// Handler xử lý VNPay IPN (Instant Payment Notification).
/// Tách logic khỏi OrdersModule.cs để tuân thủ pattern Application layer orchestrates, Domain decides.
/// State machine logic tập trung trong PaymentStateMachine (Plan 03).
/// </summary>
internal sealed class VnPayIpnHandler
{
    private readonly OrdersDbContext _db;
    private readonly VnPayPaymentService _vnpay;
    private readonly PaymentStateMachine _stateMachine;
    private readonly ILogger<VnPayIpnHandler> _logger;

    public VnPayIpnHandler(
        OrdersDbContext db,
        VnPayPaymentService vnpay,
        PaymentStateMachine stateMachine,
        ILogger<VnPayIpnHandler> logger)
    {
        _db = db;
        _vnpay = vnpay;
        _stateMachine = stateMachine;
        _logger = logger;
    }

    public async Task<HandleVnPayIpnResult> HandleAsync(HandleVnPayIpnCommand command, CancellationToken ct)
    {
        var paramsDict = command.Parameters.ToDictionary(kv => kv.Key, kv => kv.Value);
        var isValid = _vnpay.VerifyIpnSignature(paramsDict, command.SecureHash);
        var payload = JsonSerializer.Serialize(paramsDict);

        var existingWebhook = await _db.PaymentWebhookLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(log => log.IdempotencyKey == command.IdempotencyKey, ct);
        if (existingWebhook is not null && isValid && existingWebhook.SignatureValid)
        {
            return HandleVnPayIpnResult.Duplicate();
        }

        if (existingWebhook is null)
        {
            // Log webhook with actual signature validation result
            var webhookLog = PaymentWebhookLog.Create(
                "VNPAY",
                command.TxnRef,
                payload,
                isValid,
                command.IdempotencyKey);
            _db.PaymentWebhookLogs.Add(webhookLog);
            try
            {
                await _db.SaveChangesAsync(ct); // Persist log first (audit trail)
            }
            catch (DbUpdateException)
            {
                existingWebhook = await _db.PaymentWebhookLogs
                    .AsNoTracking()
                    .FirstOrDefaultAsync(log => log.IdempotencyKey == command.IdempotencyKey, ct);
                if (existingWebhook is null)
                {
                    throw;
                }

                if (!isValid)
                {
                    return HandleVnPayIpnResult.InvalidSignature();
                }

                if (existingWebhook.SignatureValid)
                {
                    return HandleVnPayIpnResult.Duplicate();
                }

                _db.Entry(webhookLog).State = EntityState.Detached;
            }
        }

        if (!isValid)
        {
            _logger.LogWarning("VNPay IPN signature validation failed for txnRef: {TxnRef}", command.TxnRef);
            return HandleVnPayIpnResult.InvalidSignature();
        }

        if (!Guid.TryParse(command.TxnRef, out var orderId))
        {
            _logger.LogWarning("VNPay IPN invalid txnRef (not a GUID): {TxnRef}", command.TxnRef);
            return HandleVnPayIpnResult.OrderNotFound();
        }

        var responseCode = VnPayPaymentService.GetResponseCode(paramsDict);
        var amountVnd = VnPayPaymentService.GetAmountVnd(paramsDict);
        var providerTxnNo = VnPayPaymentService.GetTransactionNo(paramsDict) ?? command.TxnRef;

        var order = await _db.Orders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
        {
            _logger.LogWarning("VNPay IPN order not found: {OrderId}", orderId);
            return HandleVnPayIpnResult.OrderNotFound();
        }

        if (!string.Equals(responseCode, "00", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("VNPay IPN non-success responseCode: {ResponseCode} for order: {OrderId}", responseCode, orderId);
            return HandleVnPayIpnResult.Success("Confirm Success");
        }

        if (amountVnd != order.TotalAmount)
        {
            _logger.LogWarning("VNPay IPN amount mismatch: expected {Expected}, got {Actual} for order: {OrderId}", order.TotalAmount, amountVnd, orderId);
            return HandleVnPayIpnResult.InvalidAmount();
        }

        // Delegate to centralized state machine
        var result = await _stateMachine.ProcessSuccessfulPaymentAsync(
            order,
            "VNPAY",
            providerTxnNo,
            JsonSerializer.Serialize(paramsDict),
            ct);

        // Map state machine result to handler result
        if (!result.Success)
        {
            _logger.LogWarning("VNPay IPN state machine failed for order {OrderId}: {Message}", orderId, result.Message);
            return result.Message switch
            {
                "Reservation expired" => HandleVnPayIpnResult.ReservationExpired(),
                "Amount mismatch" => HandleVnPayIpnResult.InvalidAmount(),
                _ => HandleVnPayIpnResult.Success() // Swallowed/AlreadyProcessed/InvalidState still return success to gateway
            };
        }

        _logger.LogInformation("VNPay IPN processed via state machine: {OrderId} - {Message}", orderId, result.Message);
        return HandleVnPayIpnResult.Success();
    }
}