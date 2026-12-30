namespace AuthCenter.Domain.Common;

/// <summary>Which email domains an application accepts, for every way of entering it on one's own or being invited.</summary>
public static class EmailDomains
{
    /// <param name="allowedDomains">Separated by commas, with or without "@"; empty when any domain is accepted.</param>
    public static bool IsAllowed(string email, string? allowedDomains)
    {
        if (string.IsNullOrWhiteSpace(allowedDomains))
            return true;

        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1)
            return false;

        var domain = email[(at + 1)..].Trim().ToLowerInvariant();
        var allowed = allowedDomains
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.TrimStart('@').ToLowerInvariant());

        return allowed.Contains(domain);
    }

    /// <summary>These domains, each once and as browsers send it, as they are stored.</summary>
    /// <param name="domains">Each of which <see cref="DomainNames.Normalize"/> admits.</param>
    public static string Join(IEnumerable<string> domains) => string.Join(',', domains.Select(DomainNames.Normalize).Distinct());

    /// <summary>What <see cref="Join"/> joined.</summary>
    public static IReadOnlyList<string> Split(string? domains) => domains?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
}
