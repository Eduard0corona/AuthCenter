namespace AuthCenter.Domain.Enums;

public enum OrganizationDomainState
{
    /// <summary>Added, and never proven.</summary>
    Pending,
    Verified,

    /// <summary>It was proven, and its record is no longer found.</summary>
    Lost
}
