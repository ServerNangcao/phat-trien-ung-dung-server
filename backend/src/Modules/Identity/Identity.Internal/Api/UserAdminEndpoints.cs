using Identity.Internal.Application.DTOs;
using Identity.Internal.Application.Services;
using Identity.Internal.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace Identity.Internal.Api;

internal static class UserAdminEndpoints
{
    /// <summary>
    /// GET /api/identity/users — Lấy danh sách tất cả người dùng (chỉ Admin).
    /// </summary>
    internal static async Task<IResult> GetUsersAsync(
        UserManager<ApplicationUser> userManager)
    {
        var users = await userManager.Users
            .OrderByDescending(u => u.CreatedAt)
            .ToListAsync();

        var result = new List<AdminUserResponse>(users.Count);
        foreach (var user in users)
        {
            var roles = await userManager.GetRolesAsync(user);
            result.Add(new AdminUserResponse(
                Id: user.Id,
                Email: user.Email!,
                FullName: user.FullName,
                PhoneNumber: user.PhoneNumber,
                IsActive: user.IsActive,
                CreatedAt: user.CreatedAt,
                Roles: roles.ToList().AsReadOnly()));
        }

        return Results.Ok(result);
    }

    /// <summary>
    /// PUT /api/identity/users/{id}/role — Đổi vai trò người dùng (chỉ Admin).
    /// </summary>
    internal static async Task<IResult> UpdateUserRoleAsync(
        Guid id,
        UpdateUserRoleRequest request,
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager,
        JwtTokenService jwtTokenService)
    {
        var currentAdminId = httpContext.User.GetUserIdOrNull();
        if (currentAdminId.HasValue && currentAdminId.Value == id)
        {
            return Result.Validation("Không thể tự thay đổi vai trò của chính tài khoản đang đăng nhập.").ToHttpResult();
        }

        // 1. Chuẩn hóa và validate tên role
        var normalized = AppRoles.All
            .FirstOrDefault(r => r.Equals(request.Role, StringComparison.OrdinalIgnoreCase));

        if (normalized is null)
        {
            return Result.Validation($"Vai trò '{request.Role}' không hợp lệ. Cho phép: {string.Join(", ", AppRoles.All)}.").ToHttpResult();
        }

        // 2. Tìm user
        var user = await userManager.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Result.NotFound("Không tìm thấy người dùng.").ToHttpResult();
        }

        // 3. Xóa toàn bộ role cũ, gán role mới
        var currentRoles = await userManager.GetRolesAsync(user);
        if (currentRoles.Count > 0)
        {
            await userManager.RemoveFromRolesAsync(user, currentRoles);
        }

        var addResult = await userManager.AddToRoleAsync(user, normalized);
        if (!addResult.Succeeded)
        {
            var error = string.Join("; ", addResult.Errors.Select(e => e.Description));
            return Result.Validation(error).ToHttpResult();
        }

        // Thu hồi refresh token và làm mới SecurityStamp để vô hiệu hóa access token mang role cũ
        if (userManager.SupportsUserSecurityStamp)
        {
            await userManager.UpdateSecurityStampAsync(user);
        }
        await jwtTokenService.RevokeAllRefreshTokensAsync(user.Id);

        // 4. Trả về thông tin mới
        var roles = await userManager.GetRolesAsync(user);
        return Results.Ok(new AdminUserResponse(
            Id: user.Id,
            Email: user.Email!,
            FullName: user.FullName,
            PhoneNumber: user.PhoneNumber,
            IsActive: user.IsActive,
            CreatedAt: user.CreatedAt,
            Roles: roles.ToList().AsReadOnly()));
    }

    /// <summary>
    /// PUT /api/identity/users/{id}/status — Khóa hoặc mở khóa tài khoản (chỉ Admin).
    /// </summary>
    internal static async Task<IResult> UpdateUserStatusAsync(
        Guid id,
        UpdateUserStatusRequest request,
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager,
        JwtTokenService jwtTokenService)
    {
        var currentAdminId = httpContext.User.GetUserIdOrNull();
        if (currentAdminId.HasValue && currentAdminId.Value == id && !request.IsActive)
        {
            return Result.Validation("Không thể tự khóa tài khoản đang đăng nhập.").ToHttpResult();
        }

        // 1. Tìm user
        var user = await userManager.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Result.NotFound("Không tìm thấy người dùng.").ToHttpResult();
        }

        // 2. Cập nhật trạng thái
        user.SetActive(request.IsActive);
        var updateResult = await userManager.UpdateAsync(user);
        if (!updateResult.Succeeded)
        {
            var error = string.Join("; ", updateResult.Errors.Select(e => e.Description));
            return Result.Validation(error).ToHttpResult();
        }

        if (!request.IsActive)
        {
            if (userManager.SupportsUserSecurityStamp)
            {
                await userManager.UpdateSecurityStampAsync(user);
            }
            await jwtTokenService.RevokeAllRefreshTokensAsync(user.Id);
        }

        // 3. Trả về thông tin mới
        var roles = await userManager.GetRolesAsync(user);
        return Results.Ok(new AdminUserResponse(
            Id: user.Id,
            Email: user.Email!,
            FullName: user.FullName,
            PhoneNumber: user.PhoneNumber,
            IsActive: user.IsActive,
            CreatedAt: user.CreatedAt,
            Roles: roles.ToList().AsReadOnly()));
    }
}
