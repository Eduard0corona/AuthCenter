using System.Net.Mail;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Federation;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>The one place that decides whether the identity provider of an organization is on, and whom it may speak for.</summary>
internal static class OrganizationSignOnRules
{
    public const string ProviderRequiredCode = "ORGANIZATION_PROVIDER_REQUIRED";
    public const string ProviderRequiredMessage = "The organization requires its people to sign in with its own identity provider.";
    private const int EmailMaxLength = 256;
    private const string GoogleHost = "accounts.google.com";

    /// <summary>The live connection that lets people in now: switched on, active, and of an active organization.</summary>
    public static async Task<OrganizationSignOnConnection?> LiveAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, CancellationToken ct) =>
        settings.SignOnEnabled
            ? await db.OrganizationSignOnConnections.AsNoTracking().SingleOrDefaultAsync(connection =>
                connection.OrganizationId == organizationId && connection.IsLive &&
                db.OrganizationSignOns.Any(signOn => signOn.OrganizationId == organizationId && signOn.IsActive) &&
                db.Organizations.Any(organization => organization.Id == organizationId && organization.Status == OrganizationStatus.Active), ct)
            : null;

    /// <summary>A provider that is live and required, and the domains whose people enter only with it.</summary>
    private sealed record Requirement(FederationProviderSummary Provider, IReadOnlyCollection<string> Domains);

    /// <summary>
    /// The provider of the organization, if this person may enter its applications only with it: by the address of
    /// their account or by what the provider once gave for it, which stays when they change one and unlink the other;
    /// or, if they never used the provider, by the domain that an access of theirs keeps of an address from before.
    /// </summary>
    public static async Task<FederationProviderSummary?> FindRequiredAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, Guid userId, CancellationToken ct)
    {
        if (await RequirementAsync(db, settings, organizationId, ct) is not { } requirement)
            return null;
        var provider = OrganizationSignOnIdentities.ProviderKey(organizationId);
        var addressesAndDomains = await db.ExternalIdentityProviders.Where(link => link.UserId == userId && link.Provider == provider).Select(link => (string?)link.Email)
            .Concat(db.Users.Where(user => user.Id == userId).Select(user => user.Email))
            .Concat(db.UserApplicationAccesses
                .Where(access => access.UserId == userId && access.IsActive && access.FormerOrganizationDomain != null && access.ApplicationSystem.OrganizationId == organizationId)
                .Select(access => access.FormerOrganizationDomain))
            .ToListAsync(ct);
        return addressesAndDomains.Exists(item => IsCovered(item?.Contains('@') == true ? FederationDomains.OfEmail(item) : item, requirement.Domains)) ? requirement.Provider : null;
    }

    /// <summary>Whether there is one.</summary>
    public static async Task<bool> IsRequiredAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, Guid userId, CancellationToken ct) =>
        await FindRequiredAsync(db, settings, organizationId, userId, ct) is not null;

    /// <summary>The same of an address that may have no account.</summary>
    public static async Task<bool> IsRequiredAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, string? email, CancellationToken ct) =>
        await RequirementAsync(db, settings, organizationId, ct) is { } requirement && IsCovered(FederationDomains.OfEmail(email), requirement.Domains);

    /// <summary>
    /// Null if the provider does not let them in now (as <see cref="LiveAsync"/>) or is not required. In one query and
    /// without the secret: every authorization of an application of an organization asks for it.
    /// </summary>
    private static async Task<Requirement?> RequirementAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, CancellationToken ct)
    {
        if (!settings.SignOnEnabled)
            return null;
        var verified = OrganizationDomains.Verified(db);
        var found = await db.OrganizationSignOnConnections
            .Where(connection => connection.OrganizationId == organizationId && connection.IsLive &&
                db.OrganizationSignOns.Any(signOn => signOn.OrganizationId == organizationId && signOn.IsActive && signOn.IsRequired))
            .Select(connection => new
            {
                connection.Id,
                connection.Protocol,
                OrganizationName = db.Organizations.Where(organization => organization.Id == organizationId && organization.Status == OrganizationStatus.Active)
                    .Select(organization => organization.Name).FirstOrDefault(),
                Domains = verified.Where(domain => domain.OrganizationId == organizationId).Select(domain => domain.Name).ToList()
            })
            .SingleOrDefaultAsync(ct);
        return found?.OrganizationName is { } name
            ? new Requirement(new FederationProviderSummary { Id = found.Id, Name = name, Protocol = found.Protocol.ToString() }, found.Domains)
            : null;
    }

    /// <param name="OrganizationName">What people see of it: the provider has no name of its own.</param>
    public sealed record Offer(OrganizationSignOnConnection Connection, string OrganizationName)
    {
        public FederationProviderSummary Summary => new() { Id = Connection.Id, Name = OrganizationName, Protocol = Connection.Protocol.ToString() };
    }

    /// <summary>
    /// What the sign-in of an application offers: the live provider of its organization, if that has a verified
    /// domain that it may speak for.
    /// </summary>
    /// <param name="domain">That of an address, normalized. Null for any: nobody was named yet.</param>
    public static async Task<Offer?> FindOfferAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid applicationSystemId, string? domain, CancellationToken ct)
    {
        if (!settings.SignOnEnabled ||
            await db.ApplicationSystems.Where(item => item.Id == applicationSystemId).Select(item => item.OrganizationId).SingleOrDefaultAsync(ct) is not { } organizationId ||
            await LiveAsync(db, settings, organizationId, ct) is not { } connection)
            return null;
        var verified = await OrganizationDomains.VerifiedAsync(db, organizationId, ct);
        if (domain is null ? verified.Count == 0 : !IsCovered(domain, verified))
            return null;
        return new Offer(connection, await db.Organizations.Where(item => item.Id == organizationId).Select(item => item.Name).SingleAsync(ct));
    }

    /// <summary>
    /// The address that an identity counts with, or the code of why it does not count. What the provider says
    /// of having verified it is not looked at: it speaks for the domains that the organization proved, and for no other.
    /// </summary>
    public static (string? Email, string? ErrorCode) Accept(OrganizationSignOnConnection connection, UpstreamIdentity identity, IReadOnlyCollection<string> verifiedDomains)
    {
        // Entra gives no email to an account without a mailbox, but its user name is an address.
        var email = (identity.Email ?? (FederationDomains.OfEmail(identity.PreferredUserName) is null ? null : identity.PreferredUserName))?.Trim();
        if (string.IsNullOrEmpty(email))
            return (null, "ORGANIZATION_EMAIL_MISSING");
        if (!IsPlainAddress(email) || !IsCovered(FederationDomains.OfEmail(email), verifiedDomains))
            return (null, "ORGANIZATION_EMAIL_NOT_ALLOWED");
        // Anybody can have a personal Google account with the address of a company. Those of its Workspace say so.
        if (IsGoogle(connection) && !IsCovered(FederationDomains.Normalize(identity.HostedDomain), verifiedDomains))
            return (null, "ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED");
        return (email, null);
    }

    private static bool IsCovered(string? domain, IReadOnlyCollection<string> verifiedDomains) =>
        domain is not null && verifiedDomains.Any(verified => DomainNames.Covers(verified, domain));

    /// <summary>One address, with neither a name nor another one around it.</summary>
    private static bool IsPlainAddress(string email) =>
        email.Length <= EmailMaxLength && MailAddress.TryCreate(email, out var address) && address.Address == email;

    /// <summary>By SAML it is the Workspace of one company, which signs for nobody else.</summary>
    private static bool IsGoogle(OrganizationSignOnConnection connection) =>
        connection.Protocol == FederationProtocol.Oidc && Uri.TryCreate(connection.Issuer, UriKind.Absolute, out var issuer) &&
        string.Equals(issuer.Host.TrimEnd('.'), GoogleHost, StringComparison.OrdinalIgnoreCase);
}
