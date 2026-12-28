using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Services.Organizations;

namespace AuthCenter.UnitTests.Validators;

public sealed class ProductionRulesTests
{
    private const string Good = "https://acme.com/ok";

    /// <summary>One by one, wherever an application keeps an address.</summary>
    [Theory]
    [InlineData("return")]
    [InlineData("sign-out")]
    [InlineData("origin")]
    [InlineData("notice")]
    [InlineData("logo")]
    [InlineData("support")]
    [InlineData("privacy")]
    [InlineData("terms")]
    public void EveryAddress_Counts(string place)
    {
        const string bad = "https://other.example";

        Assert.Empty(Problems(place, Good));
        Assert.Equal([new AddressProblem(bad, "DomainNotVerified")], Problems(place, bad));

        static IReadOnlyList<AddressProblem> Problems(string place, string address)
        {
            string At(string here) => place == here ? address : Good;
            return ProductionRules.Problems(
                new OAuthClient
                {
                    // AuthCenter's own page, which the organization does not choose.
                    LoginUrl = "/login",
                    RedirectUrisJson = $"""["{Good}","{At("return")}"]""", PostLogoutRedirectUrisJson = $"""["{Good}","{At("sign-out")}"]""",
                    AllowedCorsOriginsJson = $"""["{Good}","{At("origin")}"]""", BackchannelLogoutUri = At("notice")
                },
                new ApplicationBrandingSettings { LogoUrl = At("logo"), SupportUrl = At("support"), PrivacyUrl = At("privacy"), TermsUrl = At("terms") },
                ["acme.com"]);
        }
    }

    [Fact]
    public void WhatIsNotThere_IsNotAProblem()
    {
        var client = new OAuthClient { RedirectUrisJson = $"""["{Good}"]""" };

        Assert.Empty(ProductionRules.Problems(client, null, ["acme.com"]));
        Assert.Empty(ProductionRules.Problems(client, new ApplicationBrandingSettings { LogoUrl = "", SupportUrl = null }, ["acme.com"]));
    }

    [Fact]
    public void AnAddressInSeveralPlaces_IsToldOnce()
    {
        const string address = "https://other.example";
        var client = new OAuthClient
        {
            RedirectUrisJson = $"""["http://localhost:5173","{address}"]""", PostLogoutRedirectUrisJson = $"""["{address}"]""", AllowedCorsOriginsJson = """["http://localhost:5173"]""", BackchannelLogoutUri = address
        };

        Assert.Equal([new("http://localhost:5173", "NotHttps"), new(address, "DomainNotVerified")], ProductionRules.Problems(client, new ApplicationBrandingSettings { LogoUrl = address }, ["acme.com"]));
    }

    [Theory]
    [InlineData("https://acme.com", null)]
    [InlineData("https://tienda.acme.com:8443/x?y=1", null)]
    [InlineData("HTTPS://Tienda.ACME.com/x", null)]
    [InlineData("https://acme.com./x", null)]
    [InlineData("http://localhost", "NotHttps")]
    [InlineData("http://acme.com", "NotHttps")]
    [InlineData("https://localhost", "DomainNotVerified")]
    [InlineData("https://acme.com.malo.net", "DomainNotVerified")]
    [InlineData("https://falsoacme.com", "DomainNotVerified")]
    [InlineData("https://acme.com@malo.net", "DomainNotVerified")]
    [InlineData("https://malo.net/acme.com", "DomainNotVerified")]
    [InlineData("https://malo.net/?acme.com", "DomainNotVerified")]
    [InlineData("https://malo.net\\.acme.com", "DomainNotVerified")]
    [InlineData("https://com", "DomainNotVerified")]
    [InlineData("https://192.0.2.1", "DomainNotVerified")]
    [InlineData("https://[2001:db8::1]", "DomainNotVerified")]
    // Not an address that browsers can open: nothing is known of where it goes.
    [InlineData("https://ñ-.acme.com", "DomainNotVerified")]
    [InlineData("acme.com", "NotHttps")]
    public void OnlyHttps_InADomainOrBelowIt_IsAdmitted(string address, string? reason)
    {
        AddressProblem[] expected = reason is null ? [] : [new(address, reason)];

        Assert.Equal(expected, ProductionRules.Problems(new OAuthClient { BackchannelLogoutUri = address }, null, ["acme.com"]));
        if (reason is null)
            Assert.Equal([new AddressProblem(address, "DomainNotVerified")], ProductionRules.Problems(new OAuthClient { BackchannelLogoutUri = address }, null, []));
    }

    [Fact]
    public void DomainOf_IsTheMostSpecific()
    {
        string[] domains = ["acme.com", "tienda.acme.com", "enda.acme.com", "otra.example"];

        Assert.Equal("tienda.acme.com", ProductionRules.DomainOf("https://tienda.acme.com/x", domains));
        Assert.Equal("tienda.acme.com", ProductionRules.DomainOf("https://a.tienda.acme.com/x", domains.Reverse().ToArray()));
        Assert.Equal("acme.com", ProductionRules.DomainOf("https://www.acme.com:8443", domains));
        Assert.Null(ProductionRules.DomainOf("https://acme.com.malo.net", domains));
        Assert.Null(ProductionRules.DomainOf("https://acme.com", []));
    }
}
