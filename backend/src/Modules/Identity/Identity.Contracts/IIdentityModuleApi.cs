namespace Identity.Contracts;

public sealed record UserBriefDto(
    Guid Id,
    string Email,
    string FullName,
    bool IsActive,
    IReadOnlyList<string> Roles);

/// <summary>
/// API công khai của module Identity.
/// Các module khác gọi qua interface này (in-process).
/// </summary>
public interface IIdentityModuleApi
{
    Task<UserBriefDto?> FindByEmailAsync(string email, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, UserBriefDto>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken ct = default);
}
