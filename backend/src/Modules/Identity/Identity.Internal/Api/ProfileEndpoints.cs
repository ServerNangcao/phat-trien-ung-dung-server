using FluentValidation;
using Identity.Internal.Application.DTOs;
using Identity.Internal.Application.Services;
using Identity.Internal.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace Identity.Internal.Api;

internal static class ProfileEndpoints
{
    /// <summary>
    /// GET /api/identity/me — Xem hồ sơ cá nhân (yêu cầu JWT).
    /// </summary>
    internal static async Task<IResult> GetProfileAsync(
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager)
    {
        var userId = httpContext.User.GetUserIdOrNull();
        if (userId is null)
        {
            return Result.Unauthorized("Token không hợp lệ.").ToHttpResult();
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());
        if (user is null)
        {
            return Result.NotFound("Không tìm thấy người dùng.").ToHttpResult();
        }

        var roles = await userManager.GetRolesAsync(user);

        var profile = new UserProfileResponse(
            Id: user.Id,
            Email: user.Email!,
            FullName: user.FullName,
            PhoneNumber: user.PhoneNumber,
            IsActive: user.IsActive,
            CreatedAt: user.CreatedAt,
            Roles: roles.ToList().AsReadOnly());

        return Results.Ok(profile);
    }

    /// <summary>
    /// PUT /api/identity/me — Cập nhật hồ sơ cá nhân (FullName, PhoneNumber).
    /// </summary>
    internal static async Task<IResult> UpdateProfileAsync(
        UpdateProfileRequest request,
        IValidator<UpdateProfileRequest> validator,
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager)
    {
        var validation = await validator.ValidateToResultAsync(request);
        if (validation.IsFailure)
        {
            return validation.ToHttpResult();
        }

        var userId = httpContext.User.GetUserIdOrNull();
        if (userId is null)
        {
            return Result.Unauthorized("Token không hợp lệ.").ToHttpResult();
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());
        if (user is null)
        {
            return Result.NotFound("Không tìm thấy người dùng.").ToHttpResult();
        }

        var normalizedPhone = string.IsNullOrWhiteSpace(request.PhoneNumber)
            ? null
            : request.PhoneNumber.Trim();
        user.UpdateProfile(request.FullName.Trim(), normalizedPhone);
        var updateResult = await userManager.UpdateAsync(user);
        if (!updateResult.Succeeded)
        {
            var error = string.Join("; ", updateResult.Errors.Select(e => e.Description));
            return Result.Validation(error).ToHttpResult();
        }

        var roles = await userManager.GetRolesAsync(user);

        var profile = new UserProfileResponse(
            Id: user.Id,
            Email: user.Email!,
            FullName: user.FullName,
            PhoneNumber: user.PhoneNumber,
            IsActive: user.IsActive,
            CreatedAt: user.CreatedAt,
            Roles: roles.ToList().AsReadOnly());

        return Results.Ok(profile);
    }

    /// <summary>
    /// POST /api/identity/change-password — Đổi mật khẩu (yêu cầu mật khẩu cũ).
    /// </summary>
    internal static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request,
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager,
        JwtTokenService jwtTokenService)
    {
        if (string.IsNullOrWhiteSpace(request.CurrentPassword) ||
            string.IsNullOrWhiteSpace(request.NewPassword) ||
            request.NewPassword.Length > 128)
        {
            return Result.Validation("Mật khẩu hiện tại và mật khẩu mới không hợp lệ.").ToHttpResult();
        }

        var userId = httpContext.User.GetUserIdOrNull();
        if (userId is null)
        {
            return Result.Unauthorized("Token không hợp lệ.").ToHttpResult();
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());
        if (user is null)
        {
            return Result.NotFound("Không tìm thấy người dùng.").ToHttpResult();
        }

        var changeResult = await userManager.ChangePasswordAsync(
            user, request.CurrentPassword, request.NewPassword);

        if (!changeResult.Succeeded)
        {
            var error = string.Join("; ", changeResult.Errors.Select(e => e.Description));
            return Result.Validation(error).ToHttpResult();
        }

        // Thu hồi toàn bộ RefreshToken và làm mới SecurityStamp — vô hiệu hóa access token cũ ngay lập tức
        if (userManager.SupportsUserSecurityStamp)
        {
            await userManager.UpdateSecurityStampAsync(user);
        }
        await jwtTokenService.RevokeAllRefreshTokensAsync(user.Id);

        return Results.NoContent();
    }
}
