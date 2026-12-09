using System.Security.Claims;
using Events.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orders.Contracts;
using Orders.Internal.Application;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;
using Orders.Internal.PaymentServices;
using System.Text.Json;
using System.IO;

namespace Orders.Internal.Api;

internal sealed record CheckoutOrderRequest(
    Guid ReservationId,
    string? Name = null,
    string? Email = null,
    string? Phone = null);

internal sealed record CreateRefundBody(
    Guid OrderId,
    string Reason);

internal sealed record CreateVnPayPaymentInput(Guid OrderId, string? BankCode = null);

/// <summary>
/// Điểm vào duy nhất (public) của module Orders.
/// Đăng ký DI và map endpoints.
/// </summary>
public static class OrdersModule
{
    public static IServiceCollection AddOrdersModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddModuleDbContext<OrdersDbContext>(
            connectionStringName: "DefaultConnection",
            schema: OrdersDbContext.SchemaName,
            configuration: configuration);

        services.AddModuleValidators(typeof(OrdersModule).Assembly);

        services.AddScoped<IOrdersModuleApi, OrdersModuleApi>();
        services.AddHostedService<OrderExpiryWorker>();

        // Đăng ký cấu hình và dịch vụ thanh toán VNPay / MoMo
        var paymentSection = configuration.GetSection(PaymentOptions.SectionName);
        services.Configure<PaymentOptions>(paymentSection);
        services.Configure<VnPayOptions>(paymentSection.GetSection(nameof(PaymentOptions.VnPay)));
        services.Configure<MoMoOptions>(paymentSection.GetSection(nameof(PaymentOptions.MoMo)));
        services.AddScoped<VnPayPaymentService>();
        services.AddScoped<MoMoPaymentService>();

        return services;
    }

    public static IEndpointRouteBuilder MapOrdersEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/orders");

        // Bước 1: Tạo đơn hàng ở trạng thái Pending từ lượt giữ vé hợp lệ (yêu cầu đăng nhập)
        group.MapPost("/", CreateOrderAsync)
            .WithName("CreateOrder")
            .WithTags("Orders")
            .RequireAuthorization()
            .RequireRateLimiting("orders-checkout");

        // Lấy chi tiết đơn hàng phục vụ trang thanh toán mô phỏng
        group.MapGet("/{orderId:guid}", GetOrderDetailAsync)
            .WithName("GetOrderDetail")
            .WithTags("Orders")
            .RequireAuthorization();

        // Bước 2a: Xác nhận thanh toán mô phỏng 2 bước (chỉ chủ đơn, xác nhận giữ chỗ nguyên tử rồi mới phát hành vé)
        group.MapPost("/{orderId:guid}/confirm-mock", ConfirmMockOrderPaymentAsync)
            .WithName("ConfirmMockOrderPayment")
            .WithTags("Orders")
            .RequireAuthorization()
            .RequireRateLimiting("orders-checkout");

        // Bước 2b: Hủy đơn hàng đang chờ thanh toán và trả vé về kho
        group.MapPost("/{orderId:guid}/cancel", CancelPendingOrderAsync)
            .WithName("CancelPendingOrder")
            .WithTags("Orders")
            .RequireAuthorization();

        // GET /api/orders/organizer — Danh sách đơn hàng & trạng thái check-in thuộc các sự kiện của Organizer (FR-22)
        group.MapGet("/organizer", async (
            HttpContext context,
            OrdersDbContext db,
            IEventsModuleApi eventsApi,
            ITicketingModuleApi ticketingApi,
            Guid? eventId,
            string? status,
            string? search,
            CancellationToken ct) =>
        {
            var isAdmin = context.User.IsInRole("Admin");
            var subClaim = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ??
                           context.User.FindFirstValue("sub") ??
                           context.User.FindFirstValue("id");

            if (!Guid.TryParse(subClaim, out var currentUserId) || currentUserId == Guid.Empty)
            {
                return Results.Unauthorized();
            }

            Dictionary<Guid, EventBriefDto> eventsById;
            IQueryable<Order> ordersQuery = db.Orders
                .AsNoTracking()
                .Include(o => o.Items);

            if (!isAdmin)
            {
                var organizerEvents = await eventsApi.GetEventsByOrganizerAsync(currentUserId, ct);
                if (organizerEvents.Count == 0)
                {
                    return Results.Ok(Array.Empty<object>());
                }

                eventsById = organizerEvents.ToDictionary(e => e.Id);
                var ownedEventIds = eventsById.Keys.ToList();

                if (eventId.HasValue)
                {
                    if (!eventsById.ContainsKey(eventId.Value))
                    {
                        return Results.Forbid();
                    }
                    ordersQuery = ordersQuery.Where(o => o.EventId == eventId.Value);
                }
                else
                {
                    ordersQuery = ordersQuery.Where(o => ownedEventIds.Contains(o.EventId));
                }
            }
            else
            {
                eventsById = new Dictionary<Guid, EventBriefDto>();
                if (eventId.HasValue)
                {
                    ordersQuery = ordersQuery.Where(o => o.EventId == eventId.Value);
                }
            }

            if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                ordersQuery = ordersQuery.Where(o => o.Status == status);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var escapedSearch = search.Trim()
                    .Replace(@"\", @"\\", StringComparison.Ordinal)
                    .Replace("%", @"\%", StringComparison.Ordinal)
                    .Replace("_", @"\_", StringComparison.Ordinal);
                ordersQuery = ordersQuery.Where(o =>
                    EF.Functions.ILike(o.CustomerName, $"%{escapedSearch}%") ||
                    EF.Functions.ILike(o.CustomerEmail, $"%{escapedSearch}%"));
            }

            var orders = await ordersQuery
                .OrderByDescending(o => o.CreatedAt)
                .Take(200)
                .ToListAsync(ct);

            if (orders.Count == 0)
            {
                return Results.Ok(Array.Empty<object>());
            }

            if (isAdmin)
            {
                var eventIds = orders.Select(o => o.EventId).Distinct();
                var fetchedEvents = await eventsApi.GetEventsByIdsAsync(eventIds, ct);
                foreach (var kv in fetchedEvents)
                {
                    eventsById[kv.Key] = kv.Value;
                }
            }

            var orderIds = orders.Select(o => o.Id).ToList();
            var tickets = await ticketingApi.GetTicketsByOrderIdsAsync(orderIds, ct);
            var checkedInOrderIds = tickets
                .Where(t => string.Equals(t.Status, "Used", StringComparison.OrdinalIgnoreCase) || t.UsedAt.HasValue)
                .Select(t => t.OrderId)
                .ToHashSet();

            var response = orders.Select(o =>
            {
                eventsById.TryGetValue(o.EventId, out var ev);
                var firstItem = o.Items.FirstOrDefault();
                var totalQty = o.Items.Sum(i => i.Quantity);
                var tierLabel = o.Items.Count <= 1
                    ? (firstItem?.TicketTypeName ?? "Vé tiêu chuẩn")
                    : string.Join(", ", o.Items.Select(i => i.TicketTypeName).Distinct());

                var paymentStatus = MapPaymentStatus(o.Status);

                return new
                {
                    id = o.Id,
                    orderCode = $"ORD-{o.Id.ToString("N")[..8].ToUpperInvariant()}",
                    eventId = o.EventId,
                    eventTitle = ev?.Title ?? "Sự kiện",
                    buyerName = o.CustomerName,
                    buyerEmail = o.CustomerEmail,
                    tierName = tierLabel,
                    quantity = totalQty > 0 ? totalQty : 1,
                    totalAmount = o.TotalAmount,
                    paymentStatus,
                    rawStatus = o.Status,
                    checkInStatus = checkedInOrderIds.Contains(o.Id) ? "CheckedIn" : "NotCheckedIn",
                    createdAt = o.CreatedAt.ToString("O")
                };
            });

            return Results.Ok(response);
        })
        .WithName("GetOrganizerOrders")
        .WithTags("Orders")
        .RequireAuthorization(p => p.RequireRole("Organizer", "Admin"));

        var refundsGroup = app.MapGroup("/api/refunds");

        // POST /api/refunds — Khách hàng gửi yêu cầu hoàn tiền cho đơn hàng đã thanh toán
        refundsGroup.MapPost("/", async (
            HttpContext context,
            CreateRefundBody request,
            OrdersDbContext db,
            ITicketingModuleApi ticketingApi,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
            {
                return Results.Unauthorized();
            }

            if (request.OrderId == Guid.Empty)
            {
                return Results.BadRequest(new { error = "Mã đơn hàng không hợp lệ." });
            }

            var reason = request.Reason?.Trim() ?? string.Empty;
            if (reason.Length < 5 || reason.Length > 500)
            {
                return Results.BadRequest(new { error = "Lý do hoàn tiền phải từ 5 đến 500 ký tự." });
            }

            var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == request.OrderId, ct);
            if (order is null)
            {
                return Results.NotFound(new { error = "Không tìm thấy đơn hàng." });
            }

            if (order.CustomerId != currentUserId && !context.User.IsInRole("Admin"))
            {
                return Results.Forbid();
            }

            if (order.Status != OrderStatus.Paid && order.Status != OrderStatus.PaidAfterExpiry)
            {
                return Results.BadRequest(new { error = "Chỉ có thể yêu cầu hoàn tiền cho đơn hàng đã thanh toán." });
            }

            var tickets = await ticketingApi.GetTicketsByOrderIdsAsync([order.Id], ct);
            if (tickets.Any(t => string.Equals(t.Status, "Used", StringComparison.OrdinalIgnoreCase) || t.UsedAt.HasValue))
            {
                return Results.BadRequest(new { error = "Không thể hoàn tiền vì đơn hàng đã có vé được check-in." });
            }

            var hasActiveRefund = await db.RefundRequests.AnyAsync(
                r => r.OrderId == order.Id &&
                     (r.Status == RefundStatus.Pending ||
                      r.Status == RefundStatus.Approved ||
                      r.Status == RefundStatus.Refunded),
                ct);

            if (hasActiveRefund)
            {
                return Results.Conflict(new { error = "Đơn hàng này đã có yêu cầu hoàn tiền đang xử lý hoặc đã được duyệt." });
            }

            var payment = await db.Payments
                .Where(p => p.OrderId == order.Id)
                .OrderByDescending(p => p.Status == PaymentStatus.Succeeded)
                .ThenByDescending(p => p.CreatedAt)
                .FirstOrDefaultAsync(ct);

            if (payment is null)
            {
                return Results.BadRequest(new { error = "Không tìm thấy giao dịch thanh toán của đơn hàng." });
            }

            var refundRequest = RefundRequest.Create(order.Id, payment.Id, order.TotalAmount, reason);
            db.RefundRequests.Add(refundRequest);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (BaseDbContext.IsUniqueConstraintViolation(ex))
            {
                return Results.Conflict(new { error = "Đơn hàng này đã có yêu cầu hoàn tiền đang xử lý hoặc đã được duyệt." });
            }

            return Results.Created($"/api/refunds/{refundRequest.Id}", new
            {
                id = refundRequest.Id,
                orderId = refundRequest.OrderId,
                orderCode = FormatOrderCode(order.Id),
                amount = refundRequest.Amount,
                reason = refundRequest.Reason,
                status = MapUiRefundStatus(refundRequest.Status),
                rawStatus = refundRequest.Status,
                requestedAt = refundRequest.CreatedAt.ToString("O")
            });
        })
        .WithName("CreateRefundRequest")
        .WithTags("Refunds")
        .RequireAuthorization();

        // GET /api/refunds/mine — Danh sách yêu cầu hoàn tiền của khách hàng hiện tại
        refundsGroup.MapGet("/mine", async (
            HttpContext context,
            OrdersDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
            {
                return Results.Unauthorized();
            }

            var items = await db.RefundRequests
                .AsNoTracking()
                .Join(
                    db.Orders.AsNoTracking().Where(o => o.CustomerId == currentUserId),
                    r => r.OrderId,
                    o => o.Id,
                    (r, o) => new { Refund = r, Order = o })
                .OrderByDescending(x => x.Refund.CreatedAt)
                .Take(200)
                .ToListAsync(ct);

            var response = items.Select(x => new
            {
                id = x.Refund.Id,
                orderId = x.Refund.OrderId,
                orderCode = FormatOrderCode(x.Order.Id),
                amount = x.Refund.Amount,
                reason = x.Refund.Reason,
                status = MapUiRefundStatus(x.Refund.Status),
                rawStatus = x.Refund.Status,
                requestedAt = x.Refund.CreatedAt.ToString("O")
            });

            return Results.Ok(response);
        })
        .WithName("GetMyRefundRequests")
        .WithTags("Refunds")
        .RequireAuthorization();

        // GET /api/refunds/admin — Danh sách yêu cầu hoàn tiền cho Admin duyệt (ADR-0005)
        refundsGroup.MapGet("/admin", async (
            OrdersDbContext db,
            IEventsModuleApi eventsApi,
            string? status,
            CancellationToken ct) =>
        {
            IQueryable<RefundRequest> query = db.RefundRequests.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(status, RefundStatus.Approved, StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(r => r.Status == RefundStatus.Approved || r.Status == RefundStatus.Refunded);
                }
                else
                {
                    query = query.Where(r => r.Status == status);
                }
            }

            var joined = await query
                .Join(
                    db.Orders.AsNoTracking(),
                    r => r.OrderId,
                    o => o.Id,
                    (r, o) => new { Refund = r, Order = o })
                .OrderByDescending(x => x.Refund.CreatedAt)
                .Take(200)
                .ToListAsync(ct);

            if (joined.Count == 0)
            {
                return Results.Ok(Array.Empty<object>());
            }

            var eventIds = joined.Select(x => x.Order.EventId).Distinct();
            var eventsById = await eventsApi.GetEventsByIdsAsync(eventIds, ct);

            var response = joined.Select(x =>
            {
                eventsById.TryGetValue(x.Order.EventId, out var ev);
                return new
                {
                    id = x.Refund.Id,
                    orderId = x.Refund.OrderId,
                    orderCode = FormatOrderCode(x.Order.Id),
                    eventTitle = ev?.Title ?? "Sự kiện",
                    buyerName = x.Order.CustomerName,
                    buyerEmail = x.Order.CustomerEmail,
                    amount = x.Refund.Amount,
                    reason = x.Refund.Reason,
                    requestedAt = x.Refund.CreatedAt.ToString("O"),
                    status = MapUiRefundStatus(x.Refund.Status),
                    rawStatus = x.Refund.Status
                };
            });

            return Results.Ok(response);
        })
        .WithName("GetAdminRefundRequests")
        .WithTags("Refunds")
        .RequireAuthorization(p => p.RequireRole("Admin"));

        // POST /api/refunds/{id}/approve — Admin phê duyệt hoàn tiền, hủy vé và hoàn trả tồn kho
        refundsGroup.MapPost("/{id:guid}/approve", async (
            Guid id,
            HttpContext context,
            OrdersDbContext db,
            ITicketingModuleApi ticketingApi,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var adminUserId))
            {
                return Results.Unauthorized();
            }

            var refund = await db.RefundRequests.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (refund is null)
            {
                return Results.NotFound(new { error = "Không tìm thấy yêu cầu hoàn tiền." });
            }

            if (refund.Status != RefundStatus.Pending)
            {
                return Results.BadRequest(new { error = "Yêu cầu hoàn tiền này đã được xử lý trước đó." });
            }

            var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == refund.OrderId, ct);
            if (order is null)
            {
                return Results.NotFound(new { error = "Không tìm thấy đơn hàng liên quan." });
            }

            if (db.Database.IsRelational())
            {
                var claimed = await db.RefundRequests
                    .Where(r => r.Id == id && r.Status == RefundStatus.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, RefundStatus.Approved)
                        .SetProperty(r => r.ProcessedBy, adminUserId)
                        .SetProperty(r => r.ProcessedAt, DateTime.UtcNow)
                        .SetProperty(r => r.UpdatedAt, DateTime.UtcNow), ct);

                if (claimed != 1)
                {
                    return Results.Conflict(new { error = "Yêu cầu hoàn tiền này đã được xử lý bởi yêu cầu khác." });
                }
            }

            int cancelledTickets;
            try
            {
                cancelledTickets = await ticketingApi.CancelTicketsForOrderAsync(order.Id, ct);
            }
            catch (InvalidOperationException ex)
            {
                if (db.Database.IsRelational())
                {
                    await db.RefundRequests
                        .Where(r => r.Id == id && r.Status == RefundStatus.Approved)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(r => r.Status, RefundStatus.Pending)
                            .SetProperty(r => r.ProcessedBy, (Guid?)null)
                            .SetProperty(r => r.ProcessedAt, (DateTime?)null)
                            .SetProperty(r => r.UpdatedAt, DateTime.UtcNow), ct);
                }
                return Results.BadRequest(new { error = ex.Message });
            }

            if (db.Database.IsRelational())
            {
                await db.Entry(refund).ReloadAsync(ct);
                refund.MarkRefunded();
            }
            else
            {
                refund.Approve(adminUserId);
                refund.MarkRefunded();
            }

            if (order.Status == OrderStatus.Paid || order.Status == OrderStatus.PaidAfterExpiry)
            {
                order.MarkRefunded();
            }

            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                id = refund.Id,
                orderId = order.Id,
                orderCode = FormatOrderCode(order.Id),
                status = MapUiRefundStatus(refund.Status),
                rawStatus = refund.Status,
                orderStatus = order.Status,
                cancelledTickets
            });
        })
        .WithName("ApproveRefundRequest")
        .WithTags("Refunds")
        .RequireAuthorization(p => p.RequireRole("Admin"));

        // POST /api/refunds/{id}/reject — Admin từ chối yêu cầu hoàn tiền
        refundsGroup.MapPost("/{id:guid}/reject", async (
            Guid id,
            HttpContext context,
            OrdersDbContext db,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var adminUserId))
            {
                return Results.Unauthorized();
            }

            var refund = await db.RefundRequests.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (refund is null)
            {
                return Results.NotFound(new { error = "Không tìm thấy yêu cầu hoàn tiền." });
            }

            if (refund.Status != RefundStatus.Pending)
            {
                return Results.BadRequest(new { error = "Yêu cầu hoàn tiền này đã được xử lý trước đó." });
            }

            refund.Reject(adminUserId);
            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                id = refund.Id,
                orderId = refund.OrderId,
                orderCode = FormatOrderCode(refund.OrderId),
                status = MapUiRefundStatus(refund.Status),
                rawStatus = refund.Status
            });
        })
        .WithName("RejectRefundRequest")
        .WithTags("Refunds")
        .RequireAuthorization(p => p.RequireRole("Admin"));

        // ───────────────────────────────────────────────
        // Thanh toán VNPay & MoMo
        // ───────────────────────────────────────────────
        var paymentsGroup = app.MapGroup("/api/payments");

        // VNPay: Tạo URL thanh toán cho đơn hàng Pending
        paymentsGroup.MapPost("/vnpay/create", async (
            HttpContext context,
            CreateVnPayPaymentInput input,
            VnPayPaymentService vnpay,
            IOptions<VnPayOptions> vnPayOptions,
            OrdersDbContext db,
            ITicketingModuleApi ticketingApi,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
                return Results.Unauthorized();

            var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == input.OrderId, ct);
            if (order is null)
                return Results.NotFound(new { error = "Không tìm thấy đơn hàng." });

            if (order.CustomerId != currentUserId && !context.User.IsInRole("Admin"))
                return Results.Forbid();

            if (order.Status != OrderStatus.Pending)
                return Results.Conflict(new { error = "Đơn hàng không ở trạng thái chờ thanh toán." });

            var reservation = await ticketingApi.GetReservationAsync(order.ReservationId, ct);
            if (reservation is null || reservation.ExpiresAtUtc <= DateTime.UtcNow)
                return Results.Conflict(new { error = "Lượt giữ vé đã hết hạn." });

            var apiBaseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
            var vnPayOpts = vnPayOptions.Value;
            var returnUrl = string.IsNullOrWhiteSpace(vnPayOpts.ReturnUrl) ? $"{apiBaseUrl}/api/payments/vnpay/return" : vnPayOpts.ReturnUrl;
            var ipnUrl = string.IsNullOrWhiteSpace(vnPayOpts.IpvUrl) ? $"{apiBaseUrl}/api/payments/vnpay/ipn" : vnPayOpts.IpvUrl;

            var paymentUrl = vnpay.CreatePaymentUrl(
                txnRef: order.Id.ToString("N"),
                amountVnd: order.TotalAmount,
                orderInfo: $"Thanh toán đơn {FormatOrderCode(order.Id)} - {order.CustomerName}",
                returnUrl: returnUrl,
                ipnUrl: ipnUrl,
                bankCode: input.BankCode);

            return Results.Ok(new { paymentUrl });
        })
        .WithName("CreateVnPayPayment")
        .WithTags("Payments")
        .RequireAuthorization()
        .RequireRateLimiting("orders-checkout");

        // VNPay: IPN (Instant Payment Notification) - VNPay gọi về endpoint này
        paymentsGroup.MapPost("/vnpay/ipn", async (
            HttpContext context,
            VnPayPaymentService vnpay,
            OrdersDbContext db,
            ITicketingModuleApi ticketingApi,
            IEventsModuleApi eventsApi,
            CancellationToken ct) =>
        {
            var query = context.Request.Query;
            var paramsDict = query.ToDictionary(k => k.Key, v => v.Value.ToString());
            
            var secureHash = paramsDict.GetValueOrDefault("vnp_SecureHash", "");
            if (!vnpay.VerifyIpnSignature(paramsDict, secureHash))
            {
                return Results.Json(new { RspCode = "97", Message = "Invalid signature" }, statusCode: 200);
            }

            var txnRef = paramsDict.GetValueOrDefault("vnp_TxnRef", "");
            if (!Guid.TryParse(txnRef, out var orderId))
            {
                return Results.Json(new { RspCode = "01", Message = "Order not found" }, statusCode: 200);
            }

            var responseCode = VnPayPaymentService.GetResponseCode(paramsDict);
            var amountVnd = VnPayPaymentService.GetAmountVnd(paramsDict);
            var providerTxnNo = VnPayPaymentService.GetTransactionNo(paramsDict);

            var order = await db.Orders
                .Include(o => o.Items)
                .FirstOrDefaultAsync(o => o.Id == orderId, ct);
            
            if (order is null)
            {
                return Results.Json(new { RspCode = "01", Message = "Order not found" }, statusCode: 200);
            }

            // Ghi log webhook
            var webhookLog = PaymentWebhookLog.Create("VNPAY", txnRef,
                JsonSerializer.Serialize(paramsDict), true);
            db.PaymentWebhookLogs.Add(webhookLog);

            if (!string.Equals(responseCode, "00", StringComparison.OrdinalIgnoreCase))
            {
                await db.SaveChangesAsync(ct);
                return Results.Json(new { RspCode = "00", Message = "Confirm Success" }, statusCode: 200);
            }

            if (amountVnd != order.TotalAmount)
            {
                return Results.Json(new { RspCode = "04", Message = "Invalid amount" }, statusCode: 200);
            }

            // Xử lý theo trạng thái đơn hàng
            if (order.Status == OrderStatus.Pending)
            {
                var confirmed = await ticketingApi.ConfirmReservationAsync(order.ReservationId, order.CustomerId, ct);
                if (!confirmed)
                {
                    order.MarkExpired();
                    await db.SaveChangesAsync(ct);
                    return Results.Json(new { RspCode = "99", Message = "Reservation expired" }, statusCode: 200);
                }

                order.MarkPaid();

                var payment = Payment.Create(order.Id, "VNPAY", txnRef, order.TotalAmount);
                payment.MarkSucceeded(providerTxnNo, JsonSerializer.Serialize(paramsDict));
                db.Payments.Add(payment);

                await db.SaveChangesAsync(ct);

                var eventInfo = await eventsApi.GetEventByIdAsync(order.EventId, ct);
                var eventTitle = !string.IsNullOrWhiteSpace(eventInfo?.Title) ? eventInfo.Title : "Sự kiện";

                foreach (var item in order.Items)
                {
                    await ticketingApi.IssueTicketsForOrderAsync(
                        order.Id, order.EventId, order.CustomerId, order.CustomerEmail, order.CustomerName,
                        eventTitle, item.TicketTypeId, item.TicketTypeName, item.UnitPrice, item.Quantity, ct);
                }
            }
            else if (order.Status == OrderStatus.Expired)
            {
                // ADR-0003: Thanh toán sau khi đơn đã Expired -> PaidAfterExpiry + auto RefundRequest
                order.MarkPaidAfterExpiry();

                var payment = Payment.Create(order.Id, "VNPAY", txnRef, order.TotalAmount);
                payment.MarkSucceeded(providerTxnNo, JsonSerializer.Serialize(paramsDict));
                db.Payments.Add(payment);

                var refund = RefundRequest.Create(order.Id, payment.Id, order.TotalAmount, "Thanh toán sau khi đơn hết hạn - tự động hoàn tiền");
                db.RefundRequests.Add(refund);

                await db.SaveChangesAsync(ct);
            }
            // Cancelled: idempotent gate - swallow late capture, keep Cancelled

            await db.SaveChangesAsync(ct);
            return Results.Json(new { RspCode = "00", Message = "Confirm Success" }, statusCode: 200);
        })
        .WithName("VnPayIpn")
        .WithTags("Payments")
        .AllowAnonymous(); // VNPay callback không có JWT

        // VNPay: Return URL (browser redirect sau khi khách thanh toán xong)
        paymentsGroup.MapGet("/vnpay/return", async (
            HttpContext context,
            VnPayPaymentService vnpay,
            OrdersDbContext db) =>
        {
            var query = context.Request.Query;
            var paramsDict = query.ToDictionary(k => k.Key, v => v.Value.ToString());
            
           var secureHash = paramsDict.GetValueOrDefault("vnp_SecureHash", "");
           var isValid = vnpay.VerifyIpnSignature(paramsDict, secureHash);

           var responseCode = paramsDict.GetValueOrDefault("vnp_ResponseCode", "");
           var txnRef = paramsDict.GetValueOrDefault("vnp_TxnRef", "");

            var statusText = (isValid && responseCode == "00") ? "success" : "failed";
            var redirectUrl = $"/payment/return?status={statusText}&order={txnRef}";
            return Results.Redirect(redirectUrl);
        })
        .WithName("VnPayReturn")
        .WithTags("Payments")
        .AllowAnonymous();

        // MoMo: Tạo yêu cầu thanh toán
        paymentsGroup.MapPost("/momo/create", async (
            HttpContext context,
            Guid orderId,
            MoMoPaymentService momo,
            IOptions<MoMoOptions> momoOptions,
            OrdersDbContext db,
            ITicketingModuleApi ticketingApi,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
                return Results.Unauthorized();

            var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct);
            if (order is null)
                return Results.NotFound(new { error = "Không tìm thấy đơn hàng." });

            if (order.CustomerId != currentUserId && !context.User.IsInRole("Admin"))
                return Results.Forbid();

            if (order.Status != OrderStatus.Pending)
                return Results.Conflict(new { error = "Đơn hàng không ở trạng thái chờ thanh toán." });

            var reservation = await ticketingApi.GetReservationAsync(order.ReservationId, ct);
            if (reservation is null || reservation.ExpiresAtUtc <= DateTime.UtcNow)
                return Results.Conflict(new { error = "Lượt giữ vé đã hết hạn." });

            var apiBaseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
            var momoOpts = momoOptions.Value;
            var redirectUrl = string.IsNullOrWhiteSpace(momoOpts.ReturnUrl) ? $"{apiBaseUrl}/api/payments/momo/return" : momoOpts.ReturnUrl;
            var notifyUrl = string.IsNullOrWhiteSpace(momoOpts.NotifyUrl) ? $"{apiBaseUrl}/api/payments/momo/ipn" : momoOpts.NotifyUrl;

            var result = momo.CreatePayment(
                orderId: order.Id.ToString("N"),
                amountVnd: order.TotalAmount,
                orderInfo: $"Thanh toán đơn {FormatOrderCode(order.Id)} - {order.CustomerName}",
                redirectUrl: redirectUrl,
                returnUrl: redirectUrl,
                notifyUrl: notifyUrl);

            // Lưu requestId để verify IPN sau
            return Results.Ok(new 
            {
                payUrl = result.CreateUrl, // sẽ POST body này tới MoMo endpoint
                orderId = result.OrderId,
                requestId = result.RequestId,
                amount = result.Amount,
                signature = result.Signature,
                fields = result.FormFields
            });
        })
        .WithName("CreateMoMoPayment")
        .WithTags("Payments")
        .RequireAuthorization()
        .RequireRateLimiting("orders-checkout");

        // MoMo: IPN (Instant Payment Notification)
        paymentsGroup.MapPost("/momo/ipn", async (
            HttpContext context,
            MoMoPaymentService momo,
            OrdersDbContext db,
            ITicketingModuleApi ticketingApi,
            IEventsModuleApi eventsApi,
            CancellationToken ct) =>
        {
           using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(ct);

           // Parse JSON body từ MoMo (giữ raw value để tính chữ ký đúng)
            var paramsDict = MoMoPaymentService.ParseIpnJson(body);

            var signature = paramsDict.GetValueOrDefault("signature", "");
            if (!momo.VerifyIpnSignature(paramsDict, signature))
            {
                return Results.Ok(new { resultCode = -1, message = "Invalid signature" });
            }

            var orderIdStr = paramsDict.GetValueOrDefault("orderId", "");
            if (!Guid.TryParse(orderIdStr, out var orderId))
            {
                return Results.Ok(new { resultCode = -1, message = "Order not found" });
            }

            var responseCode = MoMoPaymentService.GetResponseCode(paramsDict);
            var amountVnd = MoMoPaymentService.GetAmountVnd(paramsDict);
            var providerTxnNo = MoMoPaymentService.GetTransactionNo(paramsDict);
            var momoRequestId = paramsDict.GetValueOrDefault("requestId", "");

            var order = await db.Orders
                .Include(o => o.Items)
                .FirstOrDefaultAsync(o => o.Id == orderId, ct);
            
            if (order is null)
            {
                return Results.Ok(new { resultCode = -1, message = "Order not found" });
            }

            // Ghi log webhook
            var webhookLog = PaymentWebhookLog.Create("MOMO", orderIdStr, body, true);
            db.PaymentWebhookLogs.Add(webhookLog);

            if (!string.Equals(responseCode, "0", StringComparison.OrdinalIgnoreCase))
            {
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { resultCode = 0, message = "Confirm Success" });
            }

            if (amountVnd != order.TotalAmount)
            {
                return Results.Ok(new { resultCode = -1, message = "Invalid amount" });
            }

            // Xử lý theo trạng thái đơn hàng (tương tự VNPay)
            if (order.Status == OrderStatus.Pending)
            {
                var confirmed = await ticketingApi.ConfirmReservationAsync(order.ReservationId, order.CustomerId, ct);
                if (!confirmed)
                {
                    order.MarkExpired();
                    await db.SaveChangesAsync(ct);
                    return Results.Ok(new { resultCode = -1, message = "Reservation expired" });
                }

                order.MarkPaid();

                var payment = Payment.Create(order.Id, "MOMO", momoRequestId.Length > 0 ? momoRequestId : orderIdStr, order.TotalAmount);
                payment.MarkSucceeded(providerTxnNo, body);
                db.Payments.Add(payment);

                await db.SaveChangesAsync(ct);

                var eventInfo = await eventsApi.GetEventByIdAsync(order.EventId, ct);
                var eventTitle = !string.IsNullOrWhiteSpace(eventInfo?.Title) ? eventInfo.Title : "Sự kiện";

                foreach (var item in order.Items)
                {
                    await ticketingApi.IssueTicketsForOrderAsync(
                        order.Id, order.EventId, order.CustomerId, order.CustomerEmail, order.CustomerName,
                        eventTitle, item.TicketTypeId, item.TicketTypeName, item.UnitPrice, item.Quantity, ct);
                }
            }
            else if (order.Status == OrderStatus.Expired)
            {
                order.MarkPaidAfterExpiry();

                var payment = Payment.Create(order.Id, "MOMO", momoRequestId.Length > 0 ? momoRequestId : orderIdStr, order.TotalAmount);
                payment.MarkSucceeded(providerTxnNo, body);
                db.Payments.Add(payment);

                var refund = RefundRequest.Create(order.Id, payment.Id, order.TotalAmount, "Thanh toán sau khi đơn hết hạn - tự động hoàn tiền");
                db.RefundRequests.Add(refund);

                await db.SaveChangesAsync(ct);
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(new { resultCode = 0, message = "Confirm Success" });
        })
        .WithName("MoMoIpn")
        .WithTags("Payments")
        .AllowAnonymous();

       // MoMo: Return URL (redirect từ MoMo app)
       paymentsGroup.MapGet("/momo/return", (
           HttpContext context) =>
       {
          var query = context.Request.Query;
           var queryDict = query.ToDictionary(k => k.Key, v => v.Value.ToString());
           var resultCode = queryDict.GetValueOrDefault("resultCode", "");
           var orderId = queryDict.GetValueOrDefault("orderId", "");

           var statusText = (resultCode == "0") ? "success" : "failed";
            var redirectUrl = $"/payment/return?status={statusText}&order={orderId}";
            return Results.Redirect(redirectUrl);
        })
        .WithName("MoMoReturn")
        .WithTags("Payments")
        .AllowAnonymous();

        // ───────────────────────────────────────────────
        // Admin: Webhook log dashboard
        // ───────────────────────────────────────────────
        paymentsGroup.MapGet("/admin/webhooks", async (
            OrdersDbContext db,
            string? provider,
            int limit,
            CancellationToken ct) =>
        {
            var query = db.PaymentWebhookLogs.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(provider))
                query = query.Where(w => string.Equals(w.Provider, provider, StringComparison.OrdinalIgnoreCase));

            var logs = await query
                .OrderByDescending(w => w.ReceivedAt)
                .Take(Math.Min(limit <= 0 ? 50 : limit, 200))
                .Select(w => new
                {
                    w.Id,
                    w.Provider,
                    w.TxnRef,
                    w.SignatureValid,
                    w.ReceivedAt,
                    payloadLength = w.Payload.Length
                })
                .ToListAsync(ct);

            return Results.Ok(logs);
        })
        .WithName("ListPaymentWebhookLogs")
        .WithTags("Admin")
        .RequireAuthorization(p => p.RequireRole("Admin"));

        paymentsGroup.MapGet("/admin/webhooks/{id:guid}", async (
            Guid id,
            OrdersDbContext db,
            CancellationToken ct) =>
        {
            var log = await db.PaymentWebhookLogs.AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == id, ct);
            if (log is null)
                return Results.NotFound();
            return Results.Ok(new
            {
                log.Id,
                log.Provider,
                log.TxnRef,
                log.SignatureValid,
                log.ReceivedAt,
                log.Payload
            });
        })
        .WithName("GetPaymentWebhookLog")
        .WithTags("Admin")
        .RequireAuthorization(p => p.RequireRole("Admin"));

        return app;
    }

    internal static async Task<IResult> CreateOrderAsync(
        HttpContext context,
        CheckoutOrderRequest request,
        OrdersDbContext db,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        if (request.ReservationId == Guid.Empty)
        {
            return Results.BadRequest(new { error = "Mã lượt giữ vé không hợp lệ." });
        }

        var existingOrder = await db.Orders
            .FirstOrDefaultAsync(o => o.ReservationId == request.ReservationId, ct);

        if (existingOrder is not null)
        {
            if (existingOrder.CustomerId != currentUserId && !context.User.IsInRole("Admin"))
            {
                return Results.Forbid();
            }

            if (existingOrder.Status != OrderStatus.Cancelled && existingOrder.Status != OrderStatus.Expired)
            {
                var existingPaymentUrl = existingOrder.Status == OrderStatus.Paid
                    ? $"/payment/return?status=success&order={existingOrder.Id}"
                    : $"/checkout/payment?orderId={existingOrder.Id}";

                return Results.Ok(new
                {
                    orderId = existingOrder.Id,
                    orderCode = FormatOrderCode(existingOrder.Id),
                    reservationId = existingOrder.ReservationId,
                    totalAmount = existingOrder.TotalAmount,
                    status = existingOrder.Status,
                    paymentUrl = existingPaymentUrl
                });
            }
        }

        var reservation = await ticketingApi.GetReservationAsync(request.ReservationId, ct);
        if (reservation is null)
        {
            return Results.BadRequest(new { error = "Không tìm thấy lượt giữ vé hoặc đã hết hạn." });
        }

        if (reservation.CustomerId != currentUserId)
        {
            return Results.Forbid();
        }

        if (!string.Equals(reservation.Status, "Active", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(reservation.Status, "PaymentPending", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new { error = "Lượt giữ vé không còn hiệu lực để thanh toán." });
        }

        if (reservation.ExpiresAtUtc <= DateTime.UtcNow)
        {
            return Results.Conflict(new { error = "Lượt giữ vé đã hết hạn. Vui lòng chọn vé lại." });
        }

        var claimEmail = context.User.FindFirstValue(ClaimTypes.Email) ??
                         context.User.FindFirstValue("email");
        var customerEmail = !string.IsNullOrWhiteSpace(request.Email)
            ? request.Email.Trim()
            : claimEmail;

        if (string.IsNullOrWhiteSpace(customerEmail))
        {
            return Results.BadRequest(new { error = "Vui lòng cung cấp email nhận vé." });
        }

        var claimName = context.User.FindFirstValue(ClaimTypes.Name) ??
                        context.User.FindFirstValue("name");
        var customerName = !string.IsNullOrWhiteSpace(request.Name)
            ? request.Name.Trim()
            : (!string.IsNullOrWhiteSpace(claimName) ? claimName.Trim() : "Khách Hàng");

        var totalAmount = reservation.Quantity * reservation.UnitPrice;
        var ticketTypes = await ticketingApi.GetTypesAsync(reservation.EventId, ct);
        var ticketTypeName = ticketTypes.FirstOrDefault(t => t.Id == reservation.TicketTypeId)?.Name ?? "Vé tiêu chuẩn";

        await ticketingApi.MarkPaymentPendingAsync(reservation.Id, currentUserId, ct);

        var order = Order.Create(
            currentUserId,
            reservation.EventId,
            reservation.Id,
            customerName,
            customerEmail,
            totalAmount);

        order.AddItem(reservation.TicketTypeId, ticketTypeName, reservation.UnitPrice, reservation.Quantity);
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            orderId = order.Id,
            orderCode = FormatOrderCode(order.Id),
            reservationId = order.ReservationId,
            totalAmount = order.TotalAmount,
            status = order.Status,
            paymentUrl = $"/checkout/payment?orderId={order.Id}"
        });
    }

    internal static async Task<IResult> GetOrderDetailAsync(
        Guid orderId,
        HttpContext context,
        OrdersDbContext db,
        ITicketingModuleApi ticketingApi,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var order = await db.Orders
            .AsNoTracking()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
        {
            return Results.NotFound(new { error = "Không tìm thấy đơn hàng." });
        }

        if (order.CustomerId != currentUserId && !context.User.IsInRole("Admin"))
        {
            return Results.Forbid();
        }

        var reservation = await ticketingApi.GetReservationAsync(order.ReservationId, ct);
        var eventInfo = await eventsApi.GetEventByIdAsync(order.EventId, ct);

        return Results.Ok(new
        {
            orderId = order.Id,
            orderCode = FormatOrderCode(order.Id),
            eventId = order.EventId,
            eventTitle = !string.IsNullOrWhiteSpace(eventInfo?.Title) ? eventInfo.Title : "Sự kiện",
            customerName = order.CustomerName,
            customerEmail = order.CustomerEmail,
            reservationId = order.ReservationId,
            totalAmount = order.TotalAmount,
            currency = order.Currency,
            status = order.Status,
            expiresAt = reservation?.ExpiresAtUtc,
            items = order.Items.Select(i => new
            {
                ticketTypeId = i.TicketTypeId,
                ticketTypeName = i.TicketTypeName,
                unitPrice = i.UnitPrice,
                quantity = i.Quantity
            })
        });
    }

    internal static async Task<IResult> ConfirmMockOrderPaymentAsync(
        Guid orderId,
        HttpContext context,
        IConfiguration configuration,
        OrdersDbContext db,
        ITicketingModuleApi ticketingApi,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        var paymentMode = configuration["Payment:Mode"];
        if (!string.Equals(paymentMode, "Simulated", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(
                title: "Payment Mode Disabled",
                detail: "Chế độ thanh toán mô phỏng hiện không được bật trên môi trường này.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var order = await db.Orders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
        {
            return Results.NotFound(new { error = "Không tìm thấy đơn hàng." });
        }

        if (order.CustomerId != currentUserId)
        {
            return Results.Forbid();
        }

        if (order.Status == OrderStatus.Paid)
        {
            return Results.Ok(new
            {
                orderId = order.Id,
                orderCode = FormatOrderCode(order.Id),
                status = OrderStatus.Paid,
                redirectUrl = $"/payment/return?status=success&order={order.Id}"
            });
        }

        if (order.Status != OrderStatus.Pending)
        {
            return Results.Conflict(new { error = "Đơn hàng không ở trạng thái chờ thanh toán." });
        }

        var confirmed = await ticketingApi.ConfirmReservationAsync(order.ReservationId, currentUserId, ct);
        if (!confirmed)
        {
            order.MarkExpired();
            await db.SaveChangesAsync(ct);
            return Results.Conflict(new { error = "Lượt giữ vé đã hết hạn hoặc đã bị hủy. Vui lòng đặt vé lại." });
        }

        order.MarkPaid();

        var payment = Payment.Create(order.Id, "SimulatedPay", Guid.NewGuid().ToString("N"), order.TotalAmount);
        payment.MarkSucceeded("SIM-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), "{}");
        db.Payments.Add(payment);

        await db.SaveChangesAsync(ct);

        var eventInfo = await eventsApi.GetEventByIdAsync(order.EventId, ct);
        var eventTitle = !string.IsNullOrWhiteSpace(eventInfo?.Title) ? eventInfo.Title : "Sự kiện";

        foreach (var item in order.Items)
        {
            await ticketingApi.IssueTicketsForOrderAsync(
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

        return Results.Ok(new
        {
            orderId = order.Id,
            orderCode = FormatOrderCode(order.Id),
            status = OrderStatus.Paid,
            redirectUrl = $"/payment/return?status=success&order={order.Id}"
        });
    }

    internal static async Task<IResult> CancelPendingOrderAsync(
        Guid orderId,
        HttpContext context,
        OrdersDbContext db,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null)
        {
            return Results.NotFound(new { error = "Không tìm thấy đơn hàng." });
        }

        if (order.CustomerId != currentUserId && !context.User.IsInRole("Admin"))
        {
            return Results.Forbid();
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return Results.Ok(new
            {
                orderId = order.Id,
                status = order.Status,
                redirectUrl = $"/payment/return?status=failed&order={order.Id}"
            });
        }

        if (order.Status != OrderStatus.Pending)
        {
            return Results.Conflict(new { error = "Chỉ có thể hủy đơn hàng đang chờ thanh toán." });
        }

        order.Cancel();
        await db.SaveChangesAsync(ct);

        await ticketingApi.ReleaseAsync(order.ReservationId, order.CustomerId, ct);

        return Results.Ok(new
        {
            orderId = order.Id,
            status = order.Status,
            redirectUrl = $"/payment/return?status=failed&order={order.Id}"
        });
    }

    private static bool TryGetCurrentUserId(ClaimsPrincipal user, out Guid userId)
    {
        var subClaim = user.FindFirstValue(ClaimTypes.NameIdentifier) ??
                       user.FindFirstValue("sub") ??
                       user.FindFirstValue("id");

        return Guid.TryParse(subClaim, out userId) && userId != Guid.Empty;
    }

    private static string FormatOrderCode(Guid orderId) =>
        $"ORD-{orderId.ToString("N")[..8].ToUpperInvariant()}";

    private static string MapUiRefundStatus(string rawStatus) => rawStatus switch
    {
        RefundStatus.Refunded => RefundStatus.Approved,
        _ => rawStatus
    };

    internal static string MapPaymentStatus(string orderStatus) => orderStatus switch
    {
        OrderStatus.Paid => "Paid",
        OrderStatus.Refunded => "Refunded",
        OrderStatus.PaidAfterExpiry => "Refunded",
        OrderStatus.Expired => "Expired",
        OrderStatus.Cancelled => "Cancelled",
        _ => "Pending"
    };
}
