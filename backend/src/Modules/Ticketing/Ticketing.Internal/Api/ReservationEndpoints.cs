using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;

namespace Ticketing.Internal.Api;

internal sealed record ReserveItemRequest(Guid TicketTypeId, int Quantity);

internal sealed record ReserveTicketsRequest(
    Guid EventId,
    Guid? TicketTypeId = null,
    int? Quantity = null,
    IReadOnlyList<ReserveItemRequest>? Items = null);

internal static class ReservationEndpoints
{
    public static RouteGroupBuilder MapReservationEndpoints(this RouteGroupBuilder group)
    {
        // 3. FR-11: Giữ vé tạm thời 10 phút (Customer)
        group.MapPost("/reservations", ReserveTicketsAsync)
            .WithName("ReserveTickets")
            .WithTags("Ticketing")
            .RequireAuthorization()
            .RequireRateLimiting("ticketing-reserve")
            .Produces(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/ticketing/reservations", ReserveTicketsAsync)
            .WithName("ReserveTicketsAlias")
            .WithTags("Ticketing")
            .RequireAuthorization()
            .RequireRateLimiting("ticketing-reserve")
            .Produces(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status409Conflict);

        // 4. Lấy thông tin lượt giữ vé
        group.MapGet("/reservations/{id:guid}", GetReservationAsync)
            .WithName("GetReservation")
            .WithTags("Ticketing")
            .RequireAuthorization()
            .Produces<ReservationDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        // 5. Hủy lượt giữ vé
        group.MapDelete("/reservations/{id:guid}", CancelReservationAsync)
            .WithName("CancelReservation")
            .WithTags("Ticketing")
            .RequireAuthorization()
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized);

        return group;
    }

    internal static async Task<IResult> ReserveTicketsAsync(
        HttpContext context,
        ReserveTicketsRequest request,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = Guid.NewGuid().ToString();
        }

        if (!context.User.TryGetUserId(out var customerId))
        {
            return Results.Unauthorized();
        }

        var firstItem = request.Items is { Count: > 0 } ? request.Items[0] : null;
        var targetTicketTypeId = request.TicketTypeId ?? firstItem?.TicketTypeId ?? Guid.Empty;
        var targetQuantity = request.Quantity ?? firstItem?.Quantity ?? 0;

        try
        {
            var reservation = await ticketingApi.ReserveAsync(
                customerId,
                request.EventId,
                targetTicketTypeId,
                targetQuantity,
                idempotencyKey,
                ct);

            var responseObj = new
            {
                id = reservation.Id,
                eventId = reservation.EventId,
                ticketTypeId = reservation.TicketTypeId,
                tierId = reservation.TicketTypeId,
                customerId = reservation.CustomerId,
                quantity = reservation.Quantity,
                unitPrice = reservation.UnitPrice,
                expiresAt = reservation.ExpiresAtUtc,
                status = reservation.Status.ToString()
            };

            return Results.Created($"/api/reservations/{reservation.Id}", responseObj);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    internal static async Task<IResult> GetReservationAsync(
        HttpContext context,
        Guid id,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var customerId))
        {
            return Results.Unauthorized();
        }

        var reservation = await ticketingApi.GetReservationAsync(id, ct);
        if (reservation is null)
        {
            return Results.NotFound();
        }

        if (reservation.CustomerId != customerId && !context.User.IsAdmin())
        {
            return Results.Forbid();
        }

        return Results.Ok(reservation);
    }

    internal static async Task<IResult> CancelReservationAsync(
        HttpContext context,
        Guid id,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var customerId))
        {
            return Results.Unauthorized();
        }

        await ticketingApi.ReleaseAsync(id, customerId, ct);
        return Results.NoContent();
    }
}
