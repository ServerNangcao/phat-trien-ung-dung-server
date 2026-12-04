using System.Security.Claims;
using CheckIn.Contracts;
using CheckIn.Internal.Application;
using CheckIn.Internal.Domain;
using CheckIn.Internal.Infrastructure;
using Events.Contracts;
using Identity.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;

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

internal sealed record AssignStaffApiRequest(
    string? StaffId = null,
    string? Email = null);

/// <summary>
/// Điểm vào duy nhất (public) của module CheckIn.
/// Đăng ký DI và map endpoints.
/// </summary>
public static class CheckInModule
{
    private const string AdminRole = "Admin";
    private const string OrganizerRole = "Organizer";
    private const string StaffRole = "Staff";

    public static IServiceCollection AddCheckInModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddModuleDbContext<CheckInDbContext>(
            connectionStringName: "DefaultConnection",
            schema: CheckInDbContext.SchemaName,
            configuration: configuration);

        services.AddModuleValidators(typeof(CheckInModule).Assembly);

        services.AddScoped<ICheckInModuleApi, CheckInService>();
        services.AddScoped<CheckInService>();

        return services;
    }

    public static IEndpointRouteBuilder MapCheckInEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api");

        // 1. Quét mã QR soát vé qua Frontend Scan: POST /api/check-in/scan
        group.MapPost("/check-in/scan", ScanAsync)
            .WithName("CheckInTicketScan")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(StaffRole, OrganizerRole, AdminRole));

        // 2. Thống kê tổng lượt check-in trong phạm vi quyền của nhân viên/BTC/Admin: GET /api/check-in/count
        group.MapGet("/check-in/count", async (
            HttpContext context,
            IEventsModuleApi eventsApi,
            CheckInDbContext checkInDb,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
            {
                return Results.Unauthorized();
            }

            var accessibleIds = await GetAccessibleEventIdsAsync(context.User, currentUserId, eventsApi, ct);
            var count = accessibleIds is null
                ? await checkInDb.CheckInLogs.CountAsync(l => l.Result == "Valid", ct)
                : accessibleIds.Count == 0
                    ? 0
                    : await checkInDb.CheckInLogs.CountAsync(l => l.Result == "Valid" && accessibleIds.Contains(l.EventId), ct);

            return Results.Ok(new { count });
        })
        .WithName("GetGlobalCheckedInCount")
        .WithTags("CheckIn")
        .RequireAuthorization(p => p.RequireRole(StaffRole, OrganizerRole, AdminRole));

        // 3. FR-20: Quét mã QR soát vé tại cổng
        group.MapPost("/checkin", async (
            HttpContext context,
            CheckInApiRequest body,
            ICheckInModuleApi checkInApi,
            IEventsModuleApi eventsApi,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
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
        })
        .WithName("CheckInTicket")
        .WithTags("CheckIn")
        .RequireAuthorization(p => p.RequireRole(StaffRole, OrganizerRole, AdminRole))
        .Produces<CheckInResultDto>(StatusCodes.Status200OK);

        // 4. FR-21: Thống kê số lượng người tham dự đã vào cổng thời gian thực
        group.MapGet("/checkin/{eventId:guid}/count", async (
            HttpContext context,
            Guid eventId,
            ICheckInModuleApi checkInApi,
            IEventsModuleApi eventsApi,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
            {
                return Results.Unauthorized();
            }

            if (!await CanAccessEventForCheckInAsync(context.User, currentUserId, eventId, eventsApi, ct))
            {
                return Results.Forbid();
            }

            var count = await checkInApi.GetCheckedInCountAsync(eventId, ct);
            return Results.Ok(new { eventId, checkedInCount = count });
        })
        .WithName("GetCheckedInCount")
        .WithTags("CheckIn")
        .RequireAuthorization(p => p.RequireRole(StaffRole, OrganizerRole, AdminRole))
        .Produces(StatusCodes.Status200OK);

        // 5. Danh sách sự kiện Staff / Organizer / Admin được phép soát vé: GET /api/check-in/my-events
        group.MapGet("/check-in/my-events", GetMyEventsAsync)
            .WithName("GetCheckInMyEvents")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(StaffRole, OrganizerRole, AdminRole));

        // 6. Danh sách nhân viên soát vé đã phân công cho sự kiện
        group.MapGet("/events/{eventId:guid}/staff", GetEventStaffAsync)
            .WithName("GetEventStaff")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(OrganizerRole, AdminRole));

        // 7. Phân công nhân viên soát vé (chỉ Organizer sở hữu sự kiện hoặc Admin)
        group.MapPost("/events/{eventId:guid}/staff", AssignEventStaffAsync)
            .WithName("AssignEventStaff")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(OrganizerRole, AdminRole))
            .Produces(StatusCodes.Status204NoContent);

        // 8. Gỡ phân công nhân viên soát vé (idempotent)
        group.MapDelete("/events/{eventId:guid}/staff/{staffId:guid}", UnassignEventStaffAsync)
            .WithName("UnassignEventStaff")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(OrganizerRole, AdminRole))
            .Produces(StatusCodes.Status204NoContent);

        return app;
    }

    internal static async Task<IResult> GetMyEventsAsync(
        HttpContext context,
        ICheckInModuleApi checkInApi,
        IEventsModuleApi eventsApi,
        ITicketingModuleApi ticketingApi,
        CancellationToken ct)
    {
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var eventsMap = new Dictionary<Guid, EventBriefDto>();

        if (context.User.IsInRole(AdminRole))
        {
            var onSaleEvents = await eventsApi.GetOnSaleEventsAsync(ct);
            foreach (var ev in onSaleEvents)
            {
                eventsMap[ev.Id] = ev;
            }
        }
        else
        {
            if (context.User.IsInRole(OrganizerRole))
            {
                var orgEvents = await eventsApi.GetEventsByOrganizerAsync(currentUserId, ct);
                foreach (var ev in orgEvents)
                {
                    eventsMap[ev.Id] = ev;
                }
            }

            if (context.User.IsInRole(StaffRole))
            {
                var assignedIds = await eventsApi.GetAssignedEventIdsForStaffAsync(currentUserId, ct);
                if (assignedIds.Count > 0)
                {
                    var assignedMap = await eventsApi.GetEventsByIdsAsync(assignedIds, ct);
                    foreach (var (id, ev) in assignedMap)
                    {
                        eventsMap[id] = ev;
                    }
                }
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

    internal static async Task<IResult> GetEventStaffAsync(
        HttpContext context,
        Guid eventId,
        IEventsModuleApi eventsApi,
        IIdentityModuleApi identityApi,
        CancellationToken ct)
    {
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var (_, error) = await AuthorizeEventManagementAsync(context.User, currentUserId, eventId, eventsApi, ct);
        if (error is not null)
        {
            return error;
        }

        var staffIds = await eventsApi.GetAssignedStaffIdsAsync(eventId, ct);
        if (staffIds.Count == 0)
        {
            return Results.Ok(Array.Empty<object>());
        }

        var usersById = await identityApi.GetByIdsAsync(staffIds, ct);
        var items = staffIds.Select(id =>
        {
            usersById.TryGetValue(id, out var user);
            return new
            {
                staffId = id,
                email = user?.Email ?? string.Empty,
                fullName = user?.FullName ?? string.Empty,
                isActive = user?.IsActive ?? false
            };
        }).ToList();

        return Results.Ok(items);
    }

    internal static async Task<IResult> AssignEventStaffAsync(
        HttpContext context,
        Guid eventId,
        AssignStaffApiRequest request,
        ICheckInModuleApi checkInApi,
        IEventsModuleApi eventsApi,
        IIdentityModuleApi identityApi,
        CancellationToken ct)
    {
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var (ev, error) = await AuthorizeEventManagementAsync(context.User, currentUserId, eventId, eventsApi, ct);
        if (error is not null)
        {
            return error;
        }

        if (string.Equals(ev!.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ev.Status, "Ended", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new { error = "Không thể phân công nhân viên cho sự kiện đã hủy hoặc đã kết thúc." });
        }

        UserBriefDto? staffUser;
        if (!string.IsNullOrWhiteSpace(request.StaffId))
        {
            if (!Guid.TryParse(request.StaffId, out var staffGuid) || staffGuid == Guid.Empty)
            {
                return Results.BadRequest(new { error = "StaffId phải là một Guid hợp lệ." });
            }

            var users = await identityApi.GetByIdsAsync([staffGuid], ct);
            staffUser = users.GetValueOrDefault(staffGuid);
        }
        else if (!string.IsNullOrWhiteSpace(request.Email))
        {
            staffUser = await identityApi.FindByEmailAsync(request.Email, ct);
        }
        else
        {
            return Results.BadRequest(new { error = "Vui lòng cung cấp email hoặc staffId của nhân viên." });
        }

        if (staffUser is null)
        {
            return Results.NotFound(new { error = "Không tìm thấy người dùng với thông tin đã nhập." });
        }

        if (!staffUser.IsActive || !staffUser.Roles.Any(r => r.Equals(StaffRole, StringComparison.OrdinalIgnoreCase)))
        {
            return Results.UnprocessableEntity(new { error = "Người dùng phải đang hoạt động và có vai trò Staff." });
        }

        await checkInApi.AssignStaffAsync(eventId, staffUser.Id.ToString(), ct);
        return Results.NoContent();
    }

    internal static async Task<IResult> UnassignEventStaffAsync(
        HttpContext context,
        Guid eventId,
        Guid staffId,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
        {
            return Results.Unauthorized();
        }

        var (_, error) = await AuthorizeEventManagementAsync(context.User, currentUserId, eventId, eventsApi, ct);
        if (error is not null)
        {
            return error;
        }

        if (staffId == Guid.Empty)
        {
            return Results.BadRequest(new { error = "StaffId không hợp lệ." });
        }

        await eventsApi.UnassignStaffAsync(eventId, staffId, ct);
        return Results.NoContent();
    }

    private static async Task<(EventBriefDto? Event, IResult? Error)> AuthorizeEventManagementAsync(
        ClaimsPrincipal user,
        Guid currentUserId,
        Guid eventId,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        var ev = await eventsApi.GetEventByIdAsync(eventId, ct);
        if (ev is null)
        {
            return (null, Results.NotFound(new { error = "Sự kiện không tồn tại." }));
        }

        if (!user.IsInRole(AdminRole) && (ev.OrganizerId == Guid.Empty || ev.OrganizerId != currentUserId))
        {
            return (null, Results.Forbid());
        }

        return (ev, null);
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
        if (!TryGetCurrentUserId(context.User, out var currentUserId))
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

    internal static bool TryGetCurrentUserId(ClaimsPrincipal user, out Guid userId)
    {
        var subClaim = user.FindFirstValue(ClaimTypes.NameIdentifier) ??
                       user.FindFirstValue("sub") ??
                       user.FindFirstValue("id");

        return Guid.TryParse(subClaim, out userId) && userId != Guid.Empty;
    }

    internal static async Task<bool> CanAccessEventForCheckInAsync(
        ClaimsPrincipal user,
        Guid currentUserId,
        Guid eventId,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (user.IsInRole(AdminRole))
        {
            return true;
        }

        if (user.IsInRole(OrganizerRole))
        {
            var ev = await eventsApi.GetEventByIdAsync(eventId, ct);
            if (ev is not null && ev.OrganizerId == currentUserId)
            {
                return true;
            }
        }

        if (user.IsInRole(StaffRole))
        {
            return await eventsApi.IsStaffAssignedToEventAsync(eventId, currentUserId, ct);
        }

        return false;
    }

    private static async Task<IReadOnlyList<Guid>?> GetAccessibleEventIdsAsync(
        ClaimsPrincipal user,
        Guid currentUserId,
        IEventsModuleApi eventsApi,
        CancellationToken ct)
    {
        if (user.IsInRole(AdminRole))
        {
            return null;
        }

        var accessible = new HashSet<Guid>();

        if (user.IsInRole(OrganizerRole))
        {
            var orgEvents = await eventsApi.GetEventsByOrganizerAsync(currentUserId, ct);
            foreach (var ev in orgEvents)
            {
                accessible.Add(ev.Id);
            }
        }

        if (user.IsInRole(StaffRole))
        {
            var assignedIds = await eventsApi.GetAssignedEventIdsForStaffAsync(currentUserId, ct);
            foreach (var id in assignedIds)
            {
                accessible.Add(id);
            }
        }

        return accessible.ToList();
    }
}
