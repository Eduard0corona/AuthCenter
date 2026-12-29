using System.Text;
using System.Text.RegularExpressions;

namespace AuthCenter.Domain.Common;

/// <summary>
/// The name of a role of an organization's application, which receives it in the tokens: only what no
/// application, nor the list of a token, could read as something else.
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
        return composed.Length <= MaxLength && !Marks().IsMatch(composed) ? composed : null;
    }

    [GeneratedRegex(@"\A[\p{L}\p{M}\p{Nd} _-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Characters();

    [GeneratedRegex(@"\p{M}", RegexOptions.CultureInvariant)]
    private static partial Regex Marks();
}
