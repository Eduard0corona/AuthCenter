using AuthCenter.Domain.Common;

namespace AuthCenter.UnitTests.Validators;

public sealed class WebAddressesTests
{
    [Theory]
    [InlineData("https://acme.example")]
    [InlineData("HTTPS://Acme.example/tienda?from=mail")]
    [InlineData("https://peñafiel.example/ñ")]
    [InlineData("https://_acme.example")]
    [InlineData("http://localhost:5000")]
    [InlineData("http://[::1]:5000/")]
    public void WhatBrowsersCanOpen_IsWellFormed(string address) => Assert.True(WebAddresses.IsWellFormed(address));

    /// <summary>.NET reads them all, and leaves the host in Unicode or takes what follows the scheme for "//".</summary>
    [Theory]
    [InlineData("https://_ñ.example")]
    [InlineData("https://-ñ.example")]
    [InlineData("https://ñaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.example")]
    [InlineData(@"https:\\acme.example")]
    [InlineData(@"https:/\acme.example")]
    [InlineData(@"https:\\peñafiel.example/?next=https://acme.example")]
    [InlineData("https:acme.example")]
    [InlineData("https:/acme.example")]
    [InlineData("https:///peñafiel.example")]
    [InlineData(@"https://\peñafiel.example")]
    public void WhatCannotBeStoredAsBrowsersSendIt_IsNot(string address)
    {
        Assert.False(WebAddresses.IsWellFormed(address));
        Assert.Equal(address, WebAddresses.WithAsciiHost(address));
    }
}
