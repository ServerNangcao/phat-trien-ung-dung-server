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
/// Handler xử lý MoMo IPN (Instant Payment Notification).
/// Tách logic khỏi OrdersModule.cs để tuân thủ pattern Application layer orchestrates, Domain decides.
/// State machine logic tập trung trong PaymentStateMachine (Plan 03).
/// </summary>
internal sealed class MoMoIpnHandler
{
    private readonly OrdersDbContext _db;
    private readonly MoMoPaymentService _momo;
    private readonly PaymentStateMachine _stateMachine;
    private readonly ILogger<MoMoIpnHandler> _logger;

    public MoMoIpnHandler(
        OrdersDbContext db,
        MoMoPaymentService momo,
        PaymentStateMachine stateMachine,
        ILogger<MoMoIpnHandler> logger)
    {
        _db = db;
        _momo = momo;
        _stateMachine = stateMachine;
        _logger = logger;
    }

    public async Task<HandleMoMoIpnResult> HandleAsync(HandleMoMoIpnCommand command, CancellationToken ct)
    {
        var isValid = _momo.VerifyIpnSignature(command.Parameters, command.Signature);
        var existingWebhook = await _db.PaymentWebhookLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(log => log.IdempotencyKey == command.IdempotencyKey, ct);
        if (existingWebhook is not null && isValid && existingWebhook.SignatureValid)
        {
            return HandleMoMoIpnResult.Duplicate();
        }

        if (existingWebhook is null)
        {
            // Log webhook with actual signature validation result
            var webhookLog = PaymentWebhookLog.Create(
                "MOMO",
                command.OrderId,
                command.Body,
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
                    return HandleMoMoIpnResult.InvalidSignature();
                }

                if (existingWebhook.SignatureValid)
                {
                    return HandleMoMoIpnResult.Duplicate();
                }

                _db.Entry(webhookLog).State = EntityState.Detached;
            }
        }

        if (!isValid)
        {
            _logger.LogWarning("MoMo IPN signature validation failed for orderId: {OrderId}", command.OrderId);
            return HandleMoMoIpnResult.InvalidSignature();
        }

        if (!Guid.TryParse(command.OrderId, out var orderId))
        {
            _logger.LogWarning("MoMo IPN invalid orderId (not a GUID): {OrderId}", command.OrderId);
            return HandleMoMoIpnResult.OrderNotFound();
        }

        var responseCode = MoMoPaymentService.GetResponseCode(command.Parameters);
        var amountVnd = MoMoPaymentService.GetAmountVnd(command.Parameters);
        var providerTxnNo = MoMoPaymentService.GetTransactionNo(command.Parameters);
        var momoRequestId = command.Parameters.GetValueOrDefault("requestId", "");

        var order = await _db.Orders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
        {
            _logger.LogWarning("MoMo IPN order not found: {OrderId}", orderId);
            return HandleMoMoIpnResult.OrderNotFound();
        }

        if (!string.Equals(responseCode, "0", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("MoMo IPN non-success responseCode: {ResponseCode} for order: {OrderId}", responseCode, orderId);
            return HandleMoMoIpnResult.Success("Confirm Success");
        }

        if (amountVnd != order.TotalAmount)
        {
            _logger.LogWarning("MoMo IPN amount mismatch: expected {Expected}, got {Actual} for order: {OrderId}", order.TotalAmount, amountVnd, orderId);
            return HandleMoMoIpnResult.InvalidAmount();
        }

        // Delegate to centralized state machine
        var result = await _stateMachine.ProcessSuccessfulPaymentAsync(
            order,
            "MOMO",
            momoRequestId.Length > 0 ? momoRequestId : command.OrderId,
            command.Body,
            ct);

        // Map state machine result to handler result
        if (!result.Success)
        {
            _logger.LogWarning("MoMo IPN state machine failed for order {OrderId}: {Message}", orderId, result.Message);
            return result.Message switch
            {
                "Reservation expired" => HandleMoMoIpnResult.ReservationExpired(),
                "Amount mismatch" => HandleMoMoIpnResult.InvalidAmount(),
                _ => HandleMoMoIpnResult.Success() // Swallowed/AlreadyProcessed/InvalidState still return success to gateway
            };
        }

        _logger.LogInformation("MoMo IPN processed via state machine: {OrderId} - {Message}", orderId, result.Message);
        return HandleMoMoIpnResult.Success();
    }
}