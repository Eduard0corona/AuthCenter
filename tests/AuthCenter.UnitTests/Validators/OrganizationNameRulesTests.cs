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
    public void IsAllowed(string? name, bool expected) => Assert.Equal(expected, OrganizationNameRules.IsAllowed(name));

    [Fact]
    public void IsAllowed_MeasuresTheTrimmedName()
    {
        Assert.True(OrganizationNameRules.IsAllowed($"  {new string('a', 100)}  "));
        Assert.False(OrganizationNameRules.IsAllowed(new string('a', 101)));
        Assert.False(OrganizationNameRules.IsAllowed("  a  "));
    }
}
