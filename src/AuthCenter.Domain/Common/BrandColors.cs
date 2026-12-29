using System.Globalization;
using System.Text.RegularExpressions;

namespace AuthCenter.Domain.Common;

/// <summary>Whether the colours that an organization chooses let people read its sign-in pages.</summary>
public static partial class BrandColors
{
    /// <summary>The text of the hosted pages: <c>--ink</c> in their app.css.</summary>
    public const string Text = "#0B1324";
    private const string TextOnPrimary = "#FFFFFF";

    /// <summary>What WCAG 2.2 AA asks of text of any size.</summary>
    private const double MinContrast = 4.5;

    /// <summary>
    /// Whether white text on the primary colour and the text of the pages on the background reach 4.5:1.
    /// Not if one of them is not written as #RRGGBB.
    /// </summary>
    public static bool AreReadable(string? primary, string? background) =>
        IsColor(primary) && IsColor(background) && Contrast(TextOnPrimary, primary!) >= MinContrast && Contrast(Text, background!) >= MinContrast;

    private static bool IsColor(string? value) => value is not null && Color().IsMatch(value);

    private static double Contrast(string one, string other)
    {
        var (first, second) = (Luminance(one), Luminance(other));
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    /// <summary>The relative luminance of WCAG.</summary>
    private static double Luminance(string color)
    {
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);

        double Channel(int start)
        {
            var value = int.Parse(color.AsSpan(start, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }

    [GeneratedRegex(@"\A#[0-9A-Fa-f]{6}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Color();
}
