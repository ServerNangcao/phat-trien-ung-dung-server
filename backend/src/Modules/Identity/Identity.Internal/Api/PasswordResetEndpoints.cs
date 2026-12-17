using FluentValidation;
using Identity.Internal.Application.DTOs;
using Identity.Internal.Application.Services;
using Identity.Internal.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Notifications.Contracts;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;

namespace Identity.Internal.Api;

internal static class PasswordResetEndpoints
{
    /// <summary>
    /// POST /api/identity/forgot-password — Gửi mã OTP 6 chữ số đặt lại mật khẩu về email.
    /// </summary>
    internal static async Task<IResult> ForgotPasswordAsync(
        ForgotPasswordRequest request,
        IValidator<ForgotPasswordRequest> validator,
        UserManager<ApplicationUser> userManager,
        PasswordResetOtpService otpService,
        INotificationsModuleApi notificationsApi,
        IOptions<PasswordResetOptions> passwordResetOptions,
        ILoggerFactory loggerFactory,
        IWebHostEnvironment env,
        CancellationToken cancellationToken = default)
    {
        const string neutralMessage = "Nếu email tồn tại trong hệ thống, mã xác nhận đặt lại mật khẩu đã được gửi.";

        var logger = loggerFactory.CreateLogger("Identity.ForgotPassword");
        var validation = await validator.ValidateToResultAsync(request, cancellationToken);
        if (validation.IsFailure)
        {
            return validation.ToHttpResult();
        }

        var options = passwordResetOptions.Value;
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || !user.IsActive)
        {
            return Results.Ok(new ForgotPasswordResponse(
                neutralMessage,
                ResetToken: null,
                CooldownSeconds: Math.Max(0, options.ResendCooldownSeconds)));
        }

        var issueResult = await otpService.IssueOtpAsync(user, cancellationToken);
        if (!issueResult.IsThrottled && issueResult.OtpCode is not null)
        {
            try
            {
                var expirationMinutes = Math.Clamp(options.ExpirationMinutes, 1, 60);
                await notificationsApi.SendPasswordResetOtpAsync(
                    user.Email!,
                    user.FullName,
                    issueResult.OtpCode,
                    expirationMinutes,
                    cancellationToken);

                logger.LogInformation("Password reset OTP sent to {Email}", user.Email);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to send password reset OTP email to {Email}", user.Email);
                if (issueResult.OtpId.HasValue)
                {
                    await otpService.RevokeOtpAsync(issueResult.OtpId.Value, cancellationToken);
                }

                return Results.Problem(
                    title: "Service Unavailable",
                    detail: "Không thể gửi email xác nhận lúc này. Vui lòng thử lại sau.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }
        else if (issueResult.IsThrottled)
        {
            logger.LogInformation(
                "Password reset OTP request throttled for {Email}; retry after {CooldownSeconds}s",
                user.Email,
                issueResult.CooldownSeconds);
        }

        var isDevOrTest = string.Equals(env.EnvironmentName, "Development", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(env.EnvironmentName, "Testing", StringComparison.OrdinalIgnoreCase);
        var exposeDevOtp = options.ExposeDevOtpInResponse && isDevOrTest;

        return Results.Ok(new ForgotPasswordResponse(
            neutralMessage,
            ResetToken: exposeDevOtp ? issueResult.OtpCode : null,
            CooldownSeconds: issueResult.CooldownSeconds));
    }

    /// <summary>
    /// POST /api/identity/reset-password — Đặt lại mật khẩu bằng mã OTP 6 chữ số.
    /// </summary>
    internal static async Task<IResult> ResetPasswordAsync(
        ResetPasswordRequest request,
        IValidator<ResetPasswordRequest> validator,
        UserManager<ApplicationUser> userManager,
        PasswordResetOtpService otpService,
        JwtTokenService jwtTokenService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default)
    {
        var logger = loggerFactory.CreateLogger("Identity.ResetPassword");
        var validation = await validator.ValidateToResultAsync(request, cancellationToken);
        if (validation.IsFailure)
        {
            return validation.ToHttpResult();
        }

        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || !user.IsActive)
        {
            return Result.Validation("Mã xác nhận không hợp lệ hoặc đã hết hạn.").ToHttpResult();
        }

        var verifyResult = await otpService.VerifyOtpAsync(user, request.Token, cancellationToken);
        if (!verifyResult.IsValid || !verifyResult.OtpId.HasValue)
        {
            return Result.Validation(verifyResult.ErrorMessage ?? "Mã xác nhận không hợp lệ.").ToHttpResult();
        }

        var identityResetToken = await userManager.GeneratePasswordResetTokenAsync(user);
        var resetResult = await userManager.ResetPasswordAsync(user, identityResetToken, request.NewPassword);
        if (!resetResult.Succeeded)
        {
            var error = string.Join("; ", resetResult.Errors.Select(e => e.Description));
            return Result.Validation(error).ToHttpResult();
        }

        await otpService.MarkOtpUsedAsync(verifyResult.OtpId.Value, cancellationToken);
        if (userManager.SupportsUserSecurityStamp)
        {
            await userManager.UpdateSecurityStampAsync(user);
        }
        await jwtTokenService.RevokeAllRefreshTokensAsync(user.Id);

        logger.LogInformation("Password successfully reset via OTP for user {Email}", user.Email);
        return Results.Ok(new ResetPasswordResponse("Đặt lại mật khẩu thành công. Vui lòng đăng nhập bằng mật khẩu mới."));
    }
}
