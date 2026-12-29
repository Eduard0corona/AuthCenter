using System.Text.RegularExpressions;
using AuthCenter.Domain.Common;
using Xunit;

namespace AuthCenter.UnitTests.Validators;

public partial class BrandColorsTests
{
    [Theory]
    [InlineData("#2563EB", "#F8FAFC", true)]
    [InlineData("#2563eb", "#f8fafc", true)]
    [InlineData("#000000", "#FFFFFF", true)]
    [InlineData("#FACC15", "#F8FAFC", false)]
    [InlineData("#2563EB", "#111827", false)]
    [InlineData("#FACC15", "#111827", false)]
    // The greys on each side of 4.5:1.
    [InlineData("#767676", "#FFFFFF", true)]
    [InlineData("#777777", "#FFFFFF", false)]
    [InlineData("#2563EB", "#7D7D7D", true)]
    [InlineData("#2563EB", "#7C7C7C", false)]
    public void AreReadable_AsksOfEachColourItsOwnText(string primary, string background, bool expected) =>
        Assert.Equal(expected, BrandColors.AreReadable(primary, background));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#FFF")]
    [InlineData("000000")]
    [InlineData("#00000G")]
    [InlineData("#000000 ")]
    [InlineData("#000000\n")]
    [InlineData("#00000000")]
    [InlineData("black")]
    public void AreReadable_OnlyTakesSixDigits(string? color)
    {
        Assert.False(BrandColors.AreReadable(color, "#FFFFFF"));
        Assert.False(BrandColors.AreReadable("#000000", color));
    }

    [Fact]
    public void Text_IsTheOneOfTheHostedPages()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "AuthCenter.sln")))
            directory = directory.Parent;
        var styles = File.ReadAllText(Path.Combine(directory.FullName, "src", "AuthCenter.Api", "wwwroot", "assets", "app.css"));

        Assert.Equal(BrandColors.Text, Ink().Match(styles).Groups[1].Value, ignoreCase: true);
    }

    [GeneratedRegex(@"--ink:\s*(#[0-9a-fA-F]{6});")]
    private static partial Regex Ink();
}
