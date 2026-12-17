using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Ticketing.SharedKernel;

namespace Ticketing.Infrastructure.Core;

/// <summary>
/// Triển khai ICurrentUser dựa trên HttpContext.User hiện tại.
/// </summary>
public sealed class HttpContextCurrentUser(IHttpContextAccessor httpContextAccessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => httpContextAccessor.HttpContext?.User;

    public Guid? UserId => Principal.GetUserIdOrNull();

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true && UserId.HasValue;

    public string? Email => Principal.GetUserEmail();

    public string? FullName => Principal.GetUserName();

    public bool IsAdmin => Principal.IsAdmin();

    public bool IsInRole(string role) => Principal?.IsInRole(role) == true;
}
