using Events.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;
using Ticketing.Internal.Domain;
using Ticketing.Internal.Infrastructure;

namespace Ticketing.Internal.Api;

internal sealed record CreateTicketTypeRequest(
    string Name,
    decimal Price,
    int TotalQuantity,
    int MaxPerOrder,
    DateTime? SaleStartsAt = null,
    DateTime? SaleEndsAt = null);

internal static class TicketTypeEndpoints
{
    public static RouteGroupBuilder MapTicketTypeEndpoints(this RouteGroupBuilder group)
    {
        // 1. FR-10: Xem danh sách hạng vé theo sự kiện (Public)
        group.MapGet("/events/{eventId:guid}/ticket-types", async (
            Guid eventId,
            ITicketingModuleApi ticketingApi,
            CancellationToken ct) =>
        {
            var types = await ticketingApi.GetTypesAsync(eventId, ct);
            return Results.Ok(types);
        })
        .WithName("GetEventTicketTypes")
        .WithTags("Ticketing")
        .Produces<IReadOnlyList<TicketTypeDto>>(StatusCodes.Status200OK);

        // 2. FR-10: Tạo hạng vé mới (Organizer/Admin)
        group.MapPost("/events/{eventId:guid}/ticket-types", CreateTicketTypeAsync)
            .WithName("CreateTicketType")
            .WithTags("Ticketing")
            .RequireAuthorization()
            .Produces(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);

        return group;
    }

    internal static async Task<IResult> CreateTicketTypeAsync(
        HttpContext context,
        Guid eventId,
        CreateTicketTypeRequest request,
        TicketingDbContext db,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        var isAdmin = context.User.IsAdmin();
        if (!context.User.IsOrganizer() && !isAdmin)
        {
            return Results.Forbid();
        }

        var organizerId = Guid.Empty;
        if (!isAdmin && !context.User.TryGetUserId(out organizerId))
        {
            return Results.Unauthorized();
        }

        var ev = await eventsApi.GetEventByIdAsync(eventId, ct);
        if (ev is null)
        {
            return Results.NotFound(new { error = "Sự kiện không tồn tại." });
        }

        if (!isAdmin && (ev.OrganizerId == Guid.Empty || ev.OrganizerId != organizerId))
        {
            return Results.Forbid();
        }

        if (string.Equals(ev.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ev.Status, "Rejected", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ev.Status, "Ended", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new
            {
                error = "Không thể thêm hạng vé cho sự kiện đã bị hủy, bị từ chối hoặc đã kết thúc."
            });
        }

        if (string.IsNullOrWhiteSpace(request.Name) ||
            request.Name.Trim().Length > 200 ||
            request.Price < 0 ||
            request.TotalQuantity <= 0 ||
            request.MaxPerOrder <= 0 ||
            request.MaxPerOrder > request.TotalQuantity ||
            (request.SaleStartsAt.HasValue && request.SaleEndsAt.HasValue && request.SaleEndsAt <= request.SaleStartsAt))
        {
            return Results.BadRequest(new { error = "Dữ liệu hạng vé không hợp lệ." });
        }

        if (ev.VenueCapacity is int venueCapacity && venueCapacity > 0)
        {
            var currentAllocated = await db.TicketTypes
                .Where(t => t.EventId == eventId && t.IsActive)
                .SumAsync(t => t.TotalQuantity, ct);

            if (currentAllocated + request.TotalQuantity > venueCapacity)
            {
                var remainingCapacity = Math.Max(0, venueCapacity - currentAllocated);
                return Results.BadRequest(new
                {
                    error = $"Tổng số lượng vé phát hành ({currentAllocated + request.TotalQuantity}) vượt quá sức chứa địa điểm ({venueCapacity}). Còn có thể thêm tối đa {remainingCapacity} vé."
                });
            }
        }

        var ticketType = TicketType.Create(
            eventId,
            request.Name,
            request.Price,
            request.TotalQuantity,
            request.MaxPerOrder,
            request.SaleStartsAt,
            request.SaleEndsAt);

        db.TicketTypes.Add(ticketType);

        // Bắn integration event cập nhật dải giá min/max sang module Events
        var existingPrices = await db.TicketTypes
            .Where(t => t.EventId == eventId && t.IsActive)
            .Select(t => t.Price)
            .ToListAsync(ct);

        existingPrices.Add(request.Price);

        db.AddOutboxMessage(new TicketTypesChangedIntegrationEvent
        {
            TargetEventId = eventId,
            MinPrice = existingPrices.Min(),
            MaxPrice = existingPrices.Max()
        });

        await db.SaveChangesAsync(ct);

        return Results.Created($"/api/events/{eventId}/ticket-types/{ticketType.Id}", new
        {
            ticketType.Id,
            ticketType.EventId,
            ticketType.Name,
            ticketType.Price,
            capacity = ticketType.TotalQuantity,
            ticketType.TotalQuantity,
            quantityAvailable = ticketType.AvailableQuantity,
            ticketType.AvailableQuantity,
            ticketType.SoldQuantity,
            ticketType.ReservedQuantity,
            ticketType.MaxPerOrder
        });
    }
}
