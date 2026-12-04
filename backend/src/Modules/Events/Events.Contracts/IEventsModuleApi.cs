namespace Events.Contracts;

/// <summary>
/// Thông tin tóm tắt sự kiện phục vụ các module khác (Ticketing, Orders, Notifications).
/// </summary>
public sealed record EventBriefDto(
    Guid Id,
    string Title,
    string? CoverImageUrl,
    DateTime StartsAt,
    string VenueName,
    string VenueCity,
    Guid OrganizerId = default,
    string Status = "OnSale",
    int? VenueCapacity = null);

/// <summary>
/// API công khai của module Events.
/// Các module khác gọi qua interface này (in-process).
/// </summary>
public interface IEventsModuleApi
{
    /// <summary>
    /// Lấy thông tin tóm tắt của nhiều sự kiện theo danh sách ID.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, EventBriefDto>> GetEventsByIdsAsync(
        IEnumerable<Guid> eventIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lấy thông tin tóm tắt của một sự kiện theo ID.
    /// </summary>
    Task<EventBriefDto?> GetEventByIdAsync(
        Guid eventId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lấy danh sách tóm tắt các sự kiện thuộc quyền quản lý của một Organizer.
    /// </summary>
    Task<IReadOnlyList<EventBriefDto>> GetEventsByOrganizerAsync(
        Guid organizerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Phân công nhân viên soát vé cho sự kiện (idempotent).
    /// </summary>
    Task AssignStaffAsync(
        Guid eventId,
        Guid staffUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Kiểm tra nhân viên có được phân công soát vé cho sự kiện hay không.
    /// </summary>
    Task<bool> IsStaffAssignedToEventAsync(
        Guid eventId,
        Guid staffUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lấy danh sách EventId mà nhân viên được phân công soát vé.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetAssignedEventIdsForStaffAsync(
        Guid staffUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lấy danh sách các sự kiện đang mở bán (OnSale).
    /// </summary>
    Task<IReadOnlyList<EventBriefDto>> GetOnSaleEventsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lấy danh sách StaffUserId đã được phân công cho sự kiện.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetAssignedStaffIdsAsync(
        Guid eventId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gỡ phân công nhân viên soát vé khỏi sự kiện (idempotent).
    /// </summary>
    Task UnassignStaffAsync(
        Guid eventId,
        Guid staffUserId,
        CancellationToken cancellationToken = default);
}
