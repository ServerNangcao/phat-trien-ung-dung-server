using System.Security.Claims;
using CheckIn.Contracts;
using CheckIn.Internal.Application;
using CheckIn.Internal.Infrastructure;
using Events.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    string StaffId);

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
        group.MapPost("/check-in/scan", async (
            HttpContext context,
            CheckInScanRequest body,
            ICheckInModuleApi checkInApi,
            IEventsModuleApi eventsApi,
            CheckInDbContext checkInDb,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
            {
                return Results.Unauthorized();
            }

            var rawCode = (body.Code ?? body.QrPayload ?? body.QrCode)?.Trim() ?? string.Empty;
            var eventId = body.EventId ?? Guid.Empty;

            // Nếu chưa có eventId, thử giải mã từ định dạng QR v1.{ticketId}.{eventId}.{hmac}
            if (eventId == Guid.Empty && rawCode.Contains('.'))
            {
                var parts = rawCode.Split('.');
                if (parts.Length >= 4 && Guid.TryParse(parts[2], out var parsedEventId))
                {
                    eventId = parsedEventId;
                }
            }

            if (eventId == Guid.Empty)
            {
                return Results.BadRequest(new { error = "Không xác định được sự kiện cần soát vé." });
            }

            if (!await CanAccessEventForCheckInAsync(context.User, currentUserId, eventId, eventsApi, ct))
            {
                return Results.Forbid();
            }

            var result = await checkInApi.CheckInAsync(
                new CheckInRequestDto(eventId, rawCode, body.Gate),
                currentUserId.ToString(),
                ct);

            var accessibleIds = await GetAccessibleEventIdsAsync(context.User, currentUserId, eventsApi, ct);
            var totalCount = accessibleIds is null
                ? await checkInDb.CheckInLogs.CountAsync(l => l.Result == "Valid", ct)
                : await checkInDb.CheckInLogs.CountAsync(l => l.Result == "Valid" && accessibleIds.Contains(l.EventId), ct);

            var status = result.Status.Equals("AlreadyUsed", StringComparison.OrdinalIgnoreCase)
                ? "used"
                : result.Status.ToLowerInvariant();

            return Results.Ok(new
            {
                status,
                count = totalCount,
                message = result.Message,
                checkedInAt = result.ScannedAtUtc
            });
        })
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

        // 5. Phân công nhân viên soát vé (chỉ Organizer sở hữu sự kiện hoặc Admin)
        group.MapPost("/events/{eventId:guid}/staff", async (
            HttpContext context,
            Guid eventId,
            AssignStaffApiRequest request,
            ICheckInModuleApi checkInApi,
            IEventsModuleApi eventsApi,
            CancellationToken ct) =>
        {
            if (!TryGetCurrentUserId(context.User, out var currentUserId))
            {
                return Results.Unauthorized();
            }

            var ev = await eventsApi.GetEventByIdAsync(eventId, ct);
            if (ev is null)
            {
                return Results.NotFound(new { error = "Sự kiện không tồn tại." });
            }

            if (!context.User.IsInRole(AdminRole) && (ev.OrganizerId == Guid.Empty || ev.OrganizerId != currentUserId))
            {
                return Results.Forbid();
            }

            if (!Guid.TryParse(request.StaffId, out var staffGuid) || staffGuid == Guid.Empty)
            {
                return Results.BadRequest(new { error = "StaffId phải là một Guid hợp lệ." });
            }

            await checkInApi.AssignStaffAsync(eventId, staffGuid.ToString(), ct);
            return Results.NoContent();
        })
        .WithName("AssignEventStaff")
        .WithTags("CheckIn")
        .RequireAuthorization(p => p.RequireRole(OrganizerRole, AdminRole))
        .Produces(StatusCodes.Status204NoContent);

        return app;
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
