using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Identity.Internal.Api;

internal static class RefreshTokenCookieHelper
{
    private static bool ShouldUseSecureCookie(HttpContext httpContext)
    {
        if (httpContext.Request.IsHttps)
        {
            return true;
        }

        var env = httpContext.RequestServices?.GetService<IWebHostEnvironment>();
        if (env is null)
        {
            return false;
        }

        return !string.Equals(env.EnvironmentName, "Development", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(env.EnvironmentName, "Testing", StringComparison.OrdinalIgnoreCase);
    }

    internal static void SetRefreshTokenCookie(HttpContext httpContext, string refreshToken)
    {
        httpContext.Response.Cookies.Append(IdentityEndpoints.RefreshTokenCookieName, refreshToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = ShouldUseSecureCookie(httpContext),
            SameSite = SameSiteMode.Strict,
            Path = "/api/identity",
            Expires = DateTimeOffset.UtcNow.AddDays(7)
        });
    }

    internal static void ClearRefreshTokenCookie(HttpContext httpContext)
    {
        httpContext.Response.Cookies.Delete(IdentityEndpoints.RefreshTokenCookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = ShouldUseSecureCookie(httpContext),
            SameSite = SameSiteMode.Strict,
            Path = "/api/identity"
        });
    }
}
