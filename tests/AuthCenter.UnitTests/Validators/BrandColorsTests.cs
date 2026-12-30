using System.Text.RegularExpressions;
using AuthCenter.Domain.Common;
using Xunit;

namespace AuthCenter.UnitTests.Validators;

public class BrandColorsTests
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
    // The notes, which are lighter than the text.
    [InlineData("#1E3A8A", "#DADADA", true)]
    [InlineData("#1E3A8A", "#D9D9D9", false)]
    [InlineData("#1E3A8A", "#7D7D7D", false)]
    // The links, of the primary colour darkened: good on white and on a light grey, or only on white.
    [InlineData("#6F6F6F", "#DADADA", true)]
    [InlineData("#767676", "#DADADA", false)]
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
    public void Colours_AreThoseOfTheHostedPages()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "AuthCenter.sln")))
            directory = directory.Parent;
        var styles = File.ReadAllText(Path.Combine(directory.FullName, "src", "AuthCenter.Api", "wwwroot", "assets", "app.css"));

        Assert.Equal(BrandColors.Text, Value(@"--ink:\s*(#[0-9a-fA-F]{6});"), ignoreCase: true);
        Assert.Equal(BrandColors.Notes, Value(@"--muted:\s*(#[0-9a-fA-F]{6});"), ignoreCase: true);
        Assert.Equal($"{BrandColors.PrimaryInLinks * 100:0}", Value(@"--brand-strong:\s*color-mix\(in srgb, var\(--brand-primary\) (\d+)%, #000\);"));

        string Value(string pattern) => Regex.Match(styles, pattern).Groups[1].Value;
    }
}
