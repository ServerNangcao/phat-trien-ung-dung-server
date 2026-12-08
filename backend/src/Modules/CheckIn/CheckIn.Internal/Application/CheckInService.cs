using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using CheckIn.Contracts;
using CheckIn.Internal.Domain;
using CheckIn.Internal.Infrastructure;
using Events.Contracts;
using Ticketing.Contracts;

namespace CheckIn.Internal.Application;

/// <summary>
/// [TV4 - Đồng]: Service xử lý kiểm soát vé tại cổng và lưu vết check-in.
/// </summary>
internal sealed class CheckInService : ICheckInModuleApi
{
    private readonly CheckInDbContext _db;
    private readonly ITicketingModuleApi _ticketingApi;
    private readonly ILogger<CheckInService> _logger;
    private readonly IEventsModuleApi? _eventsApi;

    public CheckInService(
        CheckInDbContext db,
        ITicketingModuleApi ticketingApi,
        ILogger<CheckInService> logger,
        IEventsModuleApi? eventsApi = null)
    {
        _db = db;
        _ticketingApi = ticketingApi;
        _logger = logger;
        _eventsApi = eventsApi;
    }

    /// <summary>
    /// [TV4 - Đồng]: Lấy số lượng người tham dự đã check-in thành công vào sự kiện.
    /// </summary>
    public async Task<int> GetCheckedInCountAsync(
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        return await _db.CheckInLogs
            .AsNoTracking()
            .CountAsync(x => x.EventId == eventId && x.Result == CheckInResult.Valid, cancellationToken);
    }

    /// <summary>
    /// [TV4 - Đồng]: Soát vé tại cổng - Gọi Ticketing xác thực chữ ký HMAC và đổi trạng thái sang 'Used',
    /// lưu log kiểm soát và chống quay vòng vé.
    /// </summary>
    public async Task<CheckInResultDto> CheckInAsync(
        CheckInRequestDto request,
        string staffId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(staffId, out var staffGuid) || staffGuid == Guid.Empty)
        {
            throw new ArgumentException("StaffId phải là một Guid hợp lệ và khác rỗng.", nameof(staffId));
        }

        // 1. Gọi sang Ticketing module để xác thực mã QR (v1.) hoặc mã vé ngắn (TK-...)
        var payload = request.QrPayload?.Trim() ?? string.Empty;
        var redeem = payload.StartsWith("v1.", StringComparison.Ordinal)
            ? await _ticketingApi.RedeemTicketAsync(
                payload,
                request.EventId,
                staffId,
                cancellationToken)
            : request.EventId != Guid.Empty
                ? await _ticketingApi.RedeemTicketByCodeAsync(
                    payload,
                    request.EventId,
                    staffId,
                    cancellationToken)
                : RedeemTicketResult.Invalid("Không xác định được sự kiện cần soát vé.");

        var resultStatus = redeem.Status switch
        {
            RedeemTicketStatus.Valid => CheckInResult.Valid,
            RedeemTicketStatus.AlreadyUsed => CheckInResult.AlreadyUsed,
            RedeemTicketStatus.Cancelled => CheckInResult.Cancelled,
            _ => CheckInResult.Invalid
        };

        // 2. Ghi audit log vào CheckInLogs
        var log = CheckInLog.Create(
            redeem.TicketId,
            request.EventId,
            staffGuid,
            resultStatus,
            request.Gate);

        _db.CheckInLogs.Add(log);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("[TV4 - CheckIn]: Soát vé sự kiện {EventId}, kết quả: {Result}, nhân viên: {StaffId}",
            request.EventId, resultStatus, staffId);

        return new CheckInResultDto(
            resultStatus,
            redeem.TicketId,
            redeem.TicketTypeName,
            log.ScannedAt,
            redeem.Message ?? (resultStatus == CheckInResult.Valid ? "Vé hợp lệ" : "Vé không hợp lệ"),
            redeem.UsedAt);
    }

    /// <summary>
    /// Phân công nhân viên soát vé cho sự kiện.
    /// </summary>
    public async Task AssignStaffAsync(
        Guid eventId,
        string staffId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(staffId, out var staffGuid) || staffGuid == Guid.Empty)
        {
            throw new ArgumentException("StaffId phải là một Guid hợp lệ và khác rỗng.", nameof(staffId));
        }

        if (_eventsApi is not null)
        {
            await _eventsApi.AssignStaffAsync(eventId, staffGuid, cancellationToken);
        }

        _logger.LogInformation("Phân công nhân viên {StaffId} cho sự kiện {EventId}", staffId, eventId);
    }

    /// <summary>
    /// Lấy tổng số lượng vé đã check-in thành công vào cổng của một sự kiện.
    /// </summary>
    public async Task<EventCheckInSummaryDto> GetEventCheckInSummaryAsync(
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        var validLogsQuery = _db.CheckInLogs
            .Where(x => x.EventId == eventId && x.Result == CheckInResult.Valid);

        var totalCheckedIn = await validLogsQuery.CountAsync(cancellationToken);
        var lastScanned = totalCheckedIn > 0
            ? await validLogsQuery.MaxAsync(x => (DateTime?)x.ScannedAt, cancellationToken)
            : null;

        return new EventCheckInSummaryDto(
            EventId: eventId,
            TotalCheckedIn: totalCheckedIn,
            LastCheckInAt: lastScanned);
    }

    /// <summary>
    /// Lấy tổng lượt check-in của nhiều sự kiện.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, int>> GetCheckedInCountsByEventIdsAsync(
        IEnumerable<Guid> eventIds,
        CancellationToken cancellationToken = default)
    {
        var idList = eventIds.Distinct().ToList();
        if (idList.Count == 0)
            return new Dictionary<Guid, int>();

        var counts = await _db.CheckInLogs
            .Where(x => idList.Contains(x.EventId) && x.Result == CheckInResult.Valid)
            .GroupBy(x => x.EventId)
            .Select(g => new { EventId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.EventId, x => x.Count, cancellationToken);

        return counts;
    }
}
