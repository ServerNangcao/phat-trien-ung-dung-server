using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Orders.Internal.Application.Payment;
using Orders.Internal.Application.Payment.Commands;
using Orders.Internal.Application.Payment.Dtos;
using Orders.Internal.Application.Payment.Handlers;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Orders.Internal.PaymentServices;
using Ticketing.Contracts;
using Events.Contracts;
using Xunit;

namespace Unit.Tests.Payment;

/// <summary>
/// Hardest edge case tests for payment webhook handlers based on real-world idempotency and race condition research.
/// References: https://huutran.dev/work/webhook-idempotency, https://dev.to/chethna_e780ae0533fb8d44d
/// </summary>
public class ConcurrentWebhookRaceConditionTests
{
    private static VnPayOptions GetValidVnPayOptions() => new()
    {
        TmnCode = "DEMODTMB",
        HashSecret = "DEMOHASHSECRET",
        BaseUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
        ReturnUrl = "http://localhost:5001/api/payments/vnpay/return",
        IpnUrl = "http://localhost:5001/api/payments/vnpay/ipn"
    };

    private static MoMoOptions GetValidMoMoOptions() => new()
    {
        PartnerCode = "MOMOTEST",
        AccessKey = "TESTACCESSKEY",
        SecretKey = "TESTSECRETKEY",
        CreateUrl = "https://test-payment.momo.vn/v2/gateway/api/create",
        ReturnUrl = "http://localhost:5001/api/payments/momo/return",
        NotifyUrl = "http://localhost:5001/api/payments/momo/ipn"
    };

    private static VnPayPaymentService CreateVnPayService() => new(
        Options.Create(GetValidVnPayOptions()),
        NullLogger<VnPayPaymentService>.Instance);

    private static MoMoPaymentService CreateMoMoService() => new(
        Options.Create(GetValidMoMoOptions()),
        NullLogger<MoMoPaymentService>.Instance);

    private static OrdersDbContext CreateDbContext(string dbName)
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkInMemoryDatabase();
        services.AddDbContext<OrdersDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<OrdersDbContext>();
    }

    private static Order CreateTestOrder(OrdersDbContext db, Guid orderId, decimal amount = 250_000m)
    {
        var customerId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();
        
        var order = Order.Create(customerId, eventId, reservationId, "Test User", "test@example.com", amount);
        typeof(Ticketing.SharedKernel.BaseEntity<Guid>).GetProperty("Id")!.SetValue(order, orderId);
        order.AddItem(Guid.NewGuid(), "VIP", amount, 1);
        db.Orders.Add(order);
        db.SaveChanges();
        return order;
    }

    private static (Mock<ITicketingModuleApi>, Mock<IEventsModuleApi>) CreateMocks()
    {
        var ticketingMock = new Mock<ITicketingModuleApi>();
        var eventsMock = new Mock<IEventsModuleApi>();
        
        ticketingMock.Setup(x => x.ConfirmReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        eventsMock.Setup(x => x.GetEventByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EventBriefDto(Guid.NewGuid(), "Test Event", null, DateTime.UtcNow.AddDays(1), "Venue", "City"));

        return (ticketingMock, eventsMock);
    }

    [Fact]
    public async Task VnPayIpn_ConcurrentDuplicateWebhooks_OnlyOneProcessesSuccessfully()
    {
        // ARRANGE: Create order in DB
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"vnPayRace_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var vnPay = CreateVnPayService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new VnPayIpnHandler(db, vnPay, stateMachine, NullLogger<VnPayIpnHandler>.Instance);

        // Build valid VNPay IPN parameters
        var txnRef = orderId.ToString();
        var amount = 250_000m;
        var paramsDict = VnPayTestHelper.BuildValidIpnParams(txnRef, amount);
        var secureHash = paramsDict["vnp_SecureHash"];
        paramsDict.Remove("vnp_SecureHash");

        var command = HandleVnPayIpnCommand.FromRequest(
            new VnPayIpnRequest 
            { 
                TxnRef = txnRef, 
                SecureHash = secureHash, 
                Parameters = paramsDict 
            },
            $"VNPAY:{txnRef}:{secureHash[..16]}");

        // ACT: Fire N concurrent requests with SAME idempotency key
        const int concurrentRequests = 20;
        var results = new ConcurrentBag<HandleVnPayIpnResult>();
        var barrier = new Barrier(concurrentRequests + 1);
        var tasks = new List<Task>();

        for (int i = 0; i < concurrentRequests; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                barrier.SignalAndWait(); // All wait here then release simultaneously
                var result = await handler.HandleAsync(command, CancellationToken.None);
                results.Add(result);
            }));
        }

        barrier.SignalAndWait(); // Release all
        await Task.WhenAll(tasks);

        // ASSERT: Exactly ONE succeeds with Success=true, others get "Already processed" or similar
        var successCount = results.Count(r => r.RspCode == "00" && !r.Message.Contains("Already") && !r.Message.Contains("processed"));
        var alreadyProcessedCount = results.Count(r => r.Message.Contains("Already") || r.Message.Contains("processed") || r.Message.Contains("duplicate"));
        
        successCount.Should().Be(1, "Only one concurrent request should actually process the payment");
        alreadyProcessedCount.Should().Be(concurrentRequests - 1, "Remaining requests should be recognized as duplicates");

        // Verify only ONE payment record created
        var paymentCount = await db.Payments.CountAsync(p => p.OrderId == orderId);
        paymentCount.Should().Be(1, "Database unique constraint + Inbox pattern should prevent duplicate payments");

        // Verify order status is Paid
        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        finalOrder.Status.Should().Be(OrderStatus.Paid);
    }

    [Fact]
    public async Task MoMoIpn_ConcurrentDuplicateWebhooks_OnlyOneProcessesSuccessfully()
    {
        // ARRANGE
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"moMoRace_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var momo = CreateMoMoService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new MoMoIpnHandler(db, momo, stateMachine, NullLogger<MoMoIpnHandler>.Instance);

        // Build valid MoMo IPN parameters
        var ipnParams = MoMoTestHelper.BuildValidIpnParams(orderId.ToString(), "req-123", 250_000m);
        var signature = ipnParams["signature"];
        ipnParams.Remove("signature");

        var command = HandleMoMoIpnCommand.FromRequest(
            new MoMoIpnRequest
            {
                OrderId = orderId.ToString(),
                Signature = signature,
                Body = JsonSerializer.Serialize(ipnParams),
                Parameters = ipnParams
            },
            $"MOMO:{orderId}:req-123:{signature[..16]}");

        // ACT: 20 concurrent requests
        const int concurrentRequests = 20;
        var results = new ConcurrentBag<HandleMoMoIpnResult>();
        var barrier = new Barrier(concurrentRequests + 1);
        var tasks = new List<Task>();

        for (int i = 0; i < concurrentRequests; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                barrier.SignalAndWait();
                var result = await handler.HandleAsync(command, CancellationToken.None);
                results.Add(result);
            }));
        }

        barrier.SignalAndWait();
        await Task.WhenAll(tasks);

        // ASSERT
        var successCount = results.Count(r => r.ResultCode == 0 && !r.Message.Contains("Already") && !r.Message.Contains("processed") && !r.Message.Contains("duplicate"));
        var alreadyProcessedCount = results.Count(r => r.Message.Contains("Already") || r.Message.Contains("processed") || r.Message.Contains("duplicate"));

        successCount.Should().Be(1);
        alreadyProcessedCount.Should().Be(concurrentRequests - 1);

        var paymentCount = await db.Payments.CountAsync(p => p.OrderId == orderId);
        paymentCount.Should().Be(1);

        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        finalOrder.Status.Should().Be(OrderStatus.Paid);
    }

    [Fact]
    public async Task VnPayIpn_SameIdempotencyKeyDifferentPayload_RejectedByInboxConstraint()
    {
        // Test case: attacker reuses idempotency key with different payload
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"vnPayIdempDiff_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var vnPay = CreateVnPayService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new VnPayIpnHandler(db, vnPay, stateMachine, NullLogger<VnPayIpnHandler>.Instance);

        // First request with valid payload
        var params1 = VnPayTestHelper.BuildValidIpnParams(orderId.ToString(), 250_000m);
        var hash1 = params1["vnp_SecureHash"];
        params1.Remove("vnp_SecureHash");
        
        var idempotencyKey = $"VNPAY:{orderId}:{hash1[..16]}";
        var cmd1 = HandleVnPayIpnCommand.FromRequest(
            new VnPayIpnRequest { TxnRef = orderId.ToString(), SecureHash = hash1, Parameters = params1 },
            idempotencyKey);

        var result1 = await handler.HandleAsync(cmd1, CancellationToken.None);
        result1.RspCode.Should().Be("00");

        // Second request: SAME idempotency key but DIFFERENT amount (tampered)
        var params2 = VnPayTestHelper.BuildValidIpnParams(orderId.ToString(), 999_999m); // Different amount!
        var hash2 = params2["vnp_SecureHash"];
        params2.Remove("vnp_SecureHash");

        // Force same idempotency key by manually creating command
        var cmd2 = new HandleVnPayIpnCommand(
            orderId.ToString(),
            hash2,
            params2,
            idempotencyKey); // SAME KEY!

        var result2 = await handler.HandleAsync(cmd2, CancellationToken.None);
        
        // Should detect conflict via Inbox unique constraint on (EventId, Handler)
        // The second attempt should be rejected
        result2.RspCode.Should().NotBe("00"); // Or handled gracefully without creating duplicate
        
        // Verify only ONE payment record
        var paymentCount = await db.Payments.CountAsync(p => p.OrderId == orderId);
        paymentCount.Should().Be(1);
    }

    [Fact]
    public async Task VnPayIpn_OutOfOrderEvents_ExpiredThenPaid_CreatesRefundRequest()
    {
        // Test: Order expires first, THEN payment arrives (ADR-0003 scenario)
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"vnPayOutOfOrder_{Guid.NewGuid()}");
        var order = CreateTestOrder(db, orderId);
        order.MarkExpired(); // Order is already expired
        db.SaveChanges();

        var vnPay = CreateVnPayService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new VnPayIpnHandler(db, vnPay, stateMachine, NullLogger<VnPayIpnHandler>.Instance);

        var paramsDict = VnPayTestHelper.BuildValidIpnParams(orderId.ToString(), 250_000m);
        var secureHash = paramsDict["vnp_SecureHash"];
        paramsDict.Remove("vnp_SecureHash");

        var command = HandleVnPayIpnCommand.FromRequest(
            new VnPayIpnRequest { TxnRef = orderId.ToString(), SecureHash = secureHash, Parameters = paramsDict },
            $"VNPAY:{orderId}:{secureHash[..16]}");

        var result = await handler.HandleAsync(command, CancellationToken.None);

        // ASSERT: Order becomes PaidAfterExpiry AND refund request is auto-created
        result.RspCode.Should().Be("00");
        
        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        finalOrder.Status.Should().Be(OrderStatus.PaidAfterExpiry);

        var refund = await db.RefundRequests.FirstOrDefaultAsync(r => r.OrderId == orderId);
        refund.Should().NotBeNull();
        refund!.Status.Should().Be(RefundStatus.Pending);
        refund.Reason.Should().Contain("hết hạn");
    }

    [Fact]
    public async Task VnPayIpn_AmountMismatchByOneCent_RejectsWithInvalidAmount()
    {
        // Test precision edge case: VNPay amount is ×100, so 25000000 = 250,000 VND
        // What if gateway sends 25000001 (1 VND difference)?
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"vnPayAmountMismatch_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var vnPay = CreateVnPayService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new VnPayIpnHandler(db, vnPay, stateMachine, NullLogger<VnPayIpnHandler>.Instance);

        // Build params with 1 VND difference (vnp_Amount is in cents)
        var paramsDict = VnPayTestHelper.BuildValidIpnParams(orderId.ToString(), 250_000.01m); // 1 cent more
        var secureHash = paramsDict["vnp_SecureHash"];
        paramsDict.Remove("vnp_SecureHash");

        var command = HandleVnPayIpnCommand.FromRequest(
            new VnPayIpnRequest { TxnRef = orderId.ToString(), SecureHash = secureHash, Parameters = paramsDict },
            $"VNPAY:{orderId}:{secureHash[..16]}");

        var result = await handler.HandleAsync(command, CancellationToken.None);

        // Should reject due to amount mismatch
        result.RspCode.Should().Be("04");
        result.Message.Should().Contain("Invalid amount");

        // Order should remain Pending
        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        finalOrder.Status.Should().Be(OrderStatus.Pending);
        
        // No payment record created
        (await db.Payments.CountAsync(p => p.OrderId == orderId)).Should().Be(0);
    }

    [Fact]
    public async Task VnPayIpn_NonSuccessResponseCode_DoesNotChangeOrderState()
    {
        // Test: VNPay sends responseCode != "00" (e.g., "07" = suspected fraud, "24" = cancelled)
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"vnPayNonSuccess_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var vnPay = CreateVnPayService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new VnPayIpnHandler(db, vnPay, stateMachine, NullLogger<VnPayIpnHandler>.Instance);

        // Build params with failure response code
        var paramsDict = VnPayTestHelper.BuildValidIpnParams(orderId.ToString(), 250_000m);
        paramsDict["vnp_ResponseCode"] = "07"; // Suspected fraud
        var secureHash = VnPayTestHelper.Sign(paramsDict);
        paramsDict.Remove("vnp_SecureHash");

        var command = HandleVnPayIpnCommand.FromRequest(
            new VnPayIpnRequest { TxnRef = orderId.ToString(), SecureHash = secureHash, Parameters = paramsDict },
            $"VNPAY:{orderId}:{secureHash[..16]}");

        var result = await handler.HandleAsync(command, CancellationToken.None);

        // Should return success (acknowledge to gateway) but NOT change order state
        result.RspCode.Should().Be("00");
        result.Message.Should().Be("Confirm Success");

        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        finalOrder.Status.Should().Be(OrderStatus.Pending);
    }

    [Fact]
    public async Task MoMoIpn_ResultCodeNonZero_DoesNotChangeOrderState()
    {
        // Test: MoMo sends resultCode != "0" (e.g., "1005" = invalid partner, "9000" = error)
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"moMoNonZero_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var momo = CreateMoMoService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new MoMoIpnHandler(db, momo, stateMachine, NullLogger<MoMoIpnHandler>.Instance);

        // Build params with failure resultCode
        var ipnParams = MoMoTestHelper.BuildValidIpnParams(orderId.ToString(), "req-123", 250_000m);
        ipnParams["resultCode"] = "1005"; // Invalid partner
        var signature = MoMoTestHelper.SignIpn(ipnParams);
        ipnParams.Remove("signature");

        var command = HandleMoMoIpnCommand.FromRequest(
            new MoMoIpnRequest
            {
                OrderId = orderId.ToString(),
                Signature = signature,
                Body = JsonSerializer.Serialize(ipnParams),
                Parameters = ipnParams
            },
            $"MOMO:{orderId}:req-123:{signature[..16]}");

        var result = await handler.HandleAsync(command, CancellationToken.None);

        // Should acknowledge but NOT change order state
        result.ResultCode.Should().Be(0);
        result.Message.Should().Be("Confirm Success");

        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        finalOrder.Status.Should().Be(OrderStatus.Pending);
    }

    [Fact]
    public async Task VnPayIpn_InvalidSignature_LogsWebhookButDoesNotProcess()
    {
        // Test: Tampered signature should be logged (audit trail) but not process payment
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"vnPayInvalidSig_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var vnPay = CreateVnPayService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new VnPayIpnHandler(db, vnPay, stateMachine, NullLogger<VnPayIpnHandler>.Instance);

        // Build params with INVALID signature (tampered)
        var paramsDict = VnPayTestHelper.BuildValidIpnParams(orderId.ToString(), 250_000m);
        paramsDict["vnp_Amount"] = "99999999"; // Tamper amount AFTER signing
        var secureHash = paramsDict["vnp_SecureHash"]; // This is now invalid
        paramsDict.Remove("vnp_SecureHash");

        var command = HandleVnPayIpnCommand.FromRequest(
            new VnPayIpnRequest { TxnRef = orderId.ToString(), SecureHash = secureHash, Parameters = paramsDict },
            $"VNPAY:{orderId}:{secureHash[..16]}");

        var result = await handler.HandleAsync(command, CancellationToken.None);

        // Should reject
        result.RspCode.Should().Be("97");
        result.Message.Should().Contain("Invalid signature");

        // Webhook SHOULD be logged (audit trail)
        var webhookLog = await db.PaymentWebhookLogs.FirstOrDefaultAsync(w => w.TxnRef == orderId.ToString());
        webhookLog.Should().NotBeNull();
        webhookLog!.SignatureValid.Should().BeFalse();

        // Order unchanged
        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        finalOrder.Status.Should().Be(OrderStatus.Pending);
    }

    [Fact]
    public async Task VnPayIpn_ReservedButNotPaid_ConcurrentPayAndExpire_OnlyOneWins()
    {
        // Race: IPN arrives at same time as OrderExpiryWorker marks order Expired
        var orderId = Guid.NewGuid();
        var db = CreateDbContext($"vnPayRaceExpire_{Guid.NewGuid()}");
        CreateTestOrder(db, orderId);

        var vnPay = CreateVnPayService();
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);
        var handler = new VnPayIpnHandler(db, vnPay, stateMachine, NullLogger<VnPayIpnHandler>.Instance);

        var paramsDict = VnPayTestHelper.BuildValidIpnParams(orderId.ToString(), 250_000m);
        var secureHash = paramsDict["vnp_SecureHash"];
        paramsDict.Remove("vnp_SecureHash");

        var command = HandleVnPayIpnCommand.FromRequest(
            new VnPayIpnRequest { TxnRef = orderId.ToString(), SecureHash = secureHash, Parameters = paramsDict },
            $"VNPAY:{orderId}:{secureHash[..16]}");

        // ACT: Race IPN handler vs OrderExpiryWorker
        var ipnTask = handler.HandleAsync(command, CancellationToken.None);
        var expireTask = Task.Run(async () =>
        {
            // Small delay to increase race chance
            await Task.Delay(1);
            // Directly mark expired (simulating worker)
            var orderToExpire = await db.Orders.FirstAsync(o => o.Id == orderId);
            if (orderToExpire.Status == OrderStatus.Pending)
            {
                orderToExpire.MarkExpired();
                await db.SaveChangesAsync();
            }
        });

        await Task.WhenAll(ipnTask, expireTask);
        var result = await ipnTask;

        // One of them wins - verify final state is consistent
        var finalOrder = await db.Orders.FirstAsync(o => o.Id == orderId);
        
        // Either Paid (IPN won) or Expired (worker won) or PaidAfterExpiry (IPN arrived after expiry)
        finalOrder.Status.Should().BeOneOf(OrderStatus.Paid, OrderStatus.Expired, OrderStatus.PaidAfterExpiry);
        
        // No inconsistent state
        finalOrder.Status.Should().NotBe(OrderStatus.Pending, "Race should resolve to a final state");
    }

    [Fact]
    public async Task PaymentStateMachine_InvalidTransitions_ThrowsAppropriateErrors()
    {
        // Test all invalid state transitions in PaymentStateMachine
        var db = CreateDbContext($"stateMachine_{Guid.NewGuid()}");
        var (ticketingMock, eventsMock) = CreateMocks();
        var stateMachine = new PaymentStateMachine(db, ticketingMock.Object, eventsMock.Object, NullLogger<PaymentStateMachine>.Instance);

        var testCases = new[]
        {
            (OrderStatus.Cancelled, "cancelled"),
            (OrderStatus.Refunded, "Refunded"),
            (OrderStatus.Paid, "Already Paid"),
            (OrderStatus.PaidAfterExpiry, "Already PaidAfterExpiry")
        };

        foreach (var (status, expectedMessagePart) in testCases)
        {
            var orderId = Guid.NewGuid();
            var order = Order.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Test", "test@test.com", 100_000m);
            typeof(Ticketing.SharedKernel.BaseEntity<Guid>).GetProperty("Id")!.SetValue(order, orderId);
            order.AddItem(Guid.NewGuid(), "Standard", 100_000m, 1);
            
            // Set the status via reflection since MarkX methods validate
            typeof(Order).GetProperty("Status")!.SetValue(order, status);
            
            db.Orders.Add(order);
            await db.SaveChangesAsync();

            var result = await stateMachine.ProcessSuccessfulPaymentAsync(order, "VNPAY", "txn123", "{}", CancellationToken.None);
            
            result.Success.Should().BeFalse();
            result.Message.Should().Contain(expectedMessagePart);
        }
    }
}

/// <summary>
/// Test helper for VNPay - mirrors VnPayPaymentService.BuildValidIpnParams logic
/// </summary>
internal static class VnPayTestHelper
{
    public const string TmnCode = "DEMODTMB";
    public const string HashSecret = "DEMOHASHSECRET";

    public static string Sign(IReadOnlyDictionary<string, string?> data)
    {
        var queryString = string.Join("&", data
            .Where(kvp => !string.IsNullOrEmpty(kvp.Value))
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => $"{kvp.Key}={Encode(kvp.Value!)}"));

        using var hmac = new System.Security.Cryptography.HMACSHA512(System.Text.Encoding.ASCII.GetBytes(HashSecret));
        var hash = hmac.ComputeHash(System.Text.Encoding.ASCII.GetBytes(queryString));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Encode(string value)
    {
        return Uri.EscapeDataString(value).Replace("%20", "+");
    }

    public static Dictionary<string, string> BuildValidIpnParams(string txnRef, decimal amountVnd)
    {
        var data = new Dictionary<string, string>
        {
            ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = TmnCode,
            ["vnp_Amount"] = ((long)(amountVnd * 100)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["vnp_TxnRef"] = txnRef,
            ["vnp_OrderInfo"] = $"Ticketing order {txnRef}",
            ["vnp_OrderType"] = "other",
            ["vnp_CurrencyCode"] = "VND",
            ["vnp_BankCode"] = "NCB",
            ["vnp_PayDate"] = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture),
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "14000001"
        };

        data["vnp_SecureHash"] = Sign(data.Where(kvp => kvp.Key != "vnp_SecureHash").ToDictionary(k => k.Key, k => (string?)k.Value));
        return data;
    }
}

/// <summary>
/// Test helper for MoMo - mirrors MoMoPaymentService logic
/// </summary>
internal static class MoMoTestHelper
{
    public const string PartnerCode = "MOMOTEST";
    public const string AccessKey = "TESTACCESSKEY";
    public const string SecretKey = "TESTSECRETKEY";

    public static string SignIpn(IReadOnlyDictionary<string, string?> ipn)
    {
        string Get(string key) => ipn.TryGetValue(key, out var value) ? value ?? string.Empty : string.Empty;

        var rawString = $"{AccessKey}${Get("amount")}${Get("extraData")}${Get("message")}${Get("orderId")}" +
                        $"${Get("orderInfo")}${Get("payType")}${PartnerCode}${Get("requestId")}" +
                        $"${Get("responseTime")}${Get("resultCode")}${Get("transId")}";

        return HmacSha256Hex(rawString);
    }

    public static string HmacSha256Hex(string data)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(SecretKey));
        var hash = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(data));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static Dictionary<string, string> BuildValidIpnParams(string orderId, string requestId, decimal amountVnd)
    {
        var data = new Dictionary<string, string>
        {
            ["partnerCode"] = PartnerCode,
            ["orderId"] = orderId,
            ["requestId"] = requestId,
            ["amount"] = ((long)amountVnd).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["orderInfo"] = $"Ticketing order {orderId}",
            ["orderType"] = "momo_wallet",
            ["transId"] = "998877",
            ["resultCode"] = "0",
            ["message"] = "Success",
            ["payType"] = "web",
            ["responseTime"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["extraData"] = "",
        };

        data["signature"] = SignIpn(data.Where(kvp => kvp.Key != "signature").ToDictionary(k => k.Key, k => (string?)k.Value));
        return data;
    }
}