using System.Text.Json.Serialization;

namespace Identity.Internal.Application.DTOs;

internal sealed record AuthResponse(
    string AccessToken,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RefreshToken,
    DateTime ExpiresAt,
    Guid UserId,
    string Email,
    string FullName,
    IReadOnlyList<string> Roles);

