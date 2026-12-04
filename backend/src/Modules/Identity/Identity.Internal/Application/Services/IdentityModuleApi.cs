using Identity.Contracts;
using Identity.Internal.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Identity.Internal.Application.Services;

internal sealed class IdentityModuleApi(IdentityDbContext db) : IIdentityModuleApi
{
    public async Task<UserBriefDto?> FindByEmailAsync(string email, CancellationToken ct = default)
    {
        var trimmed = email?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        var normalized = trimmed.ToUpperInvariant();
        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.NormalizedEmail == normalized || u.Email == trimmed)
            .Select(u => new
            {
                u.Id,
                Email = u.Email ?? string.Empty,
                u.FullName,
                u.IsActive
            })
            .FirstOrDefaultAsync(ct);

        if (user is null)
        {
            return null;
        }

        var roles = await (
            from ur in db.UserRoles.AsNoTracking()
            join r in db.Roles.AsNoTracking() on ur.RoleId equals r.Id
            where ur.UserId == user.Id && r.Name != null
            select r.Name!)
            .ToListAsync(ct);

        return new UserBriefDto(user.Id, user.Email, user.FullName, user.IsActive, roles);
    }

    public async Task<IReadOnlyDictionary<Guid, UserBriefDto>> GetByIdsAsync(
        IEnumerable<Guid> ids,
        CancellationToken ct = default)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0)
        {
            return new Dictionary<Guid, UserBriefDto>();
        }

        var users = await db.Users
            .AsNoTracking()
            .Where(u => idList.Contains(u.Id))
            .Select(u => new
            {
                u.Id,
                Email = u.Email ?? string.Empty,
                u.FullName,
                u.IsActive
            })
            .ToListAsync(ct);

        if (users.Count == 0)
        {
            return new Dictionary<Guid, UserBriefDto>();
        }

        var userIds = users.Select(u => u.Id).ToList();
        var roleRows = await (
            from ur in db.UserRoles.AsNoTracking()
            join r in db.Roles.AsNoTracking() on ur.RoleId equals r.Id
            where userIds.Contains(ur.UserId) && r.Name != null
            select new { ur.UserId, RoleName = r.Name! })
            .ToListAsync(ct);

        var rolesByUserId = roleRows
            .GroupBy(x => x.UserId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g.Select(x => x.RoleName).ToList());

        return users.ToDictionary(
            u => u.Id,
            u => new UserBriefDto(
                u.Id,
                u.Email,
                u.FullName,
                u.IsActive,
                rolesByUserId.TryGetValue(u.Id, out var roles) ? roles : Array.Empty<string>()));
    }
}
