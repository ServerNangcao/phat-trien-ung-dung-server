using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Identity.Internal.Application.DTOs;
using Ticketing.SharedKernel;

namespace Identity.Internal.Api;

/// <summary>
/// Điểm map các Minimal API endpoints cho module Identity.
/// </summary>
internal static class IdentityEndpoints
{
    internal const string PasswordResetRateLimitPolicy = "auth-password-reset";
    internal const string LoginRateLimitPolicy = "auth-login";
    internal const string RegisterRateLimitPolicy = "auth-register";
    internal const string RefreshRateLimitPolicy = "auth-refresh";
    internal const string ChangePasswordRateLimitPolicy = "auth-change-password";
    internal const string RefreshTokenCookieName = "ticketing_refresh_token";

    public static IEndpointRouteBuilder MapIdentityEndpointsInternal(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/identity")
            .WithTags("Identity");

        // ── Public endpoints (không yêu cầu xác thực) ──
        group.MapPost("/register", AuthEndpoints.RegisterHttpAsync)
            .RequireRateLimiting(RegisterRateLimitPolicy)
            .Produces<AuthResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapPost("/login", AuthEndpoints.LoginAsync)
            .RequireRateLimiting(LoginRateLimitPolicy);
        group.MapPost("/refresh", AuthEndpoints.RefreshAsync)
            .RequireRateLimiting(RefreshRateLimitPolicy);
        group.MapPost("/logout", AuthEndpoints.LogoutAsync);
        group.MapPost("/forgot-password", PasswordResetEndpoints.ForgotPasswordAsync)
            .RequireRateLimiting(PasswordResetRateLimitPolicy);
        group.MapPost("/reset-password", PasswordResetEndpoints.ResetPasswordAsync)
            .RequireRateLimiting(PasswordResetRateLimitPolicy);

        // ── Protected endpoints (yêu cầu JWT) ──
        group.MapGet("/me", ProfileEndpoints.GetProfileAsync).RequireAuthorization();
        group.MapPut("/me", ProfileEndpoints.UpdateProfileAsync).RequireAuthorization();
        group.MapPost("/change-password", ProfileEndpoints.ChangePasswordAsync)
            .RequireAuthorization()
            .RequireRateLimiting(ChangePasswordRateLimitPolicy);

        // ── Admin endpoints (yêu cầu JWT + Role Admin) ──
        group.MapGet("/users", UserAdminEndpoints.GetUsersAsync)
            .RequireAuthorization(policy => policy.RequireRole(AppRoles.Admin));
        group.MapPut("/users/{id:guid}/role", UserAdminEndpoints.UpdateUserRoleAsync)
            .RequireAuthorization(policy => policy.RequireRole(AppRoles.Admin));
        group.MapPut("/users/{id:guid}/status", UserAdminEndpoints.UpdateUserStatusAsync)
            .RequireAuthorization(policy => policy.RequireRole(AppRoles.Admin));

        return app;
    }
}
