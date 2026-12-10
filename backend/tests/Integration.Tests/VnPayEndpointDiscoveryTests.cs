using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using CheckIn.Internal.Api;
using Events.Internal.Api;
using Identity.Internal.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Notifications.Internal.Api;
using Orders.Internal.Api;
using Ticketing.Infrastructure.Core;
using Ticketing.Internal.Api;
using Xunit;

namespace Integration.Tests;

public class VnPayEndpointDiscoveryTests
{
    [Fact]
    public void VnPayIpnMapsGetAndPostAsDistinctEndpoints()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["Jwt:Secret"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48))
        });
        builder.Services.AddInfrastructureCore(builder.Configuration);
        builder.Services
            .AddIdentityModule(builder.Configuration)
            .AddEventsModule(builder.Configuration)
            .AddTicketingModule(builder.Configuration)
            .AddOrdersModule(builder.Configuration)
            .AddCheckInModule(builder.Configuration)
            .AddNotificationsModule(builder.Configuration);
        builder.Services.AddAuthorization();
        using var app = builder.Build();

        app.MapOrdersEndpoints();

        var ipnEndpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(dataSource => dataSource.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText == "/api/payments/vnpay/ipn")
            .Select(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.SingleOrDefault())
            .Order()
            .ToArray();

        Assert.Equal(new[] { "GET", "POST" }, ipnEndpoints);
    }
}
