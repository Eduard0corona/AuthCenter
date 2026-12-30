using System.Net;
using AuthCenter.Domain.Entities;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// Whether AuthCenter answers for the address that it sends a browser to. An organization writes links to
/// AuthCenter that end in its site, and whoever trusts the first must be told of the second.
/// </summary>
public static class UncheckedDestinations
{
    /// <summary>
    /// The host, in ASCII, when AuthCenter does not answer for it; null for an internal application, for this
    /// same computer, and for a verified domain of an application in production.
    /// </summary>
    public static string? HostOf(ApplicationSystem application, string address, IReadOnlyCollection<string> verifiedDomains)
    {
        if (application.OrganizationId is null)
            return null;
        var host = new Uri(address).IdnHost;
        if (IsThisComputer(host.TrimEnd('.')))
            return null;
        return ExternalApplications.IsInTesting(application) || ProductionRules.DomainOf(address, verifiedDomains) is null ? host : null;
    }

    private static bool IsThisComputer(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
}
