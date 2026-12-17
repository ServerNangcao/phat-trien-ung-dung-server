using System.Security.Claims;
using Ticketing.SharedKernel;

namespace Ticketing.Infrastructure.Core;

/// <summary>
/// Extension methods chuẩn hóa việc trích xuất danh tính và vai trò từ ClaimsPrincipal.
/// </summary>
public static class ClaimsPrincipalExtensions
{
    public static bool TryGetUserId(this ClaimsPrincipal? user, out Guid userId)
    {
        if (user is null)
        {
            userId = Guid.Empty;
            return false;
        }

        var subClaim = user.FindFirstValue(ClaimTypes.NameIdentifier)
                       ?? user.FindFirstValue("sub")
                       ?? user.FindFirstValue("id");

        return Guid.TryParse(subClaim, out userId) && userId != Guid.Empty;
    }

    public static Guid? GetUserIdOrNull(this ClaimsPrincipal? user) =>
        user.TryGetUserId(out var userId) ? userId : null;

    public static string? GetUserEmail(this ClaimsPrincipal? user) =>
        user?.FindFirstValue(ClaimTypes.Email) ?? user?.FindFirstValue("email");

    public static string? GetUserName(this ClaimsPrincipal? user) =>
        user?.FindFirstValue(ClaimTypes.Name) ?? user?.FindFirstValue("name");

    public static bool IsAdmin(this ClaimsPrincipal? user) =>
        user?.IsInRole(AppRoles.Admin) == true;

    public static bool IsOrganizer(this ClaimsPrincipal? user) =>
        user?.IsInRole(AppRoles.Organizer) == true;

    public static bool IsStaff(this ClaimsPrincipal? user) =>
        user?.IsInRole(AppRoles.Staff) == true;
}
