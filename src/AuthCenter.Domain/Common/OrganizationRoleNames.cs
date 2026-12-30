using System.Text;
using System.Text.RegularExpressions;

namespace AuthCenter.Domain.Common;

/// <summary>
/// The name of a role of an organization's application, which receives it in the tokens: only what no
/// application, nor the list of a token, could read as something else, and nobody could take for another one by its spaces.
/// </summary>
public static partial class OrganizationRoleNames
{
    public const int MaxLength = 50;
    public const int MaxPerApplication = 20;

    /// <summary>The name as it is stored, without the spaces around it and with each accent in its letter; null if it cannot be one.</summary>
    public static string? Normalize(string? name)
    {
        // Before composing it, which throws on what is not text.
        if (name?.Trim() is not { } trimmed || !Characters().IsMatch(trimmed))
            return null;
        var composed = trimmed.Normalize(NormalizationForm.FormC);
        return composed.Length <= MaxLength && !Unreadable().IsMatch(composed) ? composed : null;
    }

    [GeneratedRegex(@"\A[\p{L}\p{M}\p{Nd} _-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Characters();

    /// <summary>A mark without its letter, the letters of Unicode that show nothing, and repeated spaces, which a page shows as one.</summary>
    [GeneratedRegex(@"\p{M}|[\u115F\u1160\u3164\uFFA0]|  ", RegexOptions.CultureInvariant)]
    private static partial Regex Unreadable();
}
