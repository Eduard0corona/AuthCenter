namespace AuthCenter.Contracts.Requests.Organizations;

public sealed class AddOrganizationDomainRequest
{
    /// <summary>A domain of the organization, such as acme.com, without scheme or path. It also serves for everything below it.</summary>
    public string Name { get; init; } = string.Empty;
}
