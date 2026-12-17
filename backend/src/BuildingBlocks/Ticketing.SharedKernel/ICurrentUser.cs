namespace Ticketing.SharedKernel;

/// <summary>
/// Thông tin người dùng hiện tại của request, dùng cho tầng Application mà không phụ thuộc HttpContext.
/// </summary>
public interface ICurrentUser
{
    Guid? UserId { get; }
    bool IsAuthenticated { get; }
    string? Email { get; }
    string? FullName { get; }
    bool IsAdmin { get; }
    bool IsInRole(string role);
}
