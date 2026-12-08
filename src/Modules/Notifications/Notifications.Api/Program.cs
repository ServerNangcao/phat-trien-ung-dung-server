using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Ticketing.Modules.Notifications.Api.Background;
using Ticketing.Modules.Notifications.Api.Endpoints;
using Ticketing.Modules.Notifications.Infrastructure;

namespace Ticketing.Modules.Notifications.Api;

public class Program
{
    private const string InternalApiKeyHeader = "X-Internal-Api-Key";

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddNotificationsModule(builder.Configuration);

        // Dev/test switch: run the module against an in-process database so the
        // email flow is verifiable without a PostgreSQL server.
        if (string.Equals(builder.Configuration["Persistence:Provider"], "InMemory", StringComparison.OrdinalIgnoreCase))
        {
            var databaseName = builder.Configuration["Persistence:DatabaseName"] ?? "Ticketing.Notifications";
            builder.Services.AddDbContext<NotificationsDbContext>(options => options.UseInMemoryDatabase(databaseName));
        }
        else
        {
            builder.Services.AddDbContext<NotificationsDbContext>(options =>
                options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));
        }

        // Background retry loop; gated so tests can drive retries deterministically.
        if (builder.Configuration.GetValue("EmailRetry:Enabled", true))
        {
            builder.Services.AddHostedService<EmailRetryWorker>();
        }

        var app = builder.Build();

        var configuredInternalKey = app.Configuration["InternalAuth:ApiKey"];
        if (app.Environment.IsProduction() && string.IsNullOrWhiteSpace(configuredInternalKey))
        {
            throw new InvalidOperationException("InternalAuth:ApiKey must be configured in production for Notifications.Api.");
        }

        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(configuredInternalKey))
            {
                var providedKey = context.Request.Headers[InternalApiKeyHeader].ToString();
                var expectedBytes = Encoding.UTF8.GetBytes(configuredInternalKey);
                var providedBytes = Encoding.UTF8.GetBytes(providedKey);
                if (expectedBytes.Length != providedBytes.Length ||
                    !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Unauthorized internal call." });
                    return;
                }
            }

            await next();
        });

        app.MapGet("/health", () => Results.Ok(new { Status = "Healthy", Module = "Notifications" }));
        app.MapNotificationEndpoints();
        app.MapIntegrationEventEndpoints();

        await app.RunAsync();
    }
}
