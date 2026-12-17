using System.Security.Claims;
using System.Text.Json;
using CheckIn.Internal.Api;
using CheckIn.Internal.Application;
using CheckIn.Internal.Domain;
using CheckIn.Internal.Infrastructure;
using Events.Internal.Api;
using Events.Internal.Domain;
using Events.Internal.Infrastructure;
using Identity.Internal.Application.Services;
using Identity.Internal.Domain;
using Identity.Internal.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Ticketing.Contracts;
using Ticketing.Internal.Application;
using Ticketing.Internal.Domain;
using Ticketing.Internal.Infrastructure;
using Xunit;

namespace Integration.Tests;

public class CheckInFlowTests : IDisposable
{
    private static readonly Guid CategoryMusicId = new("20000000-0000-0000-0000-000000000001");
    private static readonly Guid CustomerRoleId = new("10000000-0000-0000-0000-000000000001");
    private static readonly Guid StaffRoleId = new("10000000-0000-0000-0000-000000000003");

    private readonly SqliteConnection _eventsConn;
    private readonly SqliteConnection _ticketingConn;
    private readonly SqliteConnection _checkInConn;
    private readonly SqliteConnection _identityConn;

    private readonly EventsDbContext _eventsDb;
    private readonly TicketingDbContext _ticketingDb;
    private readonly CheckInDbContext _checkInDb;
    private readonly IdentityDbContext _identityDb;

    private readonly QrSigner _qrSigner;
    private readonly EventsModuleApi _eventsApi;
    private readonly IdentityModuleApi _identityApi;
    private readonly TicketingService _ticketingService;
    private readonly CheckInService _checkInService;

    public CheckInFlowTests()
    {
        var runtimeQrKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        _qrSigner = new QrSigner(runtimeQrKey);

        _eventsConn = new SqliteConnection("DataSource=:memory:");
        _eventsConn.Open();
        _eventsDb = new EventsDbContext(new DbContextOptionsBuilder<EventsDbContext>().UseSqlite(_eventsConn).Options);
        _eventsDb.Database.EnsureCreated();

        _ticketingConn = new SqliteConnection("DataSource=:memory:");
        _ticketingConn.Open();
        _ticketingDb = new TicketingDbContext(new DbContextOptionsBuilder<TicketingDbContext>().UseSqlite(_ticketingConn).Options);
        _ticketingDb.Database.EnsureCreated();

        _checkInConn = new SqliteConnection("DataSource=:memory:");
        _checkInConn.Open();
        _checkInDb = new CheckInDbContext(new DbContextOptionsBuilder<CheckInDbContext>().UseSqlite(_checkInConn).Options);
        _checkInDb.Database.EnsureCreated();

        _identityConn = new SqliteConnection("DataSource=:memory:");
        _identityConn.Open();
        _identityDb = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>().UseSqlite(_identityConn).Options);
        _identityDb.Database.EnsureCreated();

        _eventsApi = new EventsModuleApi(_eventsDb);
        _identityApi = new IdentityModuleApi(_identityDb);
        _ticketingService = new TicketingService(_ticketingDb, _qrSigner, NullLogger<TicketingService>.Instance, _eventsApi);
        _checkInService = new CheckInService(_checkInDb, _ticketingService, NullLogger<CheckInService>.Instance, _eventsApi);
    }

    public void Dispose()
    {
        _identityDb.Dispose();
        _checkInDb.Dispose();
        _ticketingDb.Dispose();
        _eventsDb.Dispose();
        _identityConn.Dispose();
        _checkInConn.Dispose();
        _ticketingConn.Dispose();
        _eventsConn.Dispose();
        GC.SuppressFinalize(this);
    }

    private static DefaultHttpContext CreateHttpContext(Guid userId, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new("sub", userId.ToString()),
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
    }

    private async Task<Event> CreateEventAsync(Guid organizerId, string title, string status = "OnSale")
    {
        var venue = Venue.Create("Test Stage", "123 Street", "TP. Hồ Chí Minh", 500);
        _eventsDb.Venues.Add(venue);
        await _eventsDb.SaveChangesAsync();

        var ev = Event.Create(
            organizerId,
            CategoryMusicId,
            venue.Id,
            title,
            $"{title.ToLowerInvariant().Replace(' ', '-')}-{Guid.NewGuid():N}"[..24],
            null,
            DateTime.UtcNow.AddDays(3),
            DateTime.UtcNow.AddDays(4));

        if (status == "PendingApproval") ev.SubmitForApproval();
        else if (status == "OnSale") ev.Approve();
        else if (status == "Ended") { ev.Approve(); ev.End(); }
        else if (status == "Cancelled") { ev.Approve(); ev.Cancel("Test cancel"); }
        else if (status == "Rejected") { ev.SubmitForApproval(); ev.Reject("Test reject"); }

        _eventsDb.Events.Add(ev);
        await _eventsDb.SaveChangesAsync();
        return ev;
    }

    private async Task<(TicketType Tier, Ticket Ticket)> IssueTicketAsync(Guid eventId, string tierName = "VIP", bool cancelled = false)
    {
        var tier = TicketType.Create(eventId, tierName, 500_000m, 100, 5);
        _ticketingDb.TicketTypes.Add(tier);
        await _ticketingDb.SaveChangesAsync();

        var ticketId = Guid.CreateVersion7();
        var code = $"TK-{ticketId:N}".ToUpperInvariant();
        var qrPayload = _qrSigner.Sign(ticketId, eventId);
        var ticket = Ticket.Issue(
            Guid.NewGuid(),
            tier.Id,
            eventId,
            Guid.NewGuid(),
            1,
            code,
            qrPayload,
            "buyer@example.com",
            ticketId);

        if (cancelled)
        {
            ticket.Cancel();
        }

        _ticketingDb.Tickets.Add(ticket);
        await _ticketingDb.SaveChangesAsync();
        return (tier, ticket);
    }

    private async Task<ApplicationUser> SeedUserAsync(string email, string fullName, Guid roleId, bool isActive = true)
    {
        var user = ApplicationUser.Create(email, fullName);
        user.NormalizedEmail = email.ToUpperInvariant();
        user.NormalizedUserName = email.ToUpperInvariant();
        user.SetActive(isActive);

        _identityDb.Users.Add(user);
        _identityDb.UserRoles.Add(new IdentityUserRole<Guid>
        {
            UserId = user.Id,
            RoleId = roleId
        });
        await _identityDb.SaveChangesAsync();
        return user;
    }

    private static JsonElement ParseJsonResult(IResult result)
    {
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, statusResult.StatusCode);
        var valueResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
        return JsonSerializer.SerializeToElement(valueResult.Value);
    }

    [Fact]
    public async Task ScanAsync_ValidTicket_ThenRescan_ReturnsValidThenUsedWithFirstUsedAtAndTicketId()
    {
        var organizerId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        var ev = await CreateEventAsync(organizerId, "Jazz Night");
        await _checkInService.AssignStaffAsync(ev.Id, staffId.ToString());
        var (_, ticket) = await IssueTicketAsync(ev.Id, "VIP");

        var staffContext = CreateHttpContext(staffId, "Staff");

        // 1. Quét vé hợp lệ
        var res1 = await CheckInEndpoints.ScanAsync(
            staffContext,
            new CheckInScanRequest(Code: ticket.QrSignature, EventId: ev.Id, Gate: "Cổng A"),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        var body1 = ParseJsonResult(res1);
        Assert.Equal("valid", body1.GetProperty("status").GetString());
        Assert.Equal(1, body1.GetProperty("count").GetInt32());
        Assert.Equal(1, body1.GetProperty("totalIssued").GetInt32());
        Assert.Equal("VIP", body1.GetProperty("ticketTypeName").GetString());

        var validLog = await _checkInDb.CheckInLogs.SingleAsync(l => l.EventId == ev.Id && l.Result == CheckInResult.Valid);
        Assert.Equal(ticket.Id, validLog.TicketId);

        // 2. Quét lại vé đó -> used kèm firstUsedAt và ticketTypeName, log có TicketId
        var res2 = await CheckInEndpoints.ScanAsync(
            staffContext,
            new CheckInScanRequest(Code: ticket.QrSignature, EventId: ev.Id, Gate: "Cổng A"),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        var body2 = ParseJsonResult(res2);
        Assert.Equal("used", body2.GetProperty("status").GetString());
        Assert.Equal(1, body2.GetProperty("count").GetInt32());
        Assert.Equal("VIP", body2.GetProperty("ticketTypeName").GetString());
        Assert.NotEqual(JsonValueKind.Null, body2.GetProperty("firstUsedAt").ValueKind);

        var usedLog = await _checkInDb.CheckInLogs.SingleAsync(l => l.EventId == ev.Id && l.Result == CheckInResult.AlreadyUsed);
        Assert.Equal(ticket.Id, usedLog.TicketId);
    }

    [Fact]
    public async Task ScanAsync_CancelledTicket_ReturnsCancelledAndLogsCancelled()
    {
        var organizerId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        var ev = await CreateEventAsync(organizerId, "Refunded Show");
        await _checkInService.AssignStaffAsync(ev.Id, staffId.ToString());
        var (_, cancelledTicket) = await IssueTicketAsync(ev.Id, "Standard", cancelled: true);

        var res = await CheckInEndpoints.ScanAsync(
            CreateHttpContext(staffId, "Staff"),
            new CheckInScanRequest(Code: cancelledTicket.QrSignature, EventId: ev.Id),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        var body = ParseJsonResult(res);
        Assert.Equal("cancelled", body.GetProperty("status").GetString());
        Assert.Equal(0, body.GetProperty("count").GetInt32());
        Assert.Equal("Standard", body.GetProperty("ticketTypeName").GetString());

        var log = await _checkInDb.CheckInLogs.SingleAsync(l => l.EventId == ev.Id);
        Assert.Equal(CheckInResult.Cancelled, log.Result);
        Assert.Equal(cancelledTicket.Id, log.TicketId);
    }

    [Fact]
    public async Task ScanAsync_TamperedQr_ReturnsInvalid()
    {
        var organizerId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        var ev = await CreateEventAsync(organizerId, "Tamper Test");
        await _checkInService.AssignStaffAsync(ev.Id, staffId.ToString());
        var (_, ticket) = await IssueTicketAsync(ev.Id);

        var tampered = ticket.QrSignature[..^4] + "0000";

        var res = await CheckInEndpoints.ScanAsync(
            CreateHttpContext(staffId, "Staff"),
            new CheckInScanRequest(Code: tampered, EventId: ev.Id),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        var body = ParseJsonResult(res);
        Assert.Equal("invalid", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ScanAsync_QrFromDifferentEvent_ReturnsWrongEventAndLogsInvalid()
    {
        var organizerId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        var selectedEvent = await CreateEventAsync(organizerId, "Selected Event");
        var otherEvent = await CreateEventAsync(organizerId, "Other Event");
        await _checkInService.AssignStaffAsync(selectedEvent.Id, staffId.ToString());

        var (_, otherTicket) = await IssueTicketAsync(otherEvent.Id);

        var res = await CheckInEndpoints.ScanAsync(
            CreateHttpContext(staffId, "Staff"),
            new CheckInScanRequest(Code: otherTicket.QrSignature, EventId: selectedEvent.Id),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        var body = ParseJsonResult(res);
        Assert.Equal("wrong_event", body.GetProperty("status").GetString());
        Assert.Contains("khác", body.GetProperty("message").GetString());

        var log = await _checkInDb.CheckInLogs.SingleAsync(l => l.EventId == selectedEvent.Id);
        Assert.Equal(CheckInResult.Invalid, log.Result);
    }

    [Fact]
    public async Task ScanAsync_ManualShortCodeWithEventId_FirstValidSecondUsed()
    {
        var organizerId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        var ev = await CreateEventAsync(organizerId, "Manual Code Event");
        await _checkInService.AssignStaffAsync(ev.Id, staffId.ToString());
        var (_, ticket) = await IssueTicketAsync(ev.Id, "Early Bird");

        var staffContext = CreateHttpContext(staffId, "Staff");

        var res1 = await CheckInEndpoints.ScanAsync(
            staffContext,
            new CheckInScanRequest(Code: ticket.Code, EventId: ev.Id),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        var body1 = ParseJsonResult(res1);
        Assert.Equal("valid", body1.GetProperty("status").GetString());
        Assert.Equal("Early Bird", body1.GetProperty("ticketTypeName").GetString());
        Assert.Equal(1, body1.GetProperty("count").GetInt32());

        var res2 = await CheckInEndpoints.ScanAsync(
            staffContext,
            new CheckInScanRequest(Code: ticket.Code.ToLowerInvariant(), EventId: ev.Id),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        var body2 = ParseJsonResult(res2);
        Assert.Equal("used", body2.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, body2.GetProperty("firstUsedAt").ValueKind);
    }

    [Fact]
    public async Task ScanAsync_UnassignedStaff_Returns403Forbid()
    {
        var organizerId = Guid.NewGuid();
        var unassignedStaffId = Guid.NewGuid();
        var ev = await CreateEventAsync(organizerId, "Restricted Event");
        var (_, ticket) = await IssueTicketAsync(ev.Id);

        var res = await CheckInEndpoints.ScanAsync(
            CreateHttpContext(unassignedStaffId, "Staff"),
            new CheckInScanRequest(Code: ticket.QrSignature, EventId: ev.Id),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);

        Assert.IsType<ForbidHttpResult>(res);
    }

    [Fact]
    public async Task GetMyEventsAsync_StaffOnlySeesAssignedActiveEvents()
    {
        var organizerId = Guid.NewGuid();
        var staffId = Guid.NewGuid();

        var assignedOnSale = await CreateEventAsync(organizerId, "Assigned OnSale", "OnSale");
        var assignedDraft = await CreateEventAsync(organizerId, "Assigned Draft", "Draft");
        var assignedCancelled = await CreateEventAsync(organizerId, "Assigned Cancelled", "Cancelled");
        var unassignedOnSale = await CreateEventAsync(organizerId, "Unassigned OnSale", "OnSale");

        await _checkInService.AssignStaffAsync(assignedOnSale.Id, staffId.ToString());
        await _checkInService.AssignStaffAsync(assignedDraft.Id, staffId.ToString());
        await _checkInService.AssignStaffAsync(assignedCancelled.Id, staffId.ToString());

        var res = await CheckInEndpoints.GetMyEventsAsync(
            CreateHttpContext(staffId, "Staff"),
            _checkInService,
            _eventsApi,
            _ticketingService,
            CancellationToken.None);

        var list = ParseJsonResult(res);
        Assert.Equal(JsonValueKind.Array, list.ValueKind);
        var item = Assert.Single(list.EnumerateArray());
        Assert.Equal(assignedOnSale.Id, item.GetProperty("id").GetGuid());
        Assert.NotEqual(unassignedOnSale.Id, item.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task AssignStaff_ValidatesOwnershipRoleStatusIdempotency_AndUnassignBlocksSubsequentScan()
    {
        var ownerOrganizerId = Guid.NewGuid();
        var otherOrganizerId = Guid.NewGuid();
        var onSaleEvent = await CreateEventAsync(ownerOrganizerId, "Active Show", "OnSale");
        var cancelledEvent = await CreateEventAsync(ownerOrganizerId, "Cancelled Show", "Cancelled");
        var endedEvent = await CreateEventAsync(ownerOrganizerId, "Ended Show", "Ended");

        var staffUser = await SeedUserAsync("staff1@example.com", "Staff One", StaffRoleId, isActive: true);
        var customerUser = await SeedUserAsync("cust1@example.com", "Customer One", CustomerRoleId, isActive: true);
        var lockedStaff = await SeedUserAsync("locked@example.com", "Locked Staff", StaffRoleId, isActive: false);

        // User không tồn tại -> 404
        var notFoundRes = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            onSaleEvent.Id,
            new AssignStaffApiRequest(Email: "missing@example.com"),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<IStatusCodeHttpResult>(notFoundRes).StatusCode);

        // Organizer không sở hữu sự kiện -> 403
        var forbidRes = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(otherOrganizerId, "Organizer"),
            onSaleEvent.Id,
            new AssignStaffApiRequest(Email: staffUser.Email),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        Assert.IsType<ForbidHttpResult>(forbidRes);

        // User không có role Staff -> 422
        var nonStaffRes = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            onSaleEvent.Id,
            new AssignStaffApiRequest(Email: customerUser.Email),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, Assert.IsAssignableFrom<IStatusCodeHttpResult>(nonStaffRes).StatusCode);

        // User bị khóa -> 422
        var lockedRes = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            onSaleEvent.Id,
            new AssignStaffApiRequest(Email: lockedStaff.Email),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, Assert.IsAssignableFrom<IStatusCodeHttpResult>(lockedRes).StatusCode);

        // Sự kiện đã hủy -> 409
        var conflictRes = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            cancelledEvent.Id,
            new AssignStaffApiRequest(Email: staffUser.Email),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<IStatusCodeHttpResult>(conflictRes).StatusCode);

        // Sự kiện đã kết thúc -> 409
        var endedConflictRes = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            endedEvent.Id,
            new AssignStaffApiRequest(Email: staffUser.Email),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<IStatusCodeHttpResult>(endedConflictRes).StatusCode);

        // Gán hợp lệ & idempotent (gán 2 lần đều 204, danh sách chỉ có 1)
        var ok1 = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            onSaleEvent.Id,
            new AssignStaffApiRequest(Email: staffUser.Email),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        var ok2 = await EventStaffEndpoints.AssignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            onSaleEvent.Id,
            new AssignStaffApiRequest(Email: staffUser.Email),
            _checkInService,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(ok1).StatusCode);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(ok2).StatusCode);

        var listRes = await EventStaffEndpoints.GetEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            onSaleEvent.Id,
            _eventsApi,
            _identityApi,
            CancellationToken.None);
        var staffList = ParseJsonResult(listRes);
        var singleStaff = Assert.Single(staffList.EnumerateArray());
        Assert.Equal(staffUser.Id, singleStaff.GetProperty("staffId").GetGuid());
        Assert.Equal("staff1@example.com", singleStaff.GetProperty("email").GetString());

        // Gỡ phân công -> 204
        var unassignRes = await EventStaffEndpoints.UnassignEventStaffAsync(
            CreateHttpContext(ownerOrganizerId, "Organizer"),
            onSaleEvent.Id,
            staffUser.Id,
            _eventsApi,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(unassignRes).StatusCode);

        // Staff đã bị gỡ quét tiếp -> nhận 403
        var (_, ticket) = await IssueTicketAsync(onSaleEvent.Id);
        var postUnassignScan = await CheckInEndpoints.ScanAsync(
            CreateHttpContext(staffUser.Id, "Staff"),
            new CheckInScanRequest(Code: ticket.QrSignature, EventId: onSaleEvent.Id),
            _checkInService,
            _eventsApi,
            _ticketingService,
            _checkInDb,
            CancellationToken.None);
        Assert.IsType<ForbidHttpResult>(postUnassignScan);
    }
}
