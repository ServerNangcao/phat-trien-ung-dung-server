using System.Security.Claims;
using CheckIn.Internal.Api;
using CheckIn.Internal.Application;
using CheckIn.Internal.Infrastructure;
using Events.Contracts;
using Events.Internal.Api;
using Events.Internal.Domain;
using Events.Internal.Features.Events.GetEvent;
using Events.Internal.Features.Storage;
using Events.Internal.Infrastructure;
using Events.Internal.Infrastructure.Storage;
using Identity.Internal.Api;
using Identity.Internal.Application.Services;
using Identity.Internal.Domain;
using Identity.Internal.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orders.Internal.Api;
using Orders.Internal.Domain;
using Orders.Internal.Infrastructure;
using Ticketing.Api.Middlewares;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core.Storage;
using Ticketing.Internal.Application;
using Ticketing.Internal.Domain;
using Ticketing.Internal.Infrastructure;
using Ticketing.SharedKernel;
using Xunit;

namespace Integration.Tests;

public class SecurityRemediationTests : IDisposable
{
    private readonly SqliteConnection _eventsConn;
    private readonly SqliteConnection _ticketingConn;
    private readonly SqliteConnection _checkInConn;
    private readonly SqliteConnection _ordersConn;
    private readonly EventsDbContext _eventsDb;
    private readonly TicketingDbContext _ticketingDb;
    private readonly CheckInDbContext _checkInDb;
    private readonly OrdersDbContext _ordersDb;
    private readonly string _qrKey;

    private static readonly Guid CategoryMusicId = new("20000000-0000-0000-0000-000000000001");

    public SecurityRemediationTests()
    {
        _qrKey = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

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

        _ordersConn = new SqliteConnection("DataSource=:memory:");
        _ordersConn.Open();
        _ordersDb = new OrdersDbContext(new DbContextOptionsBuilder<OrdersDbContext>().UseSqlite(_ordersConn).Options);
        _ordersDb.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _ordersDb.Dispose();
        _checkInDb.Dispose();
        _ticketingDb.Dispose();
        _eventsDb.Dispose();
        _ordersConn.Dispose();
        _checkInConn.Dispose();
        _ticketingConn.Dispose();
        _eventsConn.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ConfirmReservationAsync_SucceedsOnce_AndRejectsWrongOwnerOrExpired()
    {
        var ticketing = new TicketingService(_ticketingDb, new QrSigner(_qrKey), NullLogger<TicketingService>.Instance);
        var eventId = Guid.NewGuid();
        var tier = TicketType.Create(eventId, "VIP", 300_000m, 10, 4);
        _ticketingDb.TicketTypes.Add(tier);
        await _ticketingDb.SaveChangesAsync();

        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var reservation = await ticketing.ReserveAsync(ownerId, eventId, tier.Id, 2, Guid.NewGuid().ToString("N"));

        Assert.False(await ticketing.ConfirmReservationAsync(reservation.Id, otherUserId));
        Assert.True(await ticketing.ConfirmReservationAsync(reservation.Id, ownerId));
        Assert.False(await ticketing.ConfirmReservationAsync(reservation.Id, ownerId));

        // Expired reservation must not confirm
        var expired = Reservation.Create(ownerId, eventId, DateTime.UtcNow.AddMinutes(-1), Guid.NewGuid().ToString("N"));
        expired.AddItem(tier.Id, 1);
        _ticketingDb.Reservations.Add(expired);
        await _ticketingDb.SaveChangesAsync();

        Assert.False(await ticketing.ConfirmReservationAsync(expired.Id, ownerId));
    }

    [Fact]
    public async Task CheckInAccessControl_EnforcesAssignedStaffAndEventOwner()
    {
        var organizerId = Guid.NewGuid();
        var assignedStaffId = Guid.NewGuid();
        var unassignedStaffId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var venue = Venue.Create("Test Venue", "123 Street", "HCM", 100);
        _eventsDb.Venues.Add(venue);
        await _eventsDb.SaveChangesAsync();

        var ev = Event.Create(organizerId, CategoryMusicId, venue.Id, "CheckIn Concert", "checkin-concert", null,
            DateTime.UtcNow.AddDays(1), DateTime.UtcNow.AddDays(2));
        _eventsDb.Events.Add(ev);
        await _eventsDb.SaveChangesAsync();

        var eventsApi = new EventsModuleApi(_eventsDb);
        var checkInService = new CheckInService(
            _checkInDb,
            new TicketingService(_ticketingDb, new QrSigner(_qrKey), NullLogger<TicketingService>.Instance),
            NullLogger<CheckInService>.Instance,
            eventsApi);

        await checkInService.AssignStaffAsync(ev.Id, assignedStaffId.ToString());

        var staffAssignedUser = MakePrincipal(assignedStaffId, "Staff");
        var staffUnassignedUser = MakePrincipal(unassignedStaffId, "Staff");
        var ownerOrganizerUser = MakePrincipal(organizerId, "Organizer");
        var adminUser = MakePrincipal(Guid.NewGuid(), "Admin");
        var customerUser = MakePrincipal(customerId, "Customer");

        Assert.True(await CheckInModule.CanAccessEventForCheckInAsync(staffAssignedUser, assignedStaffId, ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInModule.CanAccessEventForCheckInAsync(staffUnassignedUser, unassignedStaffId, ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInModule.CanAccessEventForCheckInAsync(ownerOrganizerUser, organizerId, ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInModule.CanAccessEventForCheckInAsync(adminUser, Guid.NewGuid(), ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInModule.CanAccessEventForCheckInAsync(customerUser, customerId, ev.Id, eventsApi, CancellationToken.None));
    }

    [Fact]
    public void IdentityModule_InProduction_RejectsEmptyOrPlaceholderJwtSecret()
    {
        var emptyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=test",
                ["Jwt:Secret"] = ""
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddIdentityModule(emptyConfig));

        var placeholderSecret = "SuperSecretKey" + "AtLeast32Characters!!";
        var placeholderConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=test",
                ["Jwt:Secret"] = placeholderSecret
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddIdentityModule(placeholderConfig));
    }

    [Fact]
    public async Task ConfirmCoverImageUploadHandler_RejectsTraversalAndOversizedFiles()
    {
        var organizerId = Guid.NewGuid();
        var venue = Venue.Create("R2 Venue", "Addr", "HCM", 100);
        _eventsDb.Venues.Add(venue);
        await _eventsDb.SaveChangesAsync();

        var ev = Event.Create(organizerId, CategoryMusicId, venue.Id, "Upload Test", "upload-test", null,
            DateTime.UtcNow.AddDays(2), DateTime.UtcNow.AddDays(3));
        _eventsDb.Events.Add(ev);
        await _eventsDb.SaveChangesAsync();

        var fakeStorage = new StubR2Storage(new StoredObjectMetadata(10 * 1024 * 1024, "image/jpeg"));
        var handler = new ConfirmCoverImageUploadHandler(_eventsDb, cache: null, storageService: fakeStorage);

        var traversalResult = await handler.HandleAsync(ev.Id, organizerId, $"events/{ev.Id}/../secret.txt");
        Assert.False(traversalResult.IsSuccess);
        Assert.Equal(ErrorCodes.Validation, traversalResult.ErrorCode);

        var wrongNameResult = await handler.HandleAsync(ev.Id, organizerId, $"events/{ev.Id}/malware.html");
        Assert.False(wrongNameResult.IsSuccess);
        Assert.Equal(ErrorCodes.Validation, wrongNameResult.ErrorCode);

        var oversizedResult = await handler.HandleAsync(ev.Id, organizerId, $"events/{ev.Id}/cover.jpg");
        Assert.False(oversizedResult.IsSuccess);
        Assert.Equal(ErrorCodes.Validation, oversizedResult.ErrorCode);
        Assert.True(fakeStorage.Deleted);

        fakeStorage.Metadata = new StoredObjectMetadata(256_000, "image/png");
        var validResult = await handler.HandleAsync(ev.Id, organizerId, $"events/{ev.Id}/cover.png");
        Assert.True(validResult.IsSuccess);
    }

    [Fact]
    public async Task GetEventHandler_HidesDraftAndRejectedFromPublic_AllowsOwnerAndAdmin()
    {
        var organizerId = Guid.NewGuid();
        var venue = Venue.Create("Visibility Venue", "Addr", "HCM", 100);
        _eventsDb.Venues.Add(venue);
        await _eventsDb.SaveChangesAsync();

        var rejectedEvent = Event.Create(organizerId, CategoryMusicId, venue.Id, "Hidden Event", "hidden-event", null,
            DateTime.UtcNow.AddDays(5), DateTime.UtcNow.AddDays(6));
        rejectedEvent.SubmitForApproval();
        rejectedEvent.Reject("Internal moderation note");
        _eventsDb.Events.Add(rejectedEvent);
        await _eventsDb.SaveChangesAsync();

        var handler = new GetEventHandler(_eventsDb);

        var publicResult = await handler.HandleAsync(rejectedEvent.Id);
        Assert.False(publicResult.IsSuccess);
        Assert.Equal(ErrorCodes.NotFound, publicResult.ErrorCode);

        var otherUserResult = await handler.HandleAsync(rejectedEvent.Id, currentUserId: Guid.NewGuid(), isAdmin: false);
        Assert.False(otherUserResult.IsSuccess);

        var ownerResult = await handler.HandleAsync(rejectedEvent.Id, currentUserId: organizerId, isAdmin: false);
        Assert.True(ownerResult.IsSuccess);
        Assert.Equal("Internal moderation note", ownerResult.Value.RejectReason);

        var adminResult = await handler.HandleAsync(rejectedEvent.Id, currentUserId: null, isAdmin: true);
        Assert.True(adminResult.IsSuccess);
    }

    [Fact]
    public async Task SecurityHeadersMiddleware_SetsCspAndPermissionsPolicy()
    {
        var context = new DefaultHttpContext();
        var middleware = new SecurityHeadersMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context);

        Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("DENY", context.Response.Headers["X-Frame-Options"].ToString());
        Assert.Contains("default-src 'none'", context.Response.Headers["Content-Security-Policy"].ToString());
        Assert.False(string.IsNullOrWhiteSpace(context.Response.Headers["Permissions-Policy"].ToString()));
    }

    [Fact]
    public async Task OrdersTwoStepCheckout_EnforcesOwnershipCreatesPendingThenIssuesTicketsOnlyOnConfirm()
    {
        var organizerId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var attackerId = Guid.NewGuid();

        var venue = Venue.Create("Concert Hall", "1 Street", "HCM", 500);
        _eventsDb.Venues.Add(venue);
        await _eventsDb.SaveChangesAsync();

        var ev = Event.Create(organizerId, CategoryMusicId, venue.Id, "Two Step Event", "two-step-event", null,
            DateTime.UtcNow.AddDays(3), DateTime.UtcNow.AddDays(4));
        ev.SubmitForApproval();
        ev.Approve();
        _eventsDb.Events.Add(ev);
        await _eventsDb.SaveChangesAsync();

        var tier = TicketType.Create(ev.Id, "Standard", 200_000m, 10, 4);
        _ticketingDb.TicketTypes.Add(tier);
        await _ticketingDb.SaveChangesAsync();

        var eventsApi = new EventsModuleApi(_eventsDb);
        var ticketing = new TicketingService(_ticketingDb, new QrSigner(_qrKey), NullLogger<TicketingService>.Instance, eventsApi);
        var reservation = await ticketing.ReserveAsync(customerId, ev.Id, tier.Id, 2, Guid.NewGuid().ToString("N"));

        // Attacker cannot create an order for another user's reservation
        var attackerContext = new DefaultHttpContext { User = MakePrincipal(attackerId, "Customer") };
        var attackerResult = await OrdersModule.CreateOrderAsync(
            attackerContext,
            new CheckoutOrderRequest(reservation.Id, "Attacker", "attacker@example.com"),
            _ordersDb,
            ticketing,
            CancellationToken.None);
        Assert.IsType<ForbidHttpResult>(attackerResult);

        // Owner creates Pending order (no tickets issued yet)
        var ownerContext = new DefaultHttpContext { User = MakePrincipal(customerId, "Customer") };
        var createResult = await OrdersModule.CreateOrderAsync(
            ownerContext,
            new CheckoutOrderRequest(reservation.Id, "Owner", "owner@example.com"),
            _ordersDb,
            ticketing,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(createResult).StatusCode);
        var pendingOrder = await _ordersDb.Orders.SingleAsync(o => o.ReservationId == reservation.Id);
        Assert.Equal(OrderStatus.Pending, pendingOrder.Status);
        Assert.Empty(await _ticketingDb.Tickets.ToListAsync());

        // Confirm mock disabled outside Simulated mode
        var disabledConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Payment:Mode"] = "" }).Build();
        var disabledResult = await OrdersModule.ConfirmMockOrderPaymentAsync(
            pendingOrder.Id, ownerContext, disabledConfig, _ordersDb, ticketing, eventsApi, CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeHttpResult>(disabledResult).StatusCode);

        // Confirm mock succeeds in Simulated mode -> Reservation Confirmed + Order Paid + 2 Tickets issued
        var simConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Payment:Mode"] = "Simulated" }).Build();
        var confirmResult = await OrdersModule.ConfirmMockOrderPaymentAsync(
            pendingOrder.Id, ownerContext, simConfig, _ordersDb, ticketing, eventsApi, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(confirmResult).StatusCode);

        await _ordersDb.Entry(pendingOrder).ReloadAsync();
        Assert.Equal(OrderStatus.Paid, pendingOrder.Status);
        var updatedReservation = await _ticketingDb.Reservations.AsNoTracking().SingleAsync(r => r.Id == reservation.Id);
        Assert.Equal(ReservationStatus.Confirmed, updatedReservation.Status);
        Assert.Equal(2, await _ticketingDb.Tickets.CountAsync(t => t.OrderId == pendingOrder.Id));
    }

    [Fact]
    public async Task OrdersTwoStepCancel_CancelsOrderAndReleasesStock()
    {
        var customerId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var tier = TicketType.Create(eventId, "GA", 150_000m, 10, 4);
        _ticketingDb.TicketTypes.Add(tier);
        await _ticketingDb.SaveChangesAsync();

        var ticketing = new TicketingService(_ticketingDb, new QrSigner(_qrKey), NullLogger<TicketingService>.Instance);
        var reservation = await ticketing.ReserveAsync(customerId, eventId, tier.Id, 3, Guid.NewGuid().ToString("N"));
        var ownerContext = new DefaultHttpContext { User = MakePrincipal(customerId, "Customer") };

        await OrdersModule.CreateOrderAsync(
            ownerContext,
            new CheckoutOrderRequest(reservation.Id, "Owner", "owner@example.com"),
            _ordersDb,
            ticketing,
            CancellationToken.None);

        var order = await _ordersDb.Orders.SingleAsync(o => o.ReservationId == reservation.Id);
        var cancelResult = await OrdersModule.CancelPendingOrderAsync(order.Id, ownerContext, _ordersDb, ticketing, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(cancelResult).StatusCode);

        await _ordersDb.Entry(order).ReloadAsync();
        Assert.Equal(OrderStatus.Cancelled, order.Status);

        await _ticketingDb.Entry(tier).ReloadAsync();
        Assert.Equal(0, tier.ReservedQuantity);
        Assert.Equal(10, tier.AvailableQuantity);
    }

    [Fact]
    public async Task GetOrderDetailAsync_IncludesCustomerNameAndCustomerEmail()
    {
        var customerId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var tier = TicketType.Create(eventId, "VIP", 250_000m, 10, 4);
        _ticketingDb.TicketTypes.Add(tier);
        await _ticketingDb.SaveChangesAsync();

        var ticketing = new TicketingService(_ticketingDb, new QrSigner(_qrKey), NullLogger<TicketingService>.Instance);
        var eventsApi = new EventsModuleApi(_eventsDb);
        var reservation = await ticketing.ReserveAsync(customerId, eventId, tier.Id, 1, Guid.NewGuid().ToString("N"));
        var ownerContext = new DefaultHttpContext { User = MakePrincipal(customerId, "Customer") };

        await OrdersModule.CreateOrderAsync(
            ownerContext,
            new CheckoutOrderRequest(reservation.Id, "Nguyễn Minh Anh", "minhanh@example.com"),
            _ordersDb,
            ticketing,
            CancellationToken.None);

        var order = await _ordersDb.Orders.SingleAsync(o => o.ReservationId == reservation.Id);
        var detailResult = await OrdersModule.GetOrderDetailAsync(
            order.Id,
            ownerContext,
            _ordersDb,
            ticketing,
            eventsApi,
            CancellationToken.None);

        var valueResult = Assert.IsAssignableFrom<IValueHttpResult>(detailResult);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(valueResult.Value);
        Assert.Equal("Nguyễn Minh Anh", json.GetProperty("customerName").GetString());
        Assert.Equal("minhanh@example.com", json.GetProperty("customerEmail").GetString());
    }

    [Fact]
    public void PasswordResetOtpService_UsesHmacWhenSecretConfigured()
    {
        var runtimeSecret = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var plainSha = PasswordResetOtpService.HashCode("USER@EXAMPLE.COM", "123456");
        var hmacHash = PasswordResetOtpService.HashCode("USER@EXAMPLE.COM", "123456", runtimeSecret);

        Assert.NotEqual(plainSha, hmacHash);
        Assert.Equal(64, hmacHash.Length);
    }

    private static ClaimsPrincipal MakePrincipal(Guid userId, string role) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, role)
        ], "TestAuth"));

    private sealed class StubR2Storage(StoredObjectMetadata? metadata) : IR2StorageService
    {
        public StoredObjectMetadata? Metadata { get; set; } = metadata;
        public bool Deleted { get; private set; }

        public Task<string> GeneratePresignedPutUrlAsync(string objectKey, string contentType, int expiresInMinutes = 15, CancellationToken cancellationToken = default) =>
            Task.FromResult("https://r2.test/put");

        public Task<string> GeneratePresignedGetUrlAsync(string objectKey, int expiresInMinutes = 60, CancellationToken cancellationToken = default) =>
            Task.FromResult("https://r2.test/get");

        public Task<StoredObjectMetadata?> GetObjectMetadataAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Metadata);

        public Task DeleteObjectAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            Deleted = true;
            return Task.CompletedTask;
        }
    }
}
