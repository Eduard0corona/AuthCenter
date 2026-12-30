using System.Globalization;
using System.Text.RegularExpressions;

namespace AuthCenter.Domain.Common;

/// <summary>Whether the colours that an organization chooses let people read its sign-in pages.</summary>
public static partial class BrandColors
{
    /// <summary>The text of the hosted pages, and the lighter one of their notes: <c>--ink</c> and <c>--muted</c> in their app.css.</summary>
    public const string Text = "#0B1324";
    public const string Notes = "#52607A";

    /// <summary>How much of the primary colour is in the links, with black for the rest: <c>--brand-strong</c> in app.css.</summary>
    public const double PrimaryInLinks = 0.84;

    /// <summary>What WCAG 2.2 AA asks of text of any size.</summary>
    private const double MinContrast = 4.5;

    /// <summary>
    /// Whether white text on the primary colour, and the text, the notes and the links of the pages on the
    /// background, reach 4.5:1. Not if one of the two is not written as #RRGGBB.
    /// </summary>
    public static bool AreReadable(string? primary, string? background)
    {
        if (!IsColor(primary) || !IsColor(background))
            return false;
        var behind = Luminance(background!);
        return Contrast(Luminance("#FFFFFF"), Luminance(primary!)) >= MinContrast &&
            new[] { Luminance(Text), Luminance(Notes), Luminance(primary!, PrimaryInLinks) }.All(text => Contrast(text, behind) >= MinContrast);
    }

    private static bool IsColor(string? value) => value is not null && Color().IsMatch(value);

    private static double Contrast(double one, double other) => (Math.Max(one, other) + 0.05) / (Math.Min(one, other) + 0.05);

    /// <summary>The relative luminance of WCAG.</summary>
    /// <param name="share">How much of the colour there is, with black for the rest, mixed as <c>color-mix(in srgb)</c> does.</param>
    private static double Luminance(string color, double share = 1)
    {
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);

        double Channel(int start)
        {
            var value = int.Parse(color.AsSpan(start, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) / 255d * share;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }

    [GeneratedRegex(@"\A#[0-9A-Fa-f]{6}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Color();
}
