using FluentValidation;
using Identity.Internal.Application.DTOs;
using Identity.Internal.Application.Services;
using Identity.Internal.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace Identity.Internal.Api;

internal static class AuthEndpoints
{
    internal static async Task<IResult> RegisterHttpAsync(
        HttpContext httpContext,
        RegisterRequest request,
        IValidator<RegisterRequest> validator,
        UserManager<ApplicationUser> userManager,
        JwtTokenService jwtTokenService)
    {
        var result = await RegisterAsync(request, validator, userManager, jwtTokenService);
        if (result is Microsoft.AspNetCore.Http.HttpResults.Created<AuthResponse> created && created.Value is not null)
        {
            RefreshTokenCookieHelper.SetRefreshTokenCookie(httpContext, created.Value.RefreshToken!);
            return Results.Created("/api/identity/me", created.Value with { RefreshToken = null });
        }

        return result;
    }

    /// <summary>
    /// POST /api/identity/register — Đăng ký tài khoản mới (mặc định role Customer).
    /// </summary>
    internal static async Task<IResult> RegisterAsync(
        RegisterRequest request,
        IValidator<RegisterRequest> validator,
        UserManager<ApplicationUser> userManager,
        JwtTokenService jwtTokenService)
    {
        // 1. Validate đầu vào
        var validation = await validator.ValidateToResultAsync(request);
        if (validation.IsFailure)
        {
            return validation.ToHttpResult();
        }

        // 2. Kiểm tra email đã tồn tại (pre-check)
        var existingUser = await userManager.FindByEmailAsync(request.Email);
        if (existingUser is not null)
        {
            return Result.Conflict("Email này đã được sử dụng.").ToHttpResult();
        }

        // 3. Tạo user & xử lý race condition mức database
        var user = ApplicationUser.Create(request.Email, request.FullName, request.PhoneNumber);
        IdentityResult createResult;
        try
        {
            createResult = await userManager.CreateAsync(user, request.Password);
        }
        catch (DbUpdateException)
        {
            // Bắt xung đột mức DB (Unique Index violation) khi có 2 request chạy đồng thời
            return Result.Conflict("Email này đã được sử dụng.").ToHttpResult();
        }

        if (!createResult.Succeeded)
        {
            // Nếu UserManager báo lỗi trùng Email hoặc UserName
            if (createResult.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName"))
            {
                return Result.Conflict("Email này đã được sử dụng.").ToHttpResult();
            }

            var error = string.Join("; ", createResult.Errors.Select(e => e.Description));
            return Result.Validation(error).ToHttpResult();
        }

        // 4. Gán role Customer
        await userManager.AddToRoleAsync(user, AppRoles.Customer);

        // 5. Sinh token
        var authResponse = await jwtTokenService.BuildAuthResponseAsync(user);

        return Results.Created($"/api/identity/me", authResponse);
    }

    /// <summary>
    /// POST /api/identity/login — Đăng nhập bằng email/mật khẩu.
    /// </summary>
    internal static async Task<IResult> LoginAsync(
        HttpContext httpContext,
        LoginRequest request,
        IValidator<LoginRequest> validator,
        UserManager<ApplicationUser> userManager,
        JwtTokenService jwtTokenService)
    {
        // 1. Validate đầu vào
        var validation = await validator.ValidateToResultAsync(request);
        if (validation.IsFailure)
        {
            return validation.ToHttpResult();
        }

        // 2. Tìm user
        var user = await userManager.FindByEmailAsync(request.Email);
        if (user is null)
        {
            return Result.Unauthorized("Email hoặc mật khẩu không chính xác.").ToHttpResult();
        }

        // 3. Kiểm tra khóa tạm thời do nhập sai nhiều lần
        if (await userManager.IsLockedOutAsync(user))
        {
            return Result.Unauthorized("Tài khoản tạm thời bị khóa do nhập sai nhiều lần. Vui lòng thử lại sau ít phút.").ToHttpResult();
        }

        // 4. Kiểm tra mật khẩu trước khi kiểm tra trạng thái kích hoạt (tránh lộ trạng thái tài khoản)
        var passwordValid = await userManager.CheckPasswordAsync(user, request.Password);
        if (!passwordValid)
        {
            await userManager.AccessFailedAsync(user);
            return Result.Unauthorized("Email hoặc mật khẩu không chính xác.").ToHttpResult();
        }

        await userManager.ResetAccessFailedCountAsync(user);

        // 5. Kiểm tra tài khoản bị khóa bởi Admin
        if (!user.IsActive)
        {
            return Result.Forbidden("Tài khoản đã bị khóa.").ToHttpResult();
        }

        // 6. Sinh token và gắn HttpOnly refresh cookie
        var authResponse = await jwtTokenService.BuildAuthResponseAsync(user);
        RefreshTokenCookieHelper.SetRefreshTokenCookie(httpContext, authResponse.RefreshToken!);

        return Results.Ok(authResponse with { RefreshToken = null });
    }

    /// <summary>
    /// POST /api/identity/refresh — Làm mới cặp token (Token Rotation, chỉ đọc từ HttpOnly cookie).
    /// </summary>
    internal static async Task<IResult> RefreshAsync(
        HttpContext httpContext,
        JwtTokenService jwtTokenService)
    {
        var rawToken = httpContext.Request.Cookies[IdentityEndpoints.RefreshTokenCookieName];

        if (string.IsNullOrWhiteSpace(rawToken))
        {
            RefreshTokenCookieHelper.ClearRefreshTokenCookie(httpContext);
            return Result.Unauthorized("Refresh token không hợp lệ hoặc đã hết hạn.").ToHttpResult();
        }

        var authResponse = await jwtTokenService.RefreshAsync(rawToken);
        if (authResponse is null)
        {
            RefreshTokenCookieHelper.ClearRefreshTokenCookie(httpContext);
            return Result.Unauthorized("Refresh token không hợp lệ hoặc đã hết hạn.").ToHttpResult();
        }

        RefreshTokenCookieHelper.SetRefreshTokenCookie(httpContext, authResponse.RefreshToken!);
        return Results.Ok(authResponse with { RefreshToken = null });
    }

    /// <summary>
    /// POST /api/identity/logout — Đăng xuất và thu hồi Refresh Token hiện tại.
    /// </summary>
    internal static async Task<IResult> LogoutAsync(
        HttpContext httpContext,
        JwtTokenService jwtTokenService)
    {
        var rawToken = httpContext.Request.Cookies[IdentityEndpoints.RefreshTokenCookieName];

        await jwtTokenService.RevokeRefreshTokenAsync(rawToken);
        RefreshTokenCookieHelper.ClearRefreshTokenCookie(httpContext);
        return Results.NoContent();
    }
}
