using System.Globalization;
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

internal static class TicketEndpoints
{
    public static RouteGroupBuilder MapTicketEndpoints(this RouteGroupBuilder group)
    {
        // 6. FR-19: "Vé của tôi" - Lấy danh sách vé đã mua của khách hàng
        group.MapGet("/tickets/mine", (
                HttpContext context,
                ITicketingModuleApi ticketingApi,
                IEventsModuleApi eventsApi,
                CancellationToken ct) =>
            GetMyTicketsAsync(context, ticketingApi, eventsApi, ct))
            .WithName("GetMyTickets")
            .WithTags("Ticketing")
            .RequireAuthorization()
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        // 7. FR-17: Xuất ảnh QR Code định dạng PNG cho vé điện tử
        group.MapGet("/tickets/{id:guid}/qr", GetTicketQrImageAsync)
            .WithName("GetTicketQrImage")
            .WithTags("Ticketing")
            .RequireAuthorization()
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);

        return group;
    }

    internal static async Task<IResult> GetMyTicketsAsync(
        HttpContext context,
        ITicketingModuleApi ticketingApi,
        IEventsModuleApi? eventsApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var customerId))
        {
            return Results.Unauthorized();
        }

        var tickets = await ticketingApi.GetMyTicketsAsync(customerId, ct);

        var eventIds = tickets.Select(t => t.EventId).Distinct();
        var eventsById = eventsApi is not null
            ? await eventsApi.GetEventsByIdsAsync(eventIds, ct)
            : new Dictionary<Guid, EventBriefDto>();

        var result = tickets.Select(t =>
        {
            eventsById.TryGetValue(t.EventId, out var ev);
            var eventDate = ev?.StartsAt ?? t.CreatedAt;

            return new
            {
                id = t.Id,
                orderId = t.OrderId,
                eventId = t.EventId,
                eventTitle = !string.IsNullOrWhiteSpace(ev?.Title) ? ev.Title : (!string.IsNullOrWhiteSpace(t.EventTitle) ? t.EventTitle : "Vé tham gia sự kiện"),
                image = !string.IsNullOrWhiteSpace(ev?.CoverImageUrl)
                    ? ev.CoverImageUrl
                    : "https://cdn.sukienbanve.id.vn/creative-morning.jpg",
                venue = FormatVenue(ev),
                date = eventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                tierName = !string.IsNullOrWhiteSpace(t.TicketTypeName) ? t.TicketTypeName : "Vé tiêu chuẩn",
                holderName = string.IsNullOrEmpty(t.CustomerEmail) ? "Khách Hàng" : t.CustomerEmail,
                code = t.QrPayload,
                status = t.Status.ToLowerInvariant()
            };
        });

        return Results.Ok(result);
    }

    internal static Task<IResult> GetMyTicketsAsync(
        HttpContext context,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct) => GetMyTicketsAsync(context, ticketingApi, null, ct);

    internal static async Task<IResult> GetTicketQrImageAsync(
        HttpContext context,
        Guid id,
        TicketingDbContext db,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var userId))
        {
            return Results.Unauthorized();
        }

        var ticket = await db.Tickets
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, ct);

        if (ticket is null)
        {
            return Results.NotFound();
        }

        if (ticket.CustomerId != userId && !context.User.IsAdmin())
        {
            return Results.Forbid();
        }

        if (ticket.Status == TicketStatus.Cancelled)
        {
            return Results.Conflict(new { error = "Vé đã bị hủy, không thể xuất mã QR." });
        }

        var pngBytes = QrCodeHelper.GeneratePngBytes(ticket.QrSignature, 10);

        return Results.File(pngBytes, "image/png");
    }

    private static string FormatVenue(EventBriefDto? ev)
    {
        if (ev is null)
        {
            return "TP. Hồ Chí Minh";
        }

        var hasName = !string.IsNullOrWhiteSpace(ev.VenueName);
        var hasCity = !string.IsNullOrWhiteSpace(ev.VenueCity);

        if (hasName && hasCity)
        {
            return ev.VenueName.Contains(ev.VenueCity, StringComparison.OrdinalIgnoreCase)
                ? ev.VenueName
                : $"{ev.VenueName}, {ev.VenueCity}";
        }

        if (hasName)
        {
            return ev.VenueName;
        }

        return hasCity ? ev.VenueCity : "TP. Hồ Chí Minh";
    }
}
