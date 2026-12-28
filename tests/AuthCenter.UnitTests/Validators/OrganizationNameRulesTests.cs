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
