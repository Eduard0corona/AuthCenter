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
            if (rune == Rune.ReplacementChar || IsNoncharacter(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        }

        // Compatibility form, so full-width and other look-alike characters are judged as what they show.
        // The ideographic full stop also separates the labels of a domain.
        var text = trimmed.Normalize(NormalizationForm.FormKC).Replace('\u3002', '.');
        if (text.Contains("://", StringComparison.Ordinal) || text.Contains('@') ||
            text.Contains("www.", StringComparison.OrdinalIgnoreCase) || DomainLike().IsMatch(text) || ShortDomainLike().IsMatch(text))
            return false;

        if (LookAlikeLetters.MixesAlphabets(text))
            return false;
        var lettersAndDigits = string.Concat(LookAlikeLetters.AsRead(text).Where(char.IsLetterOrDigit));
        return !lettersAndDigits.Contains("authcenter", StringComparison.Ordinal);
    }

    /// <summary>A label of two or more characters, a dot and two or more letters: "acme.com", not "S.A.".</summary>
    [GeneratedRegex(@"[\p{L}\p{M}\p{N}-]{2,}\.\p{L}{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex DomainLike();

    /// <summary>
    /// A one-character label counts only with a path or a common ending: "t.me/x" and "x.com", not "J.Paz".
    /// </summary>
    [GeneratedRegex(@"(?<![\p{L}\p{M}\p{N}-])[\p{L}\p{N}]\p{M}*\.(\p{L}{2,}/|(com|net|org|io|co|me|ly|gg)(?![\p{L}\p{M}\p{N}]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortDomainLike();

    /// <summary>Code points that are never characters; normalization throws on some of them.</summary>
    private static bool IsNoncharacter(Rune rune) =>
        (rune.Value & 0xFFFE) == 0xFFFE || rune.Value is >= 0xFDD0 and <= 0xFDEF;
}
