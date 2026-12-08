using System.Text;
using Identity.Contracts;
using Identity.Internal.Application.Services;
using Identity.Internal.Domain;
using Identity.Internal.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Ticketing.Infrastructure.Core;
using Ticketing.Infrastructure.Core.Outbox;

namespace Identity.Internal.Api;

/// <summary>
/// Điểm vào duy nhất (public) của module Identity.
/// Đăng ký DI và map endpoints.
/// </summary>
public static class IdentityModule
{
    public static IServiceCollection AddIdentityModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddDbContext<IdentityDbContext>(options =>
        {
            options.UseNpgsql(
                configuration.GetConnectionString("DefaultConnection"),
                npgsqlOptions =>
                {
                    npgsqlOptions.MigrationsHistoryTable("__EFMigrationsHistory", IdentityDbContext.SchemaName);
                });
        });

        services.AddSingleton(new BaseDbContextMarker(typeof(IdentityDbContext)));

        services.AddIdentityCore<ApplicationUser>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.Lockout.AllowedForNewUsers = true;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        })
        .AddRoles<IdentityRole<Guid>>()
        .AddEntityFrameworkStores<IdentityDbContext>()
        .AddDefaultTokenProviders();

        // Cấu hình JWT Authentication
        var jwtSection = configuration.GetSection("Jwt");
        var secret = jwtSection["Secret"];
        var env = configuration["ASPNETCORE_ENVIRONMENT"] ?? configuration["DOTNET_ENVIRONMENT"] ?? string.Empty;
        var isDevOrTest = string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(env, "Testing", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32)
        {
            throw new InvalidOperationException("JWT Secret must be configured and contain at least 32 UTF-8 bytes.");
        }

        if (!isDevOrTest && IsPlaceholderJwtSecret(secret))
        {
            throw new InvalidOperationException("Default or placeholder JWT Secret is not allowed outside Development/Testing.");
        }

        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwtSection["Issuer"] ?? "ticketing-api",
                ValidateAudience = true,
                ValidAudience = jwtSection["Audience"] ?? "ticketing-client",
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30)
            };
        });

        services.AddAuthorization();
        services.Configure<PasswordResetOptions>(configuration.GetSection(PasswordResetOptions.SectionName));
        services.AddScoped<JwtTokenService>();
        services.AddScoped<PasswordResetOtpService>();
        services.AddScoped<IIdentityModuleApi, IdentityModuleApi>();

        services.AddModuleValidators(typeof(IdentityModule).Assembly);

        return services;
    }

    public static IEndpointRouteBuilder MapIdentityEndpoints(this IEndpointRouteBuilder app)
    {
        return app.MapIdentityEndpointsInternal();
    }

    private static bool IsPlaceholderJwtSecret(string secret) =>
        secret.Contains("SuperSecretKey", StringComparison.OrdinalIgnoreCase) ||
        secret.Contains("replace_with", StringComparison.OrdinalIgnoreCase) ||
        secret.Contains("ChangeMe", StringComparison.OrdinalIgnoreCase);
}
