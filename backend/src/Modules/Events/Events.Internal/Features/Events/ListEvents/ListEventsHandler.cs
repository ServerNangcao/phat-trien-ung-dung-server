using Events.Internal.Domain;
using Events.Internal.Infrastructure;
using Events.Internal.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Ticketing.SharedKernel;

namespace Events.Internal.Features.Events.ListEvents;

/// <summary>
/// Query params để lọc + phân trang danh sách sự kiện công khai (OnSale).
/// </summary>
internal sealed record ListEventsQuery(
    string? Status = null,
    Guid? CategoryId = null,
    string? City = null,
    decimal? MinPrice = null,
    decimal? MaxPrice = null,
    string? Search = null,
    int Page = 1,
    int PageSize = 20,
    string? Category = null);

internal sealed record EventSummaryResponse(
    Guid Id,
    string Title,
    string Slug,
    string? CoverImageKey,
    DateTime StartsAt,
    DateTime EndsAt,
    string Status,
    decimal? MinPrice,
    decimal? MaxPrice,
    string CategoryName,
    string VenueCity,
    string? CoverImageUrl = null);

internal sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize)
{
    public int TotalPages => (int)Math.Ceiling((double)TotalCount / PageSize);
    public bool HasNextPage => Page < TotalPages;
    public bool HasPreviousPage => Page > 1;
}

internal sealed class ListEventsHandler(
    EventsDbContext db,
    IR2StorageService? storageService = null,
    ILogger<ListEventsHandler>? logger = null)
{
    private const int MaxPageSize = 100;

    public async Task<Result<PagedResult<EventSummaryResponse>>> HandleAsync(
        ListEventsQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query.Page < 1 || query.PageSize < 1 || query.PageSize > MaxPageSize)
            return Result.Validation<PagedResult<EventSummaryResponse>>(
                $"Page phải >= 1, PageSize phải từ 1 đến {MaxPageSize}.");

        var q = db.Events
            .Include(e => e.Category)
            .Include(e => e.Venue)
            .AsQueryable();

        // Lọc theo Status: Chỉ cho phép các trạng thái công khai (OnSale hoặc Ended)
        // Ngăn chặn người dùng public truy vấn Draft, PendingApproval, Rejected
        if (string.Equals(query.Status, EventStatus.Ended, StringComparison.OrdinalIgnoreCase))
            q = q.Where(e => e.Status == EventStatus.Ended);
        else
            q = q.Where(e => e.Status == EventStatus.OnSale);

        // Lọc theo Category
        if (query.CategoryId.HasValue)
            q = q.Where(e => e.CategoryId == query.CategoryId.Value);
        else if (!string.IsNullOrWhiteSpace(query.Category) && query.Category != "Tất cả")
        {
            var cat = EscapeLikePattern(query.Category.Trim());
            q = q.Where(e => e.Category.Name == query.Category.Trim() || EF.Functions.ILike(e.Category.Name, $"%{cat}%"));
        }

        // Lọc theo thành phố
        if (!string.IsNullOrWhiteSpace(query.City))
            q = q.Where(e => e.Venue.City == query.City);

        // Lọc theo khoảng giá
        if (query.MinPrice.HasValue)
            q = q.Where(e => e.MaxPrice == null || e.MaxPrice >= query.MinPrice.Value);

        if (query.MaxPrice.HasValue)
            q = q.Where(e => e.MinPrice == null || e.MinPrice <= query.MaxPrice.Value);

        // Full-text search theo title (case-insensitive)
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var escapedSearch = EscapeLikePattern(query.Search.Trim());
            q = q.Where(e => EF.Functions.ILike(e.Title, $"%{escapedSearch}%"));
        }

        // Sắp xếp theo thời gian bắt đầu
        q = q.OrderBy(e => e.StartsAt);

        var totalCount = await q.CountAsync(cancellationToken);

        var rows = await q
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(e => new
            {
                e.Id,
                e.Title,
                e.Slug,
                e.CoverImageKey,
                e.StartsAt,
                e.EndsAt,
                e.Status,
                e.MinPrice,
                e.MaxPrice,
                CategoryName = e.Category.Name,
                VenueCity = e.Venue.City
            })
            .ToListAsync(cancellationToken);

        var items = new List<EventSummaryResponse>(rows.Count);
        foreach (var row in rows)
        {
            var coverImageUrl = await CoverImageUrlResolver.ResolveAsync(
                row.CoverImageKey,
                storageService,
                logger,
                row.Id,
                cancellationToken);

            items.Add(new EventSummaryResponse(
                row.Id,
                row.Title,
                row.Slug,
                row.CoverImageKey,
                row.StartsAt,
                row.EndsAt,
                row.Status,
                row.MinPrice,
                row.MaxPrice,
                row.CategoryName,
                row.VenueCity,
                coverImageUrl));
        }

        return Result.Success(new PagedResult<EventSummaryResponse>(
            items,
            totalCount,
            query.Page,
            query.PageSize));
    }

    private static string EscapeLikePattern(string input) =>
        input.Replace(@"\", @"\\", StringComparison.Ordinal)
             .Replace("%", @"\%", StringComparison.Ordinal)
             .Replace("_", @"\_", StringComparison.Ordinal);
}
