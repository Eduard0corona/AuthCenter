namespace AuthCenter.Domain.Common;

/// <summary>The rule for the email domains that an application is restricted to.</summary>
public static class EmailDomains
{
    /// <summary>Whether the address belongs to one of the comma-separated domains; any does when there are none.</summary>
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
}
