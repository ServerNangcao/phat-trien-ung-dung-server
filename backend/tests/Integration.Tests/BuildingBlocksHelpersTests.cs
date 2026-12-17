using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Ticketing.Infrastructure.Core;
using Ticketing.SharedKernel;
using Xunit;

namespace Integration.Tests;

public class BuildingBlocksHelpersTests
{
    [Theory]
    [InlineData(ClaimTypes.NameIdentifier)]
    [InlineData("sub")]
    [InlineData("id")]
    public void TryGetUserId_Extracts_Valid_Guid_From_Supported_Claim_Types(string claimType)
    {
        var expected = Guid.NewGuid();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(claimType, expected.ToString())
        ], "Bearer"));

        var ok = principal.TryGetUserId(out var actual);

        Assert.True(ok);
        Assert.Equal(expected, actual);
        Assert.Equal(expected, principal.GetUserIdOrNull());
    }

    [Fact]
    public void TryGetUserId_Prioritizes_NameIdentifier_Then_Sub_Then_Id()
    {
        var nameId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var rawId = Guid.NewGuid();

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("id", rawId.ToString()),
            new Claim("sub", subId.ToString()),
            new Claim(ClaimTypes.NameIdentifier, nameId.ToString())
        ], "Bearer"));

        Assert.True(principal.TryGetUserId(out var actual));
        Assert.Equal(nameId, actual);
    }

    [Fact]
    public void TryGetUserId_Returns_False_For_Empty_Invalid_Or_Null_Principal()
    {
        ClaimsPrincipal? nullPrincipal = null;
        Assert.False(nullPrincipal.TryGetUserId(out var nullGuid));
        Assert.Equal(Guid.Empty, nullGuid);
        Assert.Null(nullPrincipal.GetUserIdOrNull());

        var emptyGuidPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.Empty.ToString())
        ], "Bearer"));
        Assert.False(emptyGuidPrincipal.TryGetUserId(out _));
        Assert.Null(emptyGuidPrincipal.GetUserIdOrNull());

        var invalidGuidPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "not-a-guid")
        ], "Bearer"));
        Assert.False(invalidGuidPrincipal.TryGetUserId(out _));
        Assert.Null(invalidGuidPrincipal.GetUserIdOrNull());
    }

    [Fact]
    public void ClaimsPrincipal_Email_Name_And_Role_Helpers_Work()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("email", "user@example.com"),
            new Claim("name", "Nguyen Van A"),
            new Claim(ClaimTypes.Role, AppRoles.Organizer),
            new Claim(ClaimTypes.Role, AppRoles.Staff)
        ], "Bearer"));

        Assert.Equal("user@example.com", principal.GetUserEmail());
        Assert.Equal("Nguyen Van A", principal.GetUserName());
        Assert.False(principal.IsAdmin());
        Assert.True(principal.IsOrganizer());
        Assert.True(principal.IsStaff());
    }

    [Fact]
    public void HttpContextCurrentUser_Reads_HttpContext_And_Handles_Null_HttpContext()
    {
        var userId = Guid.NewGuid();
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(ClaimTypes.Email, "admin@example.com"),
                new Claim(ClaimTypes.Name, "Admin User"),
                new Claim(ClaimTypes.Role, AppRoles.Admin)
            ], "Bearer"))
        };

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var currentUser = new HttpContextCurrentUser(accessor);

        Assert.True(currentUser.IsAuthenticated);
        Assert.Equal(userId, currentUser.UserId);
        Assert.Equal("admin@example.com", currentUser.Email);
        Assert.Equal("Admin User", currentUser.FullName);
        Assert.True(currentUser.IsAdmin);
        Assert.True(currentUser.IsInRole(AppRoles.Admin));
        Assert.False(currentUser.IsInRole(AppRoles.Customer));

        var emptyAccessor = new HttpContextAccessor { HttpContext = null };
        var anonymous = new HttpContextCurrentUser(emptyAccessor);
        Assert.False(anonymous.IsAuthenticated);
        Assert.Null(anonymous.UserId);
        Assert.Null(anonymous.Email);
        Assert.Null(anonymous.FullName);
        Assert.False(anonymous.IsAdmin);
        Assert.False(anonymous.IsInRole(AppRoles.Admin));
    }

    [Fact]
    public void PostgresLikeHelper_Escapes_Wildcard_Characters()
    {
        var escaped = PostgresLikeHelper.EscapePattern(@"100%_test\value");

        Assert.Equal(@"100\%\_test\\value", escaped);
    }

    [Theory]
    [InlineData("v1.ticket-payload")]
    [InlineData("")]
    public void QrCodeHelper_Generates_Valid_Png_Bytes(string payload)
    {
        var bytes = QrCodeHelper.GeneratePngBytes(payload, pixelsPerModule: 6);

        Assert.True(bytes.Length > 8);
        Assert.Equal(0x89, bytes[0]);
        Assert.Equal(0x50, bytes[1]);
        Assert.Equal(0x4E, bytes[2]);
        Assert.Equal(0x47, bytes[3]);
    }
}
