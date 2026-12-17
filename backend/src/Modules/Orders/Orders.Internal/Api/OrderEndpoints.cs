using Events.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace Orders.Internal.Api;

internal static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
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
        group.MapGet("/organizer", GetOrganizerOrdersAsync)
            .WithName("GetOrganizerOrders")
            .WithTags("Orders")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Organizer, AppRoles.Admin));

        return app;
    }

    internal static async Task<IResult> GetOrganizerOrdersAsync(
        HttpContext context,
        OrdersDbContext db,
        IEventsModuleApi eventsApi,
        ITicketingModuleApi ticketingApi,
        Guid? eventId,
        string? status,
        string? search,
        CancellationToken ct)
    {
        var isAdmin = context.User.IsAdmin();
        if (!context.User.TryGetUserId(out var currentUserId))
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
            var escapedSearch = PostgresLikeHelper.EscapePattern(search.Trim());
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

            var paymentStatus = OrderFormatting.MapPaymentStatus(o.Status);

            return new
            {
                id = o.Id,
                orderCode = OrderFormatting.FormatOrderCode(o.Id),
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
    }

    internal static async Task<IResult> CreateOrderAsync(
        HttpContext context,
        CheckoutOrderRequest request,
        OrdersDbContext db,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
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
            if (existingOrder.CustomerId != currentUserId && !context.User.IsAdmin())
            {
                return Results.Forbid();
            }

            if (existingOrder.Status != OrderStatus.Cancelled && existingOrder.Status != OrderStatus.Expired)
            {
                var existingPaymentUrl = existingOrder.Status == OrderStatus.Paid
                    ? $"/payment/return?status=success&order={existingOrder.Id}"
                    : $"/checkout/mock-pay?orderId={existingOrder.Id}";

                return Results.Ok(new
                {
                    orderId = existingOrder.Id,
                    orderCode = OrderFormatting.FormatOrderCode(existingOrder.Id),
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

        var claimEmail = context.User.GetUserEmail();
        var customerEmail = !string.IsNullOrWhiteSpace(claimEmail)
            ? claimEmail.Trim()
            : request.Email?.Trim();

        if (string.IsNullOrWhiteSpace(customerEmail) ||
            customerEmail.Length > 254 ||
            customerEmail.Contains('\r') ||
            customerEmail.Contains('\n') ||
            !System.Net.Mail.MailAddress.TryCreate(customerEmail, out var parsedMail) ||
            !string.Equals(parsedMail.Address, customerEmail, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { error = "Email nhận vé không hợp lệ." });
        }

        var claimName = context.User.GetUserName();
        var customerName = !string.IsNullOrWhiteSpace(request.Name)
            ? request.Name.Trim()
            : (!string.IsNullOrWhiteSpace(claimName) ? claimName.Trim() : "Khách Hàng");
        if (customerName.Length > 200)
        {
            return Results.BadRequest(new { error = "Tên người nhận vé không được vượt quá 200 ký tự." });
        }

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
            orderCode = OrderFormatting.FormatOrderCode(order.Id),
            reservationId = order.ReservationId,
            totalAmount = order.TotalAmount,
            status = order.Status,
            paymentUrl = $"/checkout/mock-pay?orderId={order.Id}"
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
        if (!context.User.TryGetUserId(out var currentUserId))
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

        if (order.CustomerId != currentUserId && !context.User.IsAdmin())
        {
            return Results.Forbid();
        }

        var reservation = await ticketingApi.GetReservationAsync(order.ReservationId, ct);
        var eventInfo = await eventsApi.GetEventByIdAsync(order.EventId, ct);

        return Results.Ok(new
        {
            orderId = order.Id,
            orderCode = OrderFormatting.FormatOrderCode(order.Id),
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

        if (!context.User.TryGetUserId(out var currentUserId))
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
                orderCode = OrderFormatting.FormatOrderCode(order.Id),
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
            orderCode = OrderFormatting.FormatOrderCode(order.Id),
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
        if (!context.User.TryGetUserId(out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null)
        {
            return Results.NotFound(new { error = "Không tìm thấy đơn hàng." });
        }

        if (order.CustomerId != currentUserId && !context.User.IsAdmin())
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
}
