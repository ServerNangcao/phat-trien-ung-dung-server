using System.Net;
using System.Threading.RateLimiting;
using Identity.Internal.Api;
using Events.Internal.Api;
using Ticketing.Internal.Api;
using Orders.Internal.Api;
using CheckIn.Internal.Api;
using Notifications.Internal.Api;
using Ticketing.Infrastructure.Core;
using Ticketing.Api.Extensions;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ───────────────────────────────────────────────
// 1. Dịch vụ dùng chung từ BuildingBlocks
// ───────────────────────────────────────────────
builder.Services.AddInfrastructureCore(builder.Configuration);

builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddAuthentication();
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/problem+json";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            title = "Too Many Requests",
            status = StatusCodes.Status429TooManyRequests,
            detail = "Bạn thao tác quá nhanh. Vui lòng thử lại sau ít phút."
        }, cancellationToken);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            remoteIp,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 200,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });

    static void AddIpFixedPolicy(RateLimiterOptions rateLimiterOptions, string name, int permitLimit)
    {
        rateLimiterOptions.AddPolicy(name, httpContext =>
        {
            var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter(
                remoteIp,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permitLimit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
        });
    }

    AddIpFixedPolicy(options, "auth-password-reset", 10);
    AddIpFixedPolicy(options, "auth-login", 10);
    AddIpFixedPolicy(options, "auth-register", 5);
    AddIpFixedPolicy(options, "auth-refresh", 20);
    AddIpFixedPolicy(options, "orders-checkout", 20);
});

var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
var allowedOrigins = new HashSet<string>(
    configuredOrigins.Where(o => !string.IsNullOrWhiteSpace(o)),
    StringComparer.OrdinalIgnoreCase);

if (allowedOrigins.Count == 0)
{
    allowedOrigins.Add("https://sukienbanve.id.vn");
}

if (builder.Environment.IsDevelopment())
{
    allowedOrigins.Add("http://localhost:5173");
    allowedOrigins.Add("http://127.0.0.1:5173");
    allowedOrigins.Add("http://localhost:3000");
}

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins.ToArray())
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// ───────────────────────────────────────────────
// 2. Nạp từng module nghiệp vụ
// ───────────────────────────────────────────────
builder.Services
    .AddIdentityModule(builder.Configuration)
    .AddEventsModule(builder.Configuration)
    .AddTicketingModule(builder.Configuration)
    .AddOrdersModule(builder.Configuration)
    .AddCheckInModule(builder.Configuration)
    .AddNotificationsModule(builder.Configuration);

var app = builder.Build();

// ───────────────────────────────────────────────
// 3. Middleware Pipeline
// ───────────────────────────────────────────────
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
if (builder.Configuration.GetValue<bool>("ReverseProxy:TrustAllProxies"))
{
    forwardedHeadersOptions.KnownIPNetworks.Clear();
    forwardedHeadersOptions.KnownProxies.Clear();
}
else
{
    var knownProxies = builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
    foreach (var proxyIp in knownProxies)
    {
        if (IPAddress.TryParse(proxyIp, out var ip))
        {
            forwardedHeadersOptions.KnownProxies.Add(ip);
        }
    }
}
app.UseForwardedHeaders(forwardedHeadersOptions);

app.UseSecurityHeaders();
app.UseCors();
app.UseRateLimiter();

var shouldApplyMigrations = app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("ApplyMigrationsOnStartup");
if (shouldApplyMigrations)
{
    await app.Services.ApplyDatabaseMigrationsAsync();
}

if (app.Environment.IsDevelopment())
{
    await Ticketing.Api.DataSeeder.SeedAsync(app.Services);
    app.MapOpenApi();
}

app.UseAuthentication();
app.UseAuthorization();

// ───────────────────────────────────────────────
// 4. Health Check
// ───────────────────────────────────────────────
app.MapHealthChecks("/health");

// Payment module health check
app.MapHealthChecks("/health/payments", new HealthCheckOptions
{
    Predicate = r => r.Tags.Contains("payments")
});

// ───────────────────────────────────────────────
// 5. Map Endpoints của từng module
// ───────────────────────────────────────────────
app.MapIdentityEndpoints();
app.MapEventsEndpoints();
app.MapTicketingEndpoints();
app.MapOrdersEndpoints();
app.MapCheckInEndpoints();
// Notifications không có HTTP endpoint — chỉ lắng nghe Integration Events

app.Run();
