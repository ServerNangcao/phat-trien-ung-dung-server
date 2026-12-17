using Events.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace Orders.Internal.Api;

internal static class RefundEndpoints
{
    public static IEndpointRouteBuilder MapRefundEndpoints(this IEndpointRouteBuilder app)
    {
        var refundsGroup = app.MapGroup("/api/refunds");

        // POST /api/refunds — Khách hàng gửi yêu cầu hoàn tiền cho đơn hàng đã thanh toán
        refundsGroup.MapPost("/", CreateRefundAsync)
            .WithName("CreateRefundRequest")
            .WithTags("Refunds")
            .RequireAuthorization();

        // GET /api/refunds/mine — Danh sách yêu cầu hoàn tiền của khách hàng hiện tại
        refundsGroup.MapGet("/mine", GetMyRefundsAsync)
            .WithName("GetMyRefundRequests")
            .WithTags("Refunds")
            .RequireAuthorization();

        // GET /api/refunds/admin — Danh sách yêu cầu hoàn tiền cho Admin duyệt (ADR-0005)
        refundsGroup.MapGet("/admin", GetAdminRefundsAsync)
            .WithName("GetAdminRefundRequests")
            .WithTags("Refunds")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Admin));

        // POST /api/refunds/{id}/approve — Admin phê duyệt hoàn tiền, hủy vé và hoàn trả tồn kho
        refundsGroup.MapPost("/{id:guid}/approve", ApproveRefundAsync)
            .WithName("ApproveRefundRequest")
            .WithTags("Refunds")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Admin));

        // POST /api/refunds/{id}/reject — Admin từ chối yêu cầu hoàn tiền
        refundsGroup.MapPost("/{id:guid}/reject", RejectRefundAsync)
            .WithName("RejectRefundRequest")
            .WithTags("Refunds")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Admin));

        return app;
    }

    internal static async Task<IResult> CreateRefundAsync(
        HttpContext context,
        CreateRefundBody request,
        OrdersDbContext db,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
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

        if (order.CustomerId != currentUserId && !context.User.IsAdmin())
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
            orderCode = OrderFormatting.FormatOrderCode(order.Id),
            amount = refundRequest.Amount,
            reason = refundRequest.Reason,
            status = OrderFormatting.MapUiRefundStatus(refundRequest.Status),
            rawStatus = refundRequest.Status,
            requestedAt = refundRequest.CreatedAt.ToString("O")
        });
    }

    internal static async Task<IResult> GetMyRefundsAsync(
        HttpContext context,
        OrdersDbContext db,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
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
            orderCode = OrderFormatting.FormatOrderCode(x.Order.Id),
            amount = x.Refund.Amount,
            reason = x.Refund.Reason,
            status = OrderFormatting.MapUiRefundStatus(x.Refund.Status),
            rawStatus = x.Refund.Status,
            requestedAt = x.Refund.CreatedAt.ToString("O")
        });

        return Results.Ok(response);
    }

    internal static async Task<IResult> GetAdminRefundsAsync(
        OrdersDbContext db,
        IEventsModuleApi eventsApi,
        string? status,
        CancellationToken ct)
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
                orderCode = OrderFormatting.FormatOrderCode(x.Order.Id),
                eventTitle = ev?.Title ?? "Sự kiện",
                buyerName = x.Order.CustomerName,
                buyerEmail = x.Order.CustomerEmail,
                amount = x.Refund.Amount,
                reason = x.Refund.Reason,
                requestedAt = x.Refund.CreatedAt.ToString("O"),
                status = OrderFormatting.MapUiRefundStatus(x.Refund.Status),
                rawStatus = x.Refund.Status
            };
        });

        return Results.Ok(response);
    }

    internal static async Task<IResult> ApproveRefundAsync(
        Guid id,
        HttpContext context,
        OrdersDbContext db,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var adminUserId))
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
            orderCode = OrderFormatting.FormatOrderCode(order.Id),
            status = OrderFormatting.MapUiRefundStatus(refund.Status),
            rawStatus = refund.Status,
            orderStatus = order.Status,
            cancelledTickets
        });
    }

    internal static async Task<IResult> RejectRefundAsync(
        Guid id,
        HttpContext context,
        OrdersDbContext db,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var adminUserId))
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
            orderCode = OrderFormatting.FormatOrderCode(refund.OrderId),
            status = OrderFormatting.MapUiRefundStatus(refund.Status),
            rawStatus = refund.Status
        });
    }
}
