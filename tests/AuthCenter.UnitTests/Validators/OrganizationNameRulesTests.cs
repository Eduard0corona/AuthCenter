using AuthCenter.Domain.Common;
using Xunit;

namespace AuthCenter.UnitTests.Validators;

public class OrganizationNameRulesTests
{
    [Theory]
    [InlineData("Acme", true)]
    [InlineData("Peñafiel S.A. de C.V.", true)]
    [InlineData("Muebles & Más 24/7", true)]
    [InlineData("A", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("acme.com", false)]
    [InlineData("Gana en https://x.io", false)]
    [InlineData("www.acme", false)]
    [InlineData("hola@acme", false)]
    [InlineData("AuthCenter Soporte", false)]
    [InlineData("Auth-Center", false)]
    [InlineData("Acme\u200B", false)]
    [InlineData("Acme\nPago", false)]
    // Look-alike characters that render as the forbidden ones, and line breaks that are not controls.
    [InlineData("acme\uFF0Ecom", false)]
    [InlineData("\uFF21uthCenter", false)]
    [InlineData("Acme\u2028Pago", false)]
    // Short domains: a one-character label counts when a path follows or the ending is a common one.
    [InlineData("Gana en t.me/premio", false)]
    [InlineData("t.co/abc", false)]
    [InlineData("x.com/ofertas", false)]
    [InlineData("x.com", false)]
    [InlineData("T.ME", false)]
    [InlineData("q.xyz/a", false)]
    [InlineData("Acme\uFFFE", false)]
    [InlineData("acme\u3002com", false)]
    [InlineData("J.García e Hijos", true)]
    [InlineData("J.Paz", true)]
    [InlineData("S.A. de C.V.", true)]
    // Letters that look like those of "AuthCenter", or one of another alphabet in the middle of a word.
    [InlineData("\u0410uthCenter", false)]                     // Cyrillic A
    [InlineData("AuthC\u0435nter", false)]                     // Cyrillic e
    [InlineData("AuthC\u00E9nter", false)]                     // e with an accent
    [InlineData("Auth-Cent3r", false)]
    [InlineData("4uthcenter", false)]
    [InlineData("Au7hcenter", false)]
    [InlineData("AU\u03A4 \u0397 Center", false)]              // Greek T and H, in words of their own
    [InlineData("\u0430\u03C5\u0442\u04BB \u0441\u0435\u03B7\u0442\u0435\u0433", false)]
    [InlineData("\u13AA\u0055\u13A2\u0048 Center", false)]    // Cherokee A and T
    [InlineData("Ti\u0435nda", false)]
    [InlineData("Tienda\u0430", false)]
    [InlineData("Pe\u00F1a y N\u00FA\u00F1ez", true)]
    [InlineData("Caf\u00E9 47", true)]
    [InlineData("\u042F\u043D\u0434\u0435\u043A\u0441 \u041C\u0430\u0440\u043A\u0435\u0442", true)]
    [InlineData("\u0395\u03BB\u03BB\u03AC\u03B4\u03B1", true)]
    [InlineData("Acme \u041C\u043E\u0441\u043A\u0432\u0430", true)]
    [InlineData("\uA4EE\uA4F4\uA4D4\uA4E7\uA4DA\uA4F0\uA4E0\uA4D4\uA4F0\uA4E3", false)] // all in Lisu
    [InlineData("\u2C81uthcenter", false)]                     // Coptic a
    [InlineData("\u2C80 U \u2CA6 \u2C8E Center", false)]      // and in words of their own
    [InlineData("\u15C5 \u144C T \u157C Center", false)]      // Canadian syllabics
    [InlineData("Ti\u2C89nda", false)]
    [InlineData("Tiend\U000102A0", false)]                     // Carian, which takes two characters
    [InlineData("LINE\u682A\u5F0F\u4F1A\u793E", true)]        // Latin and Japanese go together in a word
    [InlineData("T\u30B7\u30E3\u30C4\u5C4B", true)]
    [InlineData("SK\uD154\uB808\uCF64", true)]
    [InlineData("Hawai\u02BBi", true)]
    [InlineData("\u05D7\u05E0\u05D5\u05EA Acme", true)]
    [InlineData("\u0645\u062A\u062C\u0631", true)]
    [InlineData("Acme\U0001F680", true)]
    [InlineData("Center 3000", true)]
    [InlineData("Autocentro", true)]
    public void IsAllowed(string? name, bool expected) => Assert.Equal(expected, OrganizationNameRules.IsAllowed(name));

    // Not InlineData: attribute arguments cannot carry an unpaired surrogate.
    [Fact]
    public void IsAllowed_RejectsUnpairedSurrogates()
    {
        Assert.False(OrganizationNameRules.IsAllowed("Acme" + '\uD800'));
        Assert.False(OrganizationNameRules.IsAllowed('\uDC00' + "Acme"));
    }

    [Fact]
    public void IsAllowed_MeasuresTheTrimmedName()
    {
        Assert.True(OrganizationNameRules.IsAllowed($"  {new string('a', 100)}  "));
        Assert.False(OrganizationNameRules.IsAllowed(new string('a', 101)));
        Assert.False(OrganizationNameRules.IsAllowed("  a  "));
    }
}
