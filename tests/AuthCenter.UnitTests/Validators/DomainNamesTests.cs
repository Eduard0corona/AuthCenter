using System.Diagnostics;
using AuthCenter.Domain.Common;

namespace AuthCenter.UnitTests.Validators;

public sealed class DomainNamesTests
{
    [Theory]
    [InlineData("acme.com", "acme.com")]
    [InlineData("Acme.COM", "acme.com")]
    [InlineData(" acme.com. ", "acme.com")]
    [InlineData("tienda.acme.com", "tienda.acme.com")]
    [InlineData("3com.com", "3com.com")]
    [InlineData("a--b.com", "a--b.com")]
    // Other ways of writing the same, as browsers read them.
    [InlineData("ａｃｍｅ.com", "acme.com")]
    [InlineData("acme。com", "acme.com")]
    [InlineData("acme.com。", "acme.com")]
    // An address, or a part of one that is not the domain.
    [InlineData("https://acme.com/", null)]
    [InlineData("acme.com/", null)]
    [InlineData("acme.com／tienda", null)]
    [InlineData("acme.com:443", null)]
    [InlineData("acme.com?a", null)]
    [InlineData("acme.com#a", null)]
    [InlineData("acme.com\\a", null)]
    [InlineData("ana@acme.com", null)]
    [InlineData("acme%2ecom", null)]
    // Not a name that a company can prove.
    [InlineData("localhost", null)]
    [InlineData("com", null)]
    [InlineData("192.0.2.1", null)]
    [InlineData("192.0.2", null)]
    [InlineData("0x7f.1", null)]
    [InlineData("acme.0x7f", null)]
    [InlineData("acme.123", null)]
    [InlineData("[::1]", null)]
    [InlineData("::1", null)]
    [InlineData("*.acme.com", null)]
    [InlineData("_x.acme.com", null)]
    [InlineData("_ñ.acme.com", null)]
    // Not a name.
    [InlineData("a..b", null)]
    [InlineData(".acme.com", null)]
    [InlineData("acme.com..", null)]
    [InlineData("-acme.com", null)]
    [InlineData("acme-.com", null)]
    [InlineData("ñ-.com", null)]
    [InlineData("acme com", null)]
    [InlineData("acme.com otra.com", null)]
    [InlineData("acme.\tcom", null)]
    [InlineData("acme.com\nx", null)]
    [InlineData("\ud800.com", null)]
    // Encoded names that say nothing: browsers refuse them.
    [InlineData("xn--a.com", null)]
    [InlineData("xn--acme-.com", null)]
    [InlineData(".", null)]
    [InlineData("   ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normalize_GivesTheNameThatBrowsersSend_OrNothing(string? value, string? expected) =>
        Assert.Equal(expected, DomainNames.Normalize(value));

    [Theory]
    [InlineData("ñandú.mx")]
    [InlineData("ÑANDÚ.mx.")]
    [InlineData("n\u0303andu\u0301.mx")]
    [InlineData("tienda.peñafiel.рф")]
    public void Normalize_WritesUnicodeAsBrowsersDo(string value)
    {
        var expected = new Uri($"https://{value.TrimEnd('.')}").IdnHost;

        Assert.StartsWith("xn--", expected.Replace("tienda.", ""));
        Assert.Equal(expected, DomainNames.Normalize(value));
        // Whoever pastes what the panel shows gets the same one.
        Assert.Equal(expected, DomainNames.Normalize(expected.ToUpperInvariant()));
    }

    /// <summary>With "_authcenter." before it, it fits in the 253 characters of the DNS.</summary>
    [Fact]
    public void Normalize_LimitsTheLength()
    {
        var longest = $"{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 44)}.com";

        Assert.Equal((240, 252), (longest.Length, $"_authcenter.{longest}".Length));
        Assert.Equal(longest, DomainNames.Normalize(longest));
        Assert.Equal(longest, DomainNames.Normalize($"{longest}."));
        Assert.Null(DomainNames.Normalize($"e{longest[190..]}.{longest[..189]}"));
        Assert.Null(DomainNames.Normalize(longest.Replace("d.com", "dd.com")));
        Assert.Null(DomainNames.Normalize($"{new string('a', 64)}.com"));
        Assert.Null(DomainNames.Normalize($"{new string('ñ', 60)}.com"));
        Assert.Null(DomainNames.Normalize(new string('a', 100_000) + ".com"));
    }

    /// <summary>Writing Unicode labels in ASCII costs the square of how many there are: what is too long is refused before.</summary>
    [Fact]
    public void Normalize_RefusesWhatIsTooLong_WithoutReadingIt()
    {
        DomainNames.Normalize("ñandú.mx");
        var watch = Stopwatch.StartNew();

        Assert.Null(DomainNames.Normalize($"{string.Concat(Enumerable.Repeat("ñ.", 700_000))}com"));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
    }

    /// <summary>What browsers leave out makes a good name longer than what is stored.</summary>
    [Fact]
    public void Normalize_TakesANameLongerThanWhatItGives()
    {
        var labels = string.Concat(Enumerable.Repeat($"a{new string('\u00ad', 49)}.", 19));
        var expected = $"{string.Concat(Enumerable.Repeat("a.", 19))}acme.com";
        string Padded(int length) => $"{labels}acme{new string('\u00ad', length - labels.Length - "acme.com".Length)}.com";

        Assert.Equal(expected, DomainNames.Normalize(Padded(1000)));
        Assert.Null(DomainNames.Normalize(Padded(1001)));
    }

    [Theory]
    [InlineData("acme.com", "acme.com", true)]
    [InlineData("acme.com", "tienda.acme.com", true)]
    [InlineData("acme.com", "a.b.acme.com", true)]
    [InlineData("acme.com", "ACME.com.", true)]
    [InlineData("acme.com", "falsoacme.com", false)]
    [InlineData("acme.com", "acme.com.malo.net", false)]
    [InlineData("acme.com", "acme.co", false)]
    [InlineData("acme.com", "com", false)]
    [InlineData("acme.com", "", false)]
    [InlineData("tienda.acme.com", "acme.com", false)]
    [InlineData("tienda.acme.com", "otra.acme.com", false)]
    public void Covers_TheDomainAndWhatIsBelowIt(string domain, string host, bool expected) =>
        Assert.Equal(expected, DomainNames.Covers(domain, host));
}
