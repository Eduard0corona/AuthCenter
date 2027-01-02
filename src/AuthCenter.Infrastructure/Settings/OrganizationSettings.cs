using System.Net;
using System.Net.Sockets;
using AuthCenter.Domain.Constants;

namespace AuthCenter.Infrastructure.Settings;

/// <summary>Self-service for customer organizations (section <c>Organizations</c>). Off by default.</summary>
public sealed class OrganizationSettings
{
    /// <summary>Whether new people may register in the panel or join it. Members of an organization always may.</summary>
    public bool Enabled { get; set; }

    /// <summary>The version of the terms that whoever creates an organization accepts.</summary>
    public string? TermsVersion { get; set; }
    public string? TermsUrl { get; set; }
    public string? DataProcessingUrl { get; set; }

    /// <summary>Who runs AuthCenter: hears of the applications of organizations that go to production and of the domains that stop being proven.</summary>
    public string? AdministratorEmail { get; set; }

    /// <summary>How many organizations one person may create.</summary>
    public int MaxPerPerson { get; set; } = 3;

    /// <summary>How many active applications one organization may have.</summary>
    public int MaxApplications { get; set; } = 10;

    /// <summary>How many applications one organization may have in all, those it turned off included: they cannot be deleted.</summary>
    public int MaxApplicationsIncludingInactive { get; set; } = 50;

    /// <summary>How many people may have access to an application while it is in testing.</summary>
    public int MaxPeopleInTesting { get; set; } = 25;

    /// <summary>How many domains one organization may have, proven or not.</summary>
    public int MaxDomains { get; set; } = 20;

    /// <summary>How many people one organization may have in its team, those who are invited to it included.</summary>
    public int MaxMembers { get; set; } = 20;

    /// <summary>How many invitations one organization may send in 24 hours, to its applications and to its team, those it sends again included.</summary>
    public int MaxInvitationsPerDay { get; set; } = 50;

    /// <summary>
    /// Whether organizations may sign their people in with their own identity provider. Off, everything works
    /// as if none of them had one.
    /// </summary>
    public bool SignOnEnabled { get; set; }

    /// <summary>The DNS servers that are asked for the records of the domains, each "ip" or "ip:port"; those of the system when empty.</summary>
    public string[] DnsServers { get; set; } = [];

    /// <summary>
    /// Whether nobody new may register in the application, whatever its own settings say: the panel,
    /// while self-service is off.
    /// </summary>
    public bool ClosesRegistration(string applicationCode) =>
        !Enabled && applicationCode == DomainConstants.SystemCodes.Organizations;

    /// <summary>One of <see cref="DnsServers"/>, on port 53 unless it says another; null if it is not an address.</summary>
    public static IPEndPoint? ParseDnsServer(string? server)
    {
        if (!IPEndPoint.TryParse(server ?? "", out var address) || address.Address.Equals(IPAddress.Any) || address.Address.Equals(IPAddress.IPv6Any))
            return null;
        // .NET also takes "53" for 0.0.0.53, and "010.0.0.1" for 8.0.0.1.
        if (address.AddressFamily == AddressFamily.InterNetwork && server!.Split(':')[0] != address.Address.ToString())
            return null;
        if (address.Port == 0)
            address.Port = 53;
        return address;
    }
}
