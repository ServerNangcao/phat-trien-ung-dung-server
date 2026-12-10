using System.Security.Claims;
using Events.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orders.Contracts;
using Orders.Internal.Application;
using Orders.Internal.Application.Payment.Commands;
using Orders.Internal.Application.Payment.Dtos;
using Orders.Internal.Application.Payment.Handlers;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;
using Orders.Internal.PaymentServices;
using System.Text.Json;
using System.IO;
using Orders.Internal.Application.Payment;
using System.Threading.RateLimiting;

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
/// Response DTOs for OpenAPI documentation (Plan 07).
/// </summary>
internal sealed record CreateVnPayPaymentResponse(string PaymentUrl);
internal sealed record CreateMoMoPaymentResponse(string PayUrl, string OrderId, string RequestId, long Amount, string Signature, Dictionary<string, string> Fields);
internal sealed record IpnResponse(string RspCode, string Message);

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
        services.AddHostedService<WebhookRetentionWorker>();

        // Đăng ký cấu hình và dịch vụ thanh toán VNPay / MoMo
        var paymentSection = configuration.GetSection(PaymentOptions.SectionName);
        services.Configure<PaymentOptions>(paymentSection);
        services.Configure<VnPayOptions>(paymentSection.GetSection(nameof(PaymentOptions.VnPay)));
        services.Configure<MoMoOptions>(paymentSection.GetSection(nameof(PaymentOptions.MoMo)));
        services.AddScoped<VnPayPaymentService>();
        services.AddScoped<MoMoPaymentService>();

        // Đăng ký Payment Handlers (Application layer)
        services.AddScoped<VnPayIpnHandler>();
        services.AddScoped<MoMoIpnHandler>();
        services.AddScoped<VnPayCreateHandler>();
        services.AddScoped<MoMoCreateHandler>();

        // Centralized Payment State Machine (Plan 03)
        services.AddScoped<PaymentStateMachine>();

        // Rate limiting for admin webhook endpoints (Plan 05)
        services.AddRateLimiter(options =>
        {
            options.AddPolicy("admin-webhooks", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 100,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 10
                    }));
        });

        // Payment health check (Plan 09)
        services.AddHealthChecks()
            .AddCheck<PaymentHealthCheck>("payments", tags: new[] { "payments", "ready" });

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

        // GET /api/orders/customer/{customerId} — Danh sách đơn hàng của khách hàng (có phân trang, lọc, tìm kiếm)
        group.MapGet("/customer/{customerId:guid}", async (
            Guid customerId,
            HttpContext context,
            OrdersDbContext db,
            string? status,
            string? search,
            int page,
            int pageSize,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
            {
                return Results.Unauthorized();
            }

            // Chỉ cho phép xem đơn hàng của chính mình hoặc Admin
            if (customerId != currentUserId && !context.User.IsInRole("Admin"))
            {
                return Results.Forbid();
            }

            if (page <= 0) page = 1;
            if (pageSize <= 0 || pageSize > 100) pageSize = 20;

            IQueryable<Order> ordersQuery = db.Orders
                .AsNoTracking()
                .Where(o => o.CustomerId == customerId)
                .Include(o => o.Items);

            if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                ordersQuery = ordersQuery.Where(o => o.Status == status);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var escapedSearch = search.Trim()
                    .Replace(@"\\", @"\\\\", StringComparison.Ordinal)
                    .Replace("%", @"\\%", StringComparison.Ordinal)
                    .Replace("_", @"\\_", StringComparison.Ordinal);
                ordersQuery = ordersQuery.Where(o =>
                    EF.Functions.ILike(o.CustomerName, $"%{escapedSearch}%") ||
                    EF.Functions.ILike(o.CustomerEmail, $"%{escapedSearch}%"));
            }

            var totalCount = await ordersQuery.CountAsync(ct);
            var totalPages = (int)Math.Ceiling((double)totalCount / pageSize);

            var orders = await ordersQuery
                .OrderByDescending(o => o.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            var items = orders.Select(o => new
            {
                o.Id,
                o.ReservationId,
                o.TotalAmount,
                o.Status,
                o.CreatedAt,
                o.CustomerName,
                o.CustomerEmail
            });

            return Results.Ok(new
            {
                items,
                totalCount,
                page,
                pageSize,
                totalPages
            });
        })
        .WithName("GetCustomerOrders")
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
            VnPayCreateHandler handler,
            IOptions<VnPayOptions> vnPayOptions,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
                return Results.Unauthorized();

            var apiBaseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
            var vnPayOpts = vnPayOptions.Value;
            var returnUrl = string.IsNullOrWhiteSpace(vnPayOpts.ReturnUrl) ? $"{apiBaseUrl}/api/payments/vnpay/return" : vnPayOpts.ReturnUrl;
            var ipnUrl = string.IsNullOrWhiteSpace(vnPayOpts.IpvUrl) ? $"{apiBaseUrl}/api/payments/vnpay/ipn" : vnPayOpts.IpvUrl;

            try
            {
                var command = CreateVnPayPaymentCommand.FromRequest(
                    new CreateVnPayPaymentRequest { OrderId = input.OrderId, BankCode = input.BankCode },
                    returnUrl, ipnUrl, currentUserId.ToString());
                var result = await handler.HandleAsync(command, ct);
                return Results.Ok(new { paymentUrl = result.PaymentUrl });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Problem(title: "Payment Error", detail: ex.Message, statusCode: 500);
            }
        })
        .WithName("CreateVnPayPayment")
        .WithTags("Payments")
        .RequireAuthorization()
        .RequireRateLimiting("orders-checkout")
        .WithOpenApi(op => new(op)
        {
            Summary = "Create VNPay payment URL",
            Description = "Returns signed sandbox/live VNPay payment URL. Optional bankCode maps to vnp_BankCode.",
            OperationId = "CreateVnPayPayment"
        })
        .Produces<CreateVnPayPaymentResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict);

        // VNPay: IPN (Instant Payment Notification) - VNPay gọi về endpoint này
        static async Task<IResult> HandleVnPayIpnAsync(
            HttpContext context,
            VnPayIpnHandler handler,
            CancellationToken ct)
        {
            var query = context.Request.Query;
            var paramsDict = query.ToDictionary(k => k.Key, v => v.Value.ToString());

            var secureHash = paramsDict.GetValueOrDefault("vnp_SecureHash", "");
            var txnRef = paramsDict.GetValueOrDefault("vnp_TxnRef", "");

            // Idempotency key: VNPAY:txnRef:hashPrefix
            var idempotencyKey = string.IsNullOrEmpty(txnRef) || string.IsNullOrEmpty(secureHash)
                ? Guid.NewGuid().ToString("N")
                : $"VNPAY:{txnRef}:{secureHash[..Math.Min(16, secureHash.Length)]}";

            var request = HandleVnPayIpnCommand.FromRequest(
                new VnPayIpnRequest { TxnRef = txnRef, SecureHash = secureHash, Parameters = paramsDict },
                idempotencyKey);

            var result = await handler.HandleAsync(request, ct);
            return Results.Json(new { RspCode = result.RspCode, Message = result.Message }, statusCode: 200);
        }

        paymentsGroup.MapGet("/vnpay/ipn", HandleVnPayIpnAsync)
        .WithName("VnPayIpnGet")
        .WithTags("Payments")
        .AllowAnonymous() // VNPay callback không có JWT
        .WithOpenApi(op => new(op)
        {
            Summary = "VNPay IPN callback",
            Description = "Gateway callback. Returns JSON {RspCode, Message}. 00 = success.",
            OperationId = "VnPayIpnGet"
        })
        .Produces<IpnResponse>(StatusCodes.Status200OK);

        paymentsGroup.MapPost("/vnpay/ipn", HandleVnPayIpnAsync)
        .WithName("VnPayIpnPost")
        .WithTags("Payments")
        .AllowAnonymous() // VNPay callback không có JWT
        .WithOpenApi(op => new(op)
        {
            Summary = "VNPay IPN callback",
            Description = "Gateway callback. Returns JSON {RspCode, Message}. 00 = success.",
            OperationId = "VnPayIpnPost"
        })
        .Produces<IpnResponse>(StatusCodes.Status200OK);

        //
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
            var redirectUrl = "https://sukienbanve.id.vn" + "/payment/return?status=" + statusText + "&order=" + Uri.EscapeDataString(txnRef);
            return Results.Redirect(redirectUrl);
        })
        .WithName("VnPayReturn")
        .WithTags("Payments")
        .AllowAnonymous()
        .WithOpenApi(op => new(op)
        {
            Summary = "VNPay return URL",
            Description = "Browser redirect after customer completes payment.",
            OperationId = "VnPayReturn"
        });

        //         // MoMo: Tạo yêu cầu thanh toán
        paymentsGroup.MapPost("/momo/create", async (
            HttpContext context,
            Guid orderId,
            MoMoCreateHandler handler,
            IOptions<MoMoOptions> momoOptions,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
                return Results.Unauthorized();

            var apiBaseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
            var momoOpts = momoOptions.Value;
            var redirectUrl = string.IsNullOrWhiteSpace(momoOpts.ReturnUrl) ? $"{apiBaseUrl}/api/payments/momo/return" : momoOpts.ReturnUrl;
            var notifyUrl = string.IsNullOrWhiteSpace(momoOpts.NotifyUrl) ? $"{apiBaseUrl}/api/payments/momo/ipn" : momoOpts.NotifyUrl;

            try
            {
                var command = CreateMoMoPaymentCommand.FromRequest(
                    new CreateMoMoPaymentRequest { OrderId = orderId },
                    redirectUrl, notifyUrl, currentUserId.ToString());
                var result = await handler.HandleAsync(command, ct);
                return Results.Ok(new
                {
                    payUrl = result.PayUrl,
                    orderId = result.OrderId,
                    requestId = result.RequestId,
                    amount = result.Amount,
                    signature = result.Signature,
                    fields = result.FormFields
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Problem(title: "Payment Error", detail: ex.Message, statusCode: 500);
            }
        })
        .WithName("CreateMoMoPayment")
        .WithTags("Payments")
        .RequireAuthorization()
        .RequireRateLimiting("orders-checkout")
        .WithOpenApi(op => new(op)
        {
            Summary = "Create MoMo payment request",
            Description = "Returns form fields to POST to MoMo gateway (v2).",
            OperationId = "CreateMoMoPayment"
        })
        .Produces<CreateMoMoPaymentResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        // MoMo: IPN (Instant Payment Notification)
        paymentsGroup.MapPost("/momo/ipn", async (
            HttpContext context,
            MoMoIpnHandler handler,
            CancellationToken ct) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(ct);

            // Parse JSON body từ MoMo (giữ raw value để tính chữ ký đúng)
            var paramsDict = MoMoPaymentService.ParseIpnJson(body);

            var signature = paramsDict.GetValueOrDefault("signature", "");
            var orderIdStr = paramsDict.GetValueOrDefault("orderId", "");
            var momoRequestId = paramsDict.GetValueOrDefault("requestId", "");

            // Idempotency key: MOMO:orderId:requestId:hashPrefix
            var idempotencyKey = string.IsNullOrEmpty(orderIdStr) || string.IsNullOrEmpty(signature)
                ? Guid.NewGuid().ToString("N")
                : $"MOMO:{orderIdStr}:{momoRequestId}:{signature[..Math.Min(16, signature.Length)]}";

            var request = HandleMoMoIpnCommand.FromRequest(
                new MoMoIpnRequest
                {
                    OrderId = orderIdStr,
                    Signature = signature,
                    Body = body,
                    Parameters = paramsDict
                },
                idempotencyKey);

            var result = await handler.HandleAsync(request, ct);
            return Results.Ok(new { resultCode = result.ResultCode, message = result.Message });
        })
        .WithName("MoMoIpn")
        .WithTags("Payments")
        .AllowAnonymous()
        .WithOpenApi(op => new(op)
        {
            Summary = "MoMo IPN callback",
            Description = "Gateway callback. Returns JSON {resultCode, message}.",
            OperationId = "MoMoIpn"
        })
        .Produces<object>(StatusCodes.Status200OK);

        //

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
                    w.Payload,
                    payloadLength = w.Payload.Length
                })
                .ToListAsync(ct);

            return Results.Ok(new
            {
                items = logs.Select(w => new
                {
                    w.Id,
                    w.Provider,
                    w.TxnRef,
                    w.SignatureValid,
                    w.ReceivedAt,
                    payloadLength = w.Payload.Length
                }),
                nextCursor = (string?)null,
                hasMore = false
            });
        })
        .WithName("ListPaymentWebhookLogs")
        .WithTags("Admin")
        .RequireAuthorization(p => p.RequireRole("Admin"))
        .RequireRateLimiting("admin-webhooks");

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
        .RequireAuthorization(p => p.RequireRole("Admin"))
        .RequireRateLimiting("admin-webhooks")
        .WithOpenApi(op => new(op)
        {
            Summary = "Get webhook log detail",
            Description = "Get details of a specific payment webhook log entry.",
            OperationId = "GetPaymentWebhookLog"
        });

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
