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

    /// <summary>
    /// Whether this person may enter the applications of the organization only with its provider: by the address of
    /// their account or by what the provider once gave for it, which stays when they change one and unlink the other;
    /// or by an access that they have since the address was of the organization, if they never used the provider.
    /// </summary>
    public static async Task<bool> IsRequiredAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, Guid userId, CancellationToken ct)
    {
        if (await RequiredDomainsAsync(db, settings, organizationId, ct) is not { Count: > 0 } domains)
            return false;
        var provider = OrganizationSignOnIdentities.ProviderKey(organizationId);
        var addresses = await db.ExternalIdentityProviders.Where(link => link.UserId == userId && link.Provider == provider).Select(link => link.Email)
            .Concat(db.Users.Where(user => user.Id == userId).Select(user => user.Email)).ToListAsync(ct);
        return addresses.Exists(address => IsCovered(FederationDomains.OfEmail(address), domains)) ||
            await db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.IsActive && access.HadOrganizationAddress &&
                access.ApplicationSystem.OrganizationId == organizationId, ct);
    }

    /// <summary>The same of an address that may have no account.</summary>
    public static async Task<bool> IsRequiredAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, string? email, CancellationToken ct) =>
        IsCovered(FederationDomains.OfEmail(email), await RequiredDomainsAsync(db, settings, organizationId, ct));

    /// <summary>Those whose people enter only with the provider. None if it does not let them in now, or is not required.</summary>
    private static async Task<IReadOnlyCollection<string>> RequiredDomainsAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, CancellationToken ct) =>
        await LiveAsync(db, settings, organizationId, ct) is not null &&
        await db.OrganizationSignOns.AnyAsync(signOn => signOn.OrganizationId == organizationId && signOn.IsRequired, ct)
            ? await OrganizationDomains.VerifiedAsync(db, organizationId, ct)
            : [];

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
