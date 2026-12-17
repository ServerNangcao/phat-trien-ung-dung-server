using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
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
using Identity.Internal.Application.DTOs;
using Identity.Internal.Application.Services;
using Identity.Internal.Application.Validators;
using Identity.Internal.Domain;
using Identity.Internal.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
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

        Assert.True(await CheckInEndpoints.CanAccessEventForCheckInAsync(staffAssignedUser, assignedStaffId, ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInEndpoints.CanAccessEventForCheckInAsync(staffUnassignedUser, unassignedStaffId, ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInEndpoints.CanAccessEventForCheckInAsync(ownerOrganizerUser, organizerId, ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInEndpoints.CanAccessEventForCheckInAsync(adminUser, Guid.NewGuid(), ev.Id, eventsApi, CancellationToken.None));
        Assert.False(await CheckInEndpoints.CanAccessEventForCheckInAsync(customerUser, customerId, ev.Id, eventsApi, CancellationToken.None));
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
        var attackerResult = await OrderEndpoints.CreateOrderAsync(
            attackerContext,
            new CheckoutOrderRequest(reservation.Id, "Attacker", "attacker@example.com"),
            _ordersDb,
            ticketing,
            CancellationToken.None);
        Assert.IsType<ForbidHttpResult>(attackerResult);

        // Owner creates Pending order (no tickets issued yet)
        var ownerContext = new DefaultHttpContext { User = MakePrincipal(customerId, "Customer") };
        var createResult = await OrderEndpoints.CreateOrderAsync(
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
        var disabledResult = await OrderEndpoints.ConfirmMockOrderPaymentAsync(
            pendingOrder.Id, ownerContext, disabledConfig, _ordersDb, ticketing, eventsApi, CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeHttpResult>(disabledResult).StatusCode);

        // Confirm mock succeeds in Simulated mode -> Reservation Confirmed + Order Paid + 2 Tickets issued
        var simConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Payment:Mode"] = "Simulated" }).Build();
        var confirmResult = await OrderEndpoints.ConfirmMockOrderPaymentAsync(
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

        await OrderEndpoints.CreateOrderAsync(
            ownerContext,
            new CheckoutOrderRequest(reservation.Id, "Owner", "owner@example.com"),
            _ordersDb,
            ticketing,
            CancellationToken.None);

        var order = await _ordersDb.Orders.SingleAsync(o => o.ReservationId == reservation.Id);
        var cancelResult = await OrderEndpoints.CancelPendingOrderAsync(order.Id, ownerContext, _ordersDb, ticketing, CancellationToken.None);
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

        await OrderEndpoints.CreateOrderAsync(
            ownerContext,
            new CheckoutOrderRequest(reservation.Id, "Nguyễn Minh Anh", "minhanh@example.com"),
            _ordersDb,
            ticketing,
            CancellationToken.None);

        var order = await _ordersDb.Orders.SingleAsync(o => o.ReservationId == reservation.Id);
        var detailResult = await OrderEndpoints.GetOrderDetailAsync(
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

    [Fact]
    public async Task GetCoverImageUrlHandler_HidesNonPublicEvents_AllowsOwnerAndAdmin()
    {
        var organizerId = Guid.NewGuid();
        var venue = Venue.Create("Cover Venue", "Addr", "HCM", 100);
        _eventsDb.Venues.Add(venue);
        await _eventsDb.SaveChangesAsync();

        var draftEvent = Event.Create(organizerId, CategoryMusicId, venue.Id, "Draft Cover", "draft-cover", null,
            DateTime.UtcNow.AddDays(4), DateTime.UtcNow.AddDays(5));
        draftEvent.SetCoverImage($"events/{draftEvent.Id}/cover.jpg");
        _eventsDb.Events.Add(draftEvent);
        await _eventsDb.SaveChangesAsync();

        var handler = new GetCoverImageUrlHandler(_eventsDb, new StubR2Storage(null));

        var anonResult = await handler.HandleAsync(draftEvent.Id);
        Assert.False(anonResult.IsSuccess);
        Assert.Equal(ErrorCodes.NotFound, anonResult.ErrorCode);

        var otherUserResult = await handler.HandleAsync(draftEvent.Id, currentUserId: Guid.NewGuid(), isAdmin: false);
        Assert.False(otherUserResult.IsSuccess);
        Assert.Equal(ErrorCodes.NotFound, otherUserResult.ErrorCode);

        var ownerResult = await handler.HandleAsync(draftEvent.Id, currentUserId: organizerId, isAdmin: false);
        Assert.True(ownerResult.IsSuccess);
        Assert.Equal("https://r2.test/get", ownerResult.Value);

        var adminResult = await handler.HandleAsync(draftEvent.Id, currentUserId: null, isAdmin: true);
        Assert.True(adminResult.IsSuccess);
        Assert.Equal("https://r2.test/get", adminResult.Value);
    }

    [Fact]
    public async Task ReserveAsync_EnforcesMaxActiveReservationsPerCustomer()
    {
        var ticketing = new TicketingService(_ticketingDb, new QrSigner(_qrKey), NullLogger<TicketingService>.Instance);
        var eventId = Guid.NewGuid();
        var tier = TicketType.Create(eventId, "Standard", 100_000m, 50, 4);
        _ticketingDb.TicketTypes.Add(tier);
        await _ticketingDb.SaveChangesAsync();

        var customerId = Guid.NewGuid();
        for (var i = 0; i < TicketingService.MaxActiveReservationsPerCustomer; i++)
        {
            await ticketing.ReserveAsync(customerId, eventId, tier.Id, 1, Guid.NewGuid().ToString("N"));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ticketing.ReserveAsync(customerId, eventId, tier.Id, 1, Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public async Task RefreshAsync_ReadsOnlyCookie_AndOmitsRefreshTokenFromJsonBody()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        using var identityDb = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>().UseSqlite(conn).Options);
        identityDb.Database.EnsureCreated();

        var user = ApplicationUser.Create("cookie-user@example.com", "Cookie User");
        identityDb.Users.Add(user);
        await identityDb.SaveChangesAsync();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Secret"] = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
                ["Jwt:Issuer"] = "test-issuer",
                ["Jwt:Audience"] = "test-audience"
            })
            .Build();

        var userManager = new StubIdentityUserManager(user);
        var jwtService = new JwtTokenService(config, userManager, identityDb, NullLogger<JwtTokenService>.Instance);
        var rawRefresh = await jwtService.GenerateRefreshTokenAsync(user.Id);

        // Sending refresh token in JSON body without cookie must fail with 401
        var bodyOnlyContext = new DefaultHttpContext();
        var bodyJson = JsonSerializer.Serialize(new { refreshToken = rawRefresh });
        bodyOnlyContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(bodyJson));
        bodyOnlyContext.Request.ContentType = "application/json";

        var bodyOnlyResult = await AuthEndpoints.RefreshAsync(bodyOnlyContext, jwtService);
        Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsAssignableFrom<IStatusCodeHttpResult>(bodyOnlyResult).StatusCode);

        // Sending refresh token in cookie succeeds, sets rotated cookie, and omits refreshToken in JSON
        var cookieContext = new DefaultHttpContext();
        cookieContext.Request.Headers.Cookie = $"{IdentityEndpoints.RefreshTokenCookieName}={Uri.EscapeDataString(rawRefresh)}";

        var okResult = await AuthEndpoints.RefreshAsync(cookieContext, jwtService);
        var okObject = Assert.IsType<Ok<AuthResponse>>(okResult);
        Assert.NotNull(okObject.Value);
        Assert.Null(okObject.Value.RefreshToken);

        var serialized = JsonSerializer.Serialize(okObject.Value);
        Assert.DoesNotContain("refreshToken", serialized, StringComparison.OrdinalIgnoreCase);

        var setCookie = cookieContext.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{IdentityEndpoints.RefreshTokenCookieName}=", setCookie, StringComparison.Ordinal);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);

        // In Production, refresh cookie must remain Secure even behind HTTP reverse-proxy termination
        var prodServices = new ServiceCollection()
            .AddSingleton<IWebHostEnvironment>(new StubWebHostEnvironment("Production"))
            .BuildServiceProvider();
        var secondRefresh = okObject.Value.RefreshToken ?? setCookie
            .Split(';', StringSplitOptions.TrimEntries)[0]
            .Split('=', 2)[1];
        var prodContext = new DefaultHttpContext { RequestServices = prodServices };
        prodContext.Request.IsHttps = false;
        prodContext.Request.Headers.Cookie = $"{IdentityEndpoints.RefreshTokenCookieName}={secondRefresh}";

        var prodResult = await AuthEndpoints.RefreshAsync(prodContext, jwtService);
        Assert.IsType<Ok<AuthResponse>>(prodResult);
        var prodCookie = prodContext.Response.Headers.SetCookie.ToString();
        Assert.Contains("; secure", prodCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateAccessTokenPrincipalAsync_RejectsChangedSecurityStampAndInactiveUser()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        using var identityDb = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>().UseSqlite(conn).Options);
        identityDb.Database.EnsureCreated();

        var user = ApplicationUser.Create("stamp-user@example.com", "Stamp User");
        var initialStamp = user.SecurityStamp!;
        identityDb.Users.Add(user);
        await identityDb.SaveChangesAsync();

        var services = new ServiceCollection().AddSingleton(identityDb).BuildServiceProvider();
        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));

        TokenValidatedContext BuildContext(string stamp) => new(
            new DefaultHttpContext { RequestServices = services },
            scheme,
            new JwtBearerOptions())
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(JwtTokenService.SecurityStampClaimType, stamp)
            ], JwtBearerDefaults.AuthenticationScheme))
        };

        // 1. Active user with matching stamp passes
        var validCtx = BuildContext(initialStamp);
        await IdentityModule.ValidateAccessTokenPrincipalAsync(validCtx);
        Assert.Null(validCtx.Result);

        // 2. Rotated SecurityStamp invalidates old access token immediately
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await identityDb.SaveChangesAsync();

        var staleCtx = BuildContext(initialStamp);
        await IdentityModule.ValidateAccessTokenPrincipalAsync(staleCtx);
        Assert.NotNull(staleCtx.Result?.Failure);

        // 3. Inactive user fails even with matching stamp
        user.SetActive(false);
        await identityDb.SaveChangesAsync();

        var inactiveCtx = BuildContext(user.SecurityStamp!);
        await IdentityModule.ValidateAccessTokenPrincipalAsync(inactiveCtx);
        Assert.NotNull(inactiveCtx.Result?.Failure);
    }

    [Fact]
    public async Task UpdateProfileAndCreateOrder_ValidateInputsAndPreferJwtEmail()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        using var identityDb = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>().UseSqlite(conn).Options);
        identityDb.Database.EnsureCreated();

        var user = ApplicationUser.Create("profile@example.com", "Original Name");
        identityDb.Users.Add(user);
        await identityDb.SaveChangesAsync();

        var validator = new UpdateProfileRequestValidator();
        var userManager = new StubIdentityUserManager(user);
        var profileCtx = new DefaultHttpContext { User = MakePrincipal(user.Id, "Customer") };

        var invalidPhoneResult = await ProfileEndpoints.UpdateProfileAsync(
            new UpdateProfileRequest("Valid Name", "not-a-phone!@#"),
            validator,
            profileCtx,
            userManager);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, Assert.IsAssignableFrom<IStatusCodeHttpResult>(invalidPhoneResult).StatusCode);

        var validProfileResult = await ProfileEndpoints.UpdateProfileAsync(
            new UpdateProfileRequest("  Updated Name  ", " 0901234567 "),
            validator,
            profileCtx,
            userManager);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(validProfileResult).StatusCode);
        Assert.Equal("Updated Name", user.FullName);
        Assert.Equal("0901234567", user.PhoneNumber);

        // Orders: prefers JWT email claim over spoofed request.Email, and rejects malformed fallback email
        var ticketing = new TicketingService(_ticketingDb, new QrSigner(_qrKey), NullLogger<TicketingService>.Instance);
        var eventId = Guid.NewGuid();
        var tier = TicketType.Create(eventId, "GA", 100_000m, 10, 4);
        _ticketingDb.TicketTypes.Add(tier);
        await _ticketingDb.SaveChangesAsync();

        var customerId = Guid.NewGuid();
        var res1 = await ticketing.ReserveAsync(customerId, eventId, tier.Id, 1, Guid.NewGuid().ToString("N"));
        var jwtEmailPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, customerId.ToString()),
            new Claim(ClaimTypes.Role, "Customer"),
            new Claim(ClaimTypes.Email, "verified@example.com")
        ], "TestAuth"));

        var orderRes = await OrderEndpoints.CreateOrderAsync(
            new DefaultHttpContext { User = jwtEmailPrincipal },
            new CheckoutOrderRequest(res1.Id, "Buyer", "spoofed@attacker.test"),
            _ordersDb,
            ticketing,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(orderRes).StatusCode);
        var createdOrder = await _ordersDb.Orders.SingleAsync(o => o.ReservationId == res1.Id);
        Assert.Equal("verified@example.com", createdOrder.CustomerEmail);

        var res2 = await ticketing.ReserveAsync(customerId, eventId, tier.Id, 1, Guid.NewGuid().ToString("N"));
        var badEmailRes = await OrderEndpoints.CreateOrderAsync(
            new DefaultHttpContext { User = MakePrincipal(customerId, "Customer") },
            new CheckoutOrderRequest(res2.Id, "Buyer", "invalid-email-address"),
            _ordersDb,
            ticketing,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(badEmailRes).StatusCode);
    }

    private sealed class StubIdentityUserManager(ApplicationUser user)
        : UserManager<ApplicationUser>(new StubUserStore(user), null!, null!, null!, null!, null!, null!, null!, null!)
    {
        public override Task<ApplicationUser?> FindByIdAsync(string userId) =>
            Task.FromResult(Guid.TryParse(userId, out var id) && id == user.Id ? user : null);

        public override Task<IList<string>> GetRolesAsync(ApplicationUser target) =>
            Task.FromResult<IList<string>>(["Customer"]);

        public override Task<IdentityResult> UpdateAsync(ApplicationUser target) =>
            Task.FromResult(IdentityResult.Success);
    }

    private sealed class StubUserStore(ApplicationUser user) : IUserStore<ApplicationUser>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser target, CancellationToken ct) => Task.FromResult(target.Id.ToString());
        public Task<string?> GetUserNameAsync(ApplicationUser target, CancellationToken ct) => Task.FromResult(target.UserName);
        public Task SetUserNameAsync(ApplicationUser target, string? userName, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser target, CancellationToken ct) => Task.FromResult(target.NormalizedUserName);
        public Task SetNormalizedUserNameAsync(ApplicationUser target, string? normalizedName, CancellationToken ct) => Task.CompletedTask;
        public Task<IdentityResult> CreateAsync(ApplicationUser target, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> UpdateAsync(ApplicationUser target, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> DeleteAsync(ApplicationUser target, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct) =>
            Task.FromResult<ApplicationUser?>(Guid.TryParse(userId, out var id) && id == user.Id ? user : null);
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) => Task.FromResult<ApplicationUser?>(null);
    }

    private sealed class StubWebHostEnvironment(string environmentName) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Ticketing.Api";
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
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
