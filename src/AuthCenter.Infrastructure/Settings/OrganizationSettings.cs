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

    /// <summary>How many organizations one person may create.</summary>
    public int MaxPerPerson { get; set; } = 3;

    /// <summary>How many active applications one organization may have.</summary>
    public int MaxApplications { get; set; } = 10;

    /// <summary>How many people may have access to an application while it is in testing.</summary>
    public int MaxPeopleInTesting { get; set; } = 25;

    /// <summary>
    /// Whether nobody new may register in the application, whatever its own settings say: the panel,
    /// while self-service is off.
    /// </summary>
    public bool ClosesRegistration(string applicationCode) =>
        !Enabled && applicationCode == DomainConstants.SystemCodes.Organizations;
}
