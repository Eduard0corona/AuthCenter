using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services.Organizations;

namespace AuthCenter.UnitTests.Validators;

public sealed class ExternalApplicationsTests
{
    [Theory]
    [InlineData("https://Tienda.Acme.com/", "https://tienda.acme.com")]
    [InlineData("https://acme.com/tienda/", "https://acme.com/tienda")]
    [InlineData("https://acme.com:8443/?from=mail", "https://acme.com:8443")]
    // As browsers and the SDKs send it.
    [InlineData("https://peñafiel.example", "https://xn--peafiel-5za.example")]
    public void Web_GetsTheAddressesOfTheSdk(string url, string address)
    {
        var proposed = ExternalApplications.Propose(OAuthClientType.Confidential, new Uri(url));

        Assert.Equal([$"{address}/signin-authcenter"], proposed.RedirectUris);
        Assert.Equal([$"{address}/signout-callback-authcenter"], proposed.PostLogoutRedirectUris);
        Assert.Empty(proposed.Origins);
        Assert.Equal($"{address}/auth/backchannel-logout", proposed.BackchannelLogoutUri);
    }

    /// <summary>AuthCenter could never deliver the notice there.</summary>
    [Theory]
    [InlineData("http://localhost:5000")]
    [InlineData("https://localhost:5001/")]
    [InlineData("http://127.0.0.1:5000")]
    [InlineData("http://[::1]:5000")]
    [InlineData("https://localhost.:5001")]
    [InlineData("https://tienda.localhost")]
    [InlineData("https://0.0.0.0")]
    [InlineData("https://192.168.1.10")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://[fd12:3456::1]")]
    public void Web_WhereAuthCenterDoesNotReach_GetsNoLogoutNotice(string url)
    {
        var proposed = ExternalApplications.Propose(OAuthClientType.Confidential, new Uri(url));

        Assert.Equal([$"{url.TrimEnd('/')}/signin-authcenter"], proposed.RedirectUris);
        Assert.Null(proposed.BackchannelLogoutUri);
    }

    [Theory]
    [InlineData("https://acme.com", "https://acme.com", "https://acme.com")]
    [InlineData("https://Acme.com/tienda/", "https://acme.com/tienda", "https://acme.com")]
    [InlineData("http://localhost:5173/", "http://localhost:5173", "http://localhost:5173")]
    public void Browser_GetsItsOrigin_WithoutThePath(string url, string address, string origin)
    {
        var proposed = ExternalApplications.Propose(OAuthClientType.Public, new Uri(url));

        Assert.Equal([$"{address}/callback"], proposed.RedirectUris);
        Assert.Equal([$"{address}/"], proposed.PostLogoutRedirectUris);
        Assert.Equal([origin], proposed.Origins);
        Assert.Null(proposed.BackchannelLogoutUri);
    }

    [Fact]
    public void OnlyTheApplicationsOfAnOrganization_AreInTesting_UntilTheyGoToProduction()
    {
        Assert.False(ExternalApplications.IsInTesting(new ApplicationSystem { OrganizationId = Guid.NewGuid(), ProductionAt = DateTime.UtcNow }));
        Assert.True(ExternalApplications.IsInTesting(new ApplicationSystem { OrganizationId = Guid.NewGuid() }));
        Assert.False(ExternalApplications.IsInTesting(new ApplicationSystem()));
    }
}
