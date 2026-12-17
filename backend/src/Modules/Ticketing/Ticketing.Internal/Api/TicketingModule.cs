using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Contracts;
using Ticketing.Infrastructure.Core;
using Ticketing.Internal.Application;
using Ticketing.Internal.Domain;
using Ticketing.Internal.Infrastructure;

namespace Ticketing.Internal.Api;

/// <summary>
/// Điểm vào duy nhất (public) của module Ticketing.
/// Đăng ký DI và map endpoints.
/// </summary>
public static class TicketingModule
{
    public static IServiceCollection AddTicketingModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddModuleDbContext<TicketingDbContext>(
            connectionStringName: "DefaultConnection",
            schema: TicketingDbContext.SchemaName,
            configuration: configuration);

        services.AddModuleValidators(typeof(TicketingModule).Assembly);

        // Đăng ký QrSigner với khóa bí mật tối thiểu 32 ký tự
        var qrKey = configuration["Ticketing:QrKey"];
        var env = configuration["ASPNETCORE_ENVIRONMENT"] ?? configuration["DOTNET_ENVIRONMENT"] ?? string.Empty;
        var isDevOrTest = string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(env, "Testing", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(qrKey))
        {
            if (!isDevOrTest)
            {
                throw new InvalidOperationException("Ticketing:QrKey is required in production environment.");
            }
            qrKey = "development-ticketing-qr-signing-key-at-least-32b";
        }
        services.AddSingleton(new QrSigner(qrKey));

        // Đăng ký nghiệp vụ Ticketing
        services.AddScoped<ITicketingModuleApi, TicketingService>();
        services.AddScoped<TicketingService>();

        // Đăng ký Background Worker tự động quét và hoàn trả vé giữ chỗ quá hạn 10 phút
        services.AddHostedService<ReservationExpiryWorker>();

        return services;
    }

    public static IEndpointRouteBuilder MapTicketingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api");
        group.MapTicketTypeEndpoints();
        group.MapReservationEndpoints();
        group.MapTicketEndpoints();
        return app;
    }
}
