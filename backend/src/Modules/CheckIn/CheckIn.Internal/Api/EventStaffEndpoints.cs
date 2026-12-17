using System.Security.Claims;
using CheckIn.Contracts;
using Events.Contracts;
using Identity.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace CheckIn.Internal.Api;

internal sealed record AssignStaffApiRequest(
    string? StaffId = null,
    string? Email = null);

internal static class EventStaffEndpoints
{
    public static RouteGroupBuilder MapEventStaffEndpoints(this RouteGroupBuilder group)
    {
        // 6. Danh sách nhân viên soát vé đã phân công cho sự kiện
        group.MapGet("/events/{eventId:guid}/staff", GetEventStaffAsync)
            .WithName("GetEventStaff")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Organizer, AppRoles.Admin));

        // 7. Phân công nhân viên soát vé (chỉ Organizer sở hữu sự kiện hoặc Admin)
        group.MapPost("/events/{eventId:guid}/staff", AssignEventStaffAsync)
            .WithName("AssignEventStaff")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Organizer, AppRoles.Admin))
            .Produces(StatusCodes.Status204NoContent);

        // 8. Gỡ phân công nhân viên soát vé (idempotent)
        group.MapDelete("/events/{eventId:guid}/staff/{staffId:guid}", UnassignEventStaffAsync)
            .WithName("UnassignEventStaff")
            .WithTags("CheckIn")
            .RequireAuthorization(p => p.RequireRole(AppRoles.Organizer, AppRoles.Admin))
            .Produces(StatusCodes.Status204NoContent);

        return group;
    }

    internal static async Task<IResult> GetEventStaffAsync(
        HttpContext context,
        Guid eventId,
        IEventsModuleApi eventsApi,
        IIdentityModuleApi identityApi,
        CancellationToken ct)
    {
        if (!context.User.TryGetUserId(out var currentUserId))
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
        if (!context.User.TryGetUserId(out var currentUserId))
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

        if (!staffUser.IsActive || !staffUser.Roles.Any(r => r.Equals(AppRoles.Staff, StringComparison.OrdinalIgnoreCase)))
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
        if (!context.User.TryGetUserId(out var currentUserId))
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

        if (!user.IsAdmin() && (ev.OrganizerId == Guid.Empty || ev.OrganizerId != currentUserId))
        {
            return (null, Results.Forbid());
        }

        return (ev, null);
    }
}
