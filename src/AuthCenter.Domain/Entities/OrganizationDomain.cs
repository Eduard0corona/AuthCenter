using AuthCenter.Domain.Common;
using AuthCenter.Domain.Enums;

namespace AuthCenter.Domain.Entities;

/// <summary>
/// A domain that an organization says is its own. It proves it with a TXT record whose value is only
/// for that organization and that domain.
/// </summary>
public class OrganizationDomain : IVersionedEntity
{
    public const int TokenLength = 32;

    public Guid Id { get; set; }
    public long Version { get; set; }
    public Guid OrganizationId { get; set; }

    /// <summary>As <see cref="DomainNames.Normalize"/> gives it.</summary>
    public string Name { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }

    /// <summary>When it was proven, or proven again after it was lost. Null if it never was.</summary>
    public DateTime? VerifiedAt { get; set; }
    public DateTime? LostAt { get; set; }

    /// <summary>
    /// The last time that the DNS answered, whatever it said: its silence counts from here. After some
    /// time in which AuthCenter did not ask, a week before it asked again, as if that check were on time.
    /// </summary>
    public DateTime? AnsweredAt { get; set; }

    /// <summary>When to look for the record again; null while there is nothing to repeat.</summary>
    public DateTime? NextCheckAt { get; set; }

    /// <summary>How many checks in a row did not find the record of a verified domain.</summary>
    public int FailedChecks { get; set; }

    public Organization Organization { get; set; } = null!;

    public OrganizationDomainState State =>
        LostAt is not null ? OrganizationDomainState.Lost : VerifiedAt is not null ? OrganizationDomainState.Verified : OrganizationDomainState.Pending;

    /// <summary>Where the organization publishes the TXT record, and what it says.</summary>
    public string RecordName => $"{DomainNames.RecordPrefix}{Name}";
    public string RecordValue => $"authcenter-domain-verification={Token}";
}
