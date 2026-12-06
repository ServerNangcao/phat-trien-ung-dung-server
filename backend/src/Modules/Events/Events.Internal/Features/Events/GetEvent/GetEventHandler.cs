using Events.Internal.Domain;
using Events.Internal.Infrastructure;
using Events.Internal.Infrastructure.Caching;
using Events.Internal.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Ticketing.SharedKernel;

namespace Events.Internal.Features.Events.GetEvent;

/// <summary>
/// Response DTO đầy đủ cho một sự kiện.
/// </summary>
internal sealed record EventDetailResponse(
    Guid Id,
    string Title,
    string Slug,
    string? Description,
    string? CoverImageUrl,
    DateTime StartsAt,
    DateTime EndsAt,
    string Status,
    string? RejectReason,
    decimal? MinPrice,
    decimal? MaxPrice,
    CategoryDto Category,
    VenueDto Venue,
    DateTime CreatedAt);

internal sealed record CategoryDto(Guid Id, string Name, string Slug);
internal sealed record VenueDto(Guid Id, string Name, string Address, string City, double? Latitude, double? Longitude, int? Capacity);

internal sealed class GetEventHandler(
    EventsDbContext db,
    IEventsCacheService? cache = null,
    IR2StorageService? storageService = null,
    ILogger<GetEventHandler>? logger = null)
{
    public Task<Result<EventDetailResponse>> HandleAsync(
        Guid eventId,
        CancellationToken cancellationToken = default) =>
        HandleAsync(eventId, currentUserId: null, isAdmin: false, cancellationToken);

    public async Task<Result<EventDetailResponse>> HandleAsync(
        Guid eventId,
        Guid? currentUserId,
        bool isAdmin,
        CancellationToken cancellationToken = default)
    {
        if (cache is not null && !isAdmin && !currentUserId.HasValue)
        {
            var cached = await cache.GetEventDetailAsync(eventId, cancellationToken);
            if (cached is not null && IsPublicStatus(cached.Status))
                return Result.Success(cached with { RejectReason = null });
        }

        var @event = await db.Events
            .Include(e => e.Category)
            .Include(e => e.Venue)
            .FirstOrDefaultAsync(e => e.Id == eventId, cancellationToken);

        if (@event is null)
            return Result.NotFound<EventDetailResponse>("Sự kiện không tồn tại.");

        var canViewPrivileged = isAdmin || (currentUserId.HasValue && @event.OrganizerId == currentUserId.Value);
        if (!IsPublicStatus(@event.Status) && !canViewPrivileged)
            return Result.NotFound<EventDetailResponse>("Sự kiện không tồn tại.");

        var coverImageUrl = await CoverImageUrlResolver.ResolveAsync(
            @event.CoverImageKey,
            storageService,
            logger,
            @event.Id,
            cancellationToken);
        var response = MapToResponse(@event, includeRejectReason: canViewPrivileged, coverImageUrl);

        if (cache is not null && IsPublicStatus(@event.Status))
        {
            await cache.SetEventDetailAsync(response with { RejectReason = null }, cancellationToken: cancellationToken);
        }

        return Result.Success(response);
    }

    public Task<Result<EventDetailResponse>> HandleBySlugAsync(
        string slug,
        CancellationToken cancellationToken = default) =>
        HandleBySlugAsync(slug, currentUserId: null, isAdmin: false, cancellationToken);

    public async Task<Result<EventDetailResponse>> HandleBySlugAsync(
        string slug,
        Guid? currentUserId,
        bool isAdmin,
        CancellationToken cancellationToken = default)
    {
        if (cache is not null && !isAdmin && !currentUserId.HasValue)
        {
            var cached = await cache.GetEventBySlugAsync(slug, cancellationToken);
            if (cached is not null && IsPublicStatus(cached.Status))
                return Result.Success(cached with { RejectReason = null });
        }

        var @event = await db.Events
            .Include(e => e.Category)
            .Include(e => e.Venue)
            .FirstOrDefaultAsync(e => e.Slug == slug, cancellationToken);

        if (@event is null)
            return Result.NotFound<EventDetailResponse>("Sự kiện không tồn tại.");

        var canViewPrivileged = isAdmin || (currentUserId.HasValue && @event.OrganizerId == currentUserId.Value);
        if (!IsPublicStatus(@event.Status) && !canViewPrivileged)
            return Result.NotFound<EventDetailResponse>("Sự kiện không tồn tại.");

        var coverImageUrl = await CoverImageUrlResolver.ResolveAsync(
            @event.CoverImageKey,
            storageService,
            logger,
            @event.Id,
            cancellationToken);
        var response = MapToResponse(@event, includeRejectReason: canViewPrivileged, coverImageUrl);

        if (cache is not null && IsPublicStatus(@event.Status))
        {
            await cache.SetEventDetailAsync(response with { RejectReason = null }, cancellationToken: cancellationToken);
        }

        return Result.Success(response);
    }

    private static bool IsPublicStatus(string status) =>
        string.Equals(status, EventStatus.OnSale, StringComparison.Ordinal) ||
        string.Equals(status, EventStatus.Ended, StringComparison.Ordinal);

    private static EventDetailResponse MapToResponse(Event @event, bool includeRejectReason, string? coverImageUrl) => new(
        @event.Id,
        @event.Title,
        @event.Slug,
        @event.Description,
        CoverImageUrl: coverImageUrl,
        @event.StartsAt,
        @event.EndsAt,
        @event.Status,
        includeRejectReason ? @event.RejectReason : null,
        @event.MinPrice,
        @event.MaxPrice,
        new CategoryDto(@event.Category.Id, @event.Category.Name, @event.Category.Slug),
        new VenueDto(
            @event.Venue.Id,
            @event.Venue.Name,
            @event.Venue.Address,
            @event.Venue.City,
            @event.Venue.Latitude,
            @event.Venue.Longitude,
            @event.Venue.Capacity),
        @event.CreatedAt);
}
