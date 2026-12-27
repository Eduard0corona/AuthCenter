using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AuthCenter.Domain.Common;

/// <summary>
/// An organization's name reaches emails and sign-in pages that AuthCenter signs, so it must not
/// carry links or pass itself off as AuthCenter.
/// </summary>
public static partial class OrganizationNameRules
{
    public const int MinLength = 2;
    public const int MaxLength = 100;

    public static bool IsAllowed(string? name)
    {
        var trimmed = name?.Trim();
        if (trimmed is not { Length: >= MinLength and <= MaxLength })
            return false;

        // Invalid surrogates enumerate as the replacement character.
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        }

        // Compatibility form, so full-width and other look-alike characters are judged as what they show.
        var text = trimmed.Normalize(NormalizationForm.FormKC);
        if (text.Contains("://", StringComparison.Ordinal) || text.Contains('@') ||
            text.Contains("www.", StringComparison.OrdinalIgnoreCase) || DomainLike().IsMatch(text))
            return false;

        var lettersAndDigits = string.Concat(text.Where(char.IsLetterOrDigit));
        return !lettersAndDigits.Contains("authcenter", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A label of two or more characters, a dot and two or more letters: "acme.com", not "S.A.".</summary>
    [GeneratedRegex(@"[\p{L}\p{M}\p{N}-]{2,}\.\p{L}{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex DomainLike();
}
