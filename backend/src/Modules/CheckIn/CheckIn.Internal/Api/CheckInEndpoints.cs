using System.Security.Claims;
using CheckIn.Contracts;
using CheckIn.Internal.Domain;
using CheckIn.Internal.Infrastructure;
using Events.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace CheckIn.Internal.Api;

internal sealed record CheckInApiRequest(
    Guid EventId,
    string QrPayload,
    string? Gate = null);

internal sealed record CheckInScanRequest(
    string? Code = null,
    Guid? EventId = null,
    string? QrPayload = null,
    string? QrCode = null,
    string? Gate = null);

internal static class CheckInEndpoints
{
    public static RouteGroupBuilder MapCheckInScanEndpoints(this RouteGroupBuilder group)
    {
        // 1. Quét mã QR soát vé qua Frontend Scan: POST /api/check-in/scan
        group.MapPost("/check-in/scan", ScanAsync)
            .WithName("CheckInTicketScan")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Staff));

        // 2. Thống kê tổng lượt check-in trong phạm vi quyền của nhân viên soát vé: GET /api/check-in/count
        group.MapGet("/check-in/count", GetGlobalCheckedInCountAsync)
            .WithName("GetGlobalCheckedInCount")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Staff));

        // 3. FR-20: Quét mã QR soát vé tại cổng
        group.MapPost("/checkin", CheckInTicketAsync)
            .WithName("CheckInTicket")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Staff))
            .Produces<CheckInResultDto>(StatusCodes.Status200OK);

        // 4. FR-21: Thống kê số lượng người tham dự đã vào cổng thời gian thực
        group.MapGet("/checkin/{eventId:guid}/count", GetCheckedInCountAsync)
            .WithName("GetCheckedInCount")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Staff))
            .Produces(StatusCodes.Status200OK);

        // 5. Danh sách sự kiện Staff được phân công soát vé: GET /api/check-in/my-events
        group.MapGet("/check-in/my-events", GetMyEventsAsync)
            .WithName("GetCheckInMyEvents")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Staff));

        return group;
    }

    internal static async Task<IResult> GetGlobalCheckedInCountAsync(
        HttpContext context,
        IEventsModuleApi eventsApi,
        CheckInDbContext checkInDb,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var accessibleIds = await GetAccessibleEventIdsAsync(context.User, currentUserId, eventsApi, ct);
        var count = accessibleIds.Count == 0
            ? 0
            : await checkInDb.CheckInLogs.CountAsync(l => l.Result == "Valid" && accessibleIds.Contains(l.EventId), ct);

        return Results.Ok(new { count });
    }

    internal static async Task<IResult> CheckInTicketAsync(
        HttpContext context,
        CheckInApiRequest body,
        ICheckInModuleApi checkInApi,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
        {
            return Results.Unauthorized();
        }

        if (body.EventId == Guid.Empty)
        {
            return Results.BadRequest(new { error = "EventId không hợp lệ." });
        }

        if (!await CanAccessEventForCheckInAsync(context.User, currentUserId, body.EventId, eventsApi, ct))
        {
            return Results.Forbid();
        }

        var result = await checkInApi.CheckInAsync(
            new CheckInRequestDto(body.EventId, body.QrPayload, body.Gate),
            currentUserId.ToString(),
            ct);

        return Results.Ok(result);
    }

    internal static async Task<IResult> GetCheckedInCountAsync(
        HttpContext context,
        Guid eventId,
        ICheckInModuleApi checkInApi,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
        {
            return Results.Unauthorized();
        }

        if (!await CanAccessEventForCheckInAsync(context.User, currentUserId, eventId, eventsApi, ct))
        {
            return Results.Forbid();
        }

        var count = await checkInApi.GetCheckedInCountAsync(eventId, ct);
        return Results.Ok(new { eventId, checkedInCount = count });
    }

    internal static async Task<IResult> GetMyEventsAsync(
        HttpContext context,
        ICheckInModuleApi checkInApi,
        IEventsModuleApi eventsApi,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
        {
            return Results.Unauthorized();
        }

        if (!context.User.IsStaff())
        {
            return Results.Ok(Array.Empty<object>());
        }

        var eventsMap = new Dictionary<Guid, EventBriefDto>();
        var assignedIds = await eventsApi.GetAssignedEventIdsForStaffAsync(currentUserId, ct);
        if (assignedIds.Count > 0)
        {
            var assignedMap = await eventsApi.GetEventsByIdsAsync(assignedIds, ct);
            foreach (var (id, ev) in assignedMap)
            {
                eventsMap[id] = ev;
            }
        }

        var excludedStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Draft",
            "PendingApproval",
            "Rejected",
            "Cancelled"
        };

        var filteredEvents = eventsMap.Values
            .Where(e => !excludedStatuses.Contains(e.Status))
            .OrderBy(e => e.StartsAt)
            .ToList();

        if (filteredEvents.Count == 0)
        {
            return Results.Ok(Array.Empty<object>());
        }

        var eventIds = filteredEvents.Select(e => e.Id).ToList();
        var checkedInCounts = await checkInApi.GetCheckedInCountsByEventIdsAsync(eventIds, ct);

        var items = new List<object>(filteredEvents.Count);
        foreach (var ev in filteredEvents)
        {
            var totalIssued = await ticketingApi.GetTotalIssuedTicketsCountAsync(ev.Id, ct);
            items.Add(new
            {
                id = ev.Id,
                title = ev.Title,
                startsAt = ev.StartsAt,
                venueName = ev.VenueName,
                venueCity = ev.VenueCity,
                status = ev.Status,
                checkedInCount = checkedInCounts.GetValueOrDefault(ev.Id, 0),
                totalIssued
            });
        }

        return Results.Ok(items);
    }

    internal static async Task<IResult> ScanAsync(
        HttpContext context,
        CheckInScanRequest body,
        ICheckInModuleApi checkInApi,
        IEventsModuleApi eventsApi,
        ITicketingModuleApi ticketingApi,
        CheckInDbContext checkInDb,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var rawCode = (body.Code ?? body.QrPayload ?? body.QrCode)?.Trim() ?? string.Empty;
        var hasExplicitEventId = body.EventId.HasValue && body.EventId.Value != Guid.Empty;
        var eventId = hasExplicitEventId ? body.EventId!.Value : Guid.Empty;

        Guid? qrEventId = null;
        if (rawCode.StartsWith("v1.", StringComparison.Ordinal))
        {
            var parts = rawCode.Split('.');
            if (parts.Length >= 4 && Guid.TryParse(parts[2], out var parsedEventId) && parsedEventId != Guid.Empty)
            {
                qrEventId = parsedEventId;
            }
        }

        if (!hasExplicitEventId && qrEventId.HasValue)
        {
            eventId = qrEventId.Value;
        }

        if (eventId == Guid.Empty)
        {
            return Results.BadRequest(new { error = "Không xác định được sự kiện cần soát vé." });
        }

        if (!await CanAccessEventForCheckInAsync(context.User, currentUserId, eventId, eventsApi, ct))
        {
            return Results.Forbid();
        }

        if (hasExplicitEventId && qrEventId.HasValue && qrEventId.Value != eventId)
        {
            var wrongEventLog = CheckInLog.Create(
                null,
                eventId,
                currentUserId,
                CheckInResult.Invalid,
                body.Gate);

            checkInDb.CheckInLogs.Add(wrongEventLog);
            await checkInDb.SaveChangesAsync(ct);

            var wrongCount = await checkInApi.GetCheckedInCountAsync(eventId, ct);
            var wrongTotalIssued = await ticketingApi.GetTotalIssuedTicketsCountAsync(eventId, ct);

            return Results.Ok(new
            {
                status = "wrong_event",
                count = wrongCount,
                totalIssued = wrongTotalIssued,
                message = "Vé thuộc sự kiện khác",
                ticketTypeName = (string?)null,
                checkedInAt = wrongEventLog.ScannedAt,
                firstUsedAt = (DateTime?)null
            });
        }

        var result = await checkInApi.CheckInAsync(
            new CheckInRequestDto(eventId, rawCode, body.Gate),
            currentUserId.ToString(),
            ct);

        var count = await checkInApi.GetCheckedInCountAsync(eventId, ct);
        var totalIssued = await ticketingApi.GetTotalIssuedTicketsCountAsync(eventId, ct);

        var status = result.Status switch
        {
            CheckInResult.Valid => "valid",
            CheckInResult.AlreadyUsed => "used",
            CheckInResult.Cancelled => "cancelled",
            _ => "invalid"
        };

        return Results.Ok(new
        {
            status,
            count,
            totalIssued,
            message = result.Message,
            ticketTypeName = result.TicketTypeName,
            checkedInAt = result.ScannedAtUtc,
            firstUsedAt = result.FirstUsedAtUtc
        });
    }

    internal static async Task<bool> CanAccessEventForCheckInAsync(
        ClaimsPrincipal user,
        Guid currentUserId,
        Guid eventId,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (!user.IsStaff())
        {
            return false;
        }

        return await eventsApi.IsStaffAssignedToEventAsync(eventId, currentUserId, ct);
    }

    private static async Task<IReadOnlyList<Guid>> GetAccessibleEventIdsAsync(
        ClaimsPrincipal user,
        Guid currentUserId,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (!user.IsStaff())
        {
            return Array.Empty<Guid>();
        }

        return await eventsApi.GetAssignedEventIdsForStaffAsync(currentUserId, ct);
    }
}
