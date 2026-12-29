using System.Diagnostics;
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

    /// <summary>An address alone in the longest column, "[\"...\"]", has 3996 characters.</summary>
    [Fact]
    public void WhateverCanBeStored_IsRead()
    {
        static string Address(int length) => $"https://acme.example/{new string('a', length - "https://acme.example/".Length)}";

        Assert.True(WebAddresses.IsWellFormed(Address(3996)));
        Assert.True(WebAddresses.IsWellFormed(Address(4000)));
        Assert.False(WebAddresses.IsWellFormed(Address(4001)));
        Assert.Equal($"https://xn--peafiel-5za.example/{new string('a', 3960)}", WebAddresses.WithAsciiHost($"https://peñafiel.example/{new string('a', 3960)}"));
    }

    /// <summary>Writing a Unicode host in ASCII costs the square of its labels: what is too long is refused before.</summary>
    [Fact]
    public void WhatIsTooLong_IsRefusedWithoutReadingIt()
    {
        var address = $"https://{string.Concat(Enumerable.Repeat("ñ.", 700_000))}com/";
        WebAddresses.IsWellFormed("https://peñafiel.example");
        var watch = Stopwatch.StartNew();

        Assert.False(WebAddresses.IsWellFormed(address));
        Assert.Same(address, WebAddresses.WithAsciiHost(address));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
    }

    [Fact]
    public void AnAddressLongerThanTheLimit_IsNotPublic()
    {
        Uri Address(int length) => new($"https://acme.example/{new string('a', length - 21)}");

        Assert.True(WebAddresses.MayBePublic(Address(4000)));
        Assert.False(WebAddresses.MayBePublic(Address(4001)));
    }
}
