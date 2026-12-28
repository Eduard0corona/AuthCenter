using System.Text.Json;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <param name="Reason"><see cref="ProductionRules.NotHttps"/> or <see cref="ProductionRules.DomainNotVerified"/>.</param>
public sealed record AddressProblem(string Address, string Reason);

/// <summary>Which addresses an application may have in production: HTTPS, in a domain that its organization proved or below it.</summary>
public static class ProductionRules
{
    public const string NotHttps = "NotHttps";
    public const string DomainNotVerified = "DomainNotVerified";

    /// <summary>
    /// Every address that the organization chose for the application, the links of its pages included.
    /// Not the client's sign-in page, which is AuthCenter's own.
    /// </summary>
    public static IEnumerable<string> Addresses(OAuthClient client, ApplicationBrandingSettings? branding)
    {
        string?[] single = [client.BackchannelLogoutUri, branding?.LogoUrl, branding?.SupportUrl, branding?.PrivacyUrl, branding?.TermsUrl];
        return new[] { client.RedirectUrisJson, client.PostLogoutRedirectUrisJson, client.AllowedCorsOriginsJson }
            .SelectMany(json => JsonSerializer.Deserialize<List<string>>(json) ?? [])
            .Concat(single.OfType<string>().Where(address => !string.IsNullOrWhiteSpace(address)));
    }

    /// <summary>Every address of the application that production does not admit, once each.</summary>
    public static IReadOnlyList<AddressProblem> Problems(OAuthClient client, ApplicationBrandingSettings? branding, IReadOnlyCollection<string> verifiedDomains) =>
        Problems(Addresses(client, branding), verifiedDomains);

    /// <summary>Those of these addresses that production does not admit, once each.</summary>
    public static IReadOnlyList<AddressProblem> Problems(IEnumerable<string> addresses, IReadOnlyCollection<string> verifiedDomains) => addresses
        .Distinct(StringComparer.Ordinal)
        .Select(address => new AddressProblem(address,
            !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? NotHttps : DomainOf(address, verifiedDomains) is null ? DomainNotVerified : ""))
        .Where(problem => problem.Reason.Length > 0)
        .ToList();

    /// <summary>The most specific domain that covers the address; null if none does.</summary>
    public static string? DomainOf(string address, IReadOnlyCollection<string> domains)
    {
        if (!WebAddresses.IsWellFormed(address))
            return null;
        var host = new Uri(address).IdnHost;
        return domains.Where(domain => DomainNames.Covers(domain, host)).MaxBy(domain => domain.Length);
    }
}
