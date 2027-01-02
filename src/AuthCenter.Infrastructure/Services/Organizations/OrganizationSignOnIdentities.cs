using System.Security.Cryptography;
using System.Text;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Federation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// From whom the provider of an organization says that came to their account, which they share with everybody
/// else's applications. It gives no access: that is for whoever asks for the application to decide.
/// </summary>
internal sealed class OrganizationSignOnIdentities(
    AuthCenterDbContext db, UserManager<ApplicationUser> users, LastingCredentials credentials, ExternalApplicationEntry entry, IEmailService email, IDateTimeProvider clock)
{
    /// <summary>Of the links with every organization. They open its applications, and not the account.</summary>
    public const string ProviderPrefix = "Organization:";
    private const int NameMaxLength = 200;

    /// <param name="Name">What the provider calls them, if it does.</param>
    private sealed record Asserted(string ProviderKey, string SubjectKey, string Email, string? Name);

    public static string ProviderKey(Guid organizationId) => $"{ProviderPrefix}{organizationId:N}";

    /// <summary>SHA-256 in hexadecimal of issuer, line feed and subject: another provider of the same organization never matches, and any length fits.</summary>
    public static string SubjectKey(string issuer, string subject) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{issuer}\n{subject}")));

    /// <summary>The account that is linked already, that of the address or, if the application may admit them, a new one.</summary>
    public async Task<OperationResult<ApplicationUser>> ResolveAsync(
        Organization organization, ApplicationSystem application, OrganizationSignOnConnection connection, UpstreamIdentity identity, CancellationToken ct)
    {
        // Each time, whoever it is: what the organization proved of a domain may have ended since they were linked.
        var (address, refusal) = OrganizationSignOnRules.Accept(connection, identity, await OrganizationDomains.VerifiedAsync(db, organization.Id, ct));
        if (address is null)
            return Failure(refusal!, "The identity provider of the organization did not say that this is somebody of its domains.");

        var name = string.IsNullOrWhiteSpace(identity.Name) ? null : identity.Name.Trim();
        var asserted = new Asserted(ProviderKey(organization.Id), SubjectKey(connection.Issuer, identity.Subject), address, name?.Length > NameMaxLength ? name[..NameMaxLength] : name);
        try
        {
            if (await TryResolveAsync(organization, application, asserted, ct) is { } resolved)
                return resolved;
        }
        catch (DbUpdateException)
        {
            // As below. If it was anything else, it happens again.
        }
        // Another answer about the same person, in another tab, was written first: now there is what it left.
        db.ChangeTracker.Clear();
        return await TryResolveAsync(organization, application, asserted, ct) ?? Failure("JIT_PROVISIONING_FAILED", "The account could not be created.");
    }

    /// <returns>Null if the account that this was about to create was there already.</returns>
    private async Task<OperationResult<ApplicationUser>?> TryResolveAsync(Organization organization, ApplicationSystem application, Asserted asserted, CancellationToken ct)
    {
        // An identity is of the account that it was linked to first, whatever became of the link and of the address of
        // the account: with another one, whoever the organization withdrew would come back as somebody else. Also of a
        // deleted account, which the filter of the users hides.
        var link = await db.ExternalIdentityProviders.IgnoreQueryFilters().Include(item => item.User)
            .SingleOrDefaultAsync(item => item.Provider == asserted.ProviderKey && item.ProviderUserId == asserted.SubjectKey, ct);
        if (link is not null)
        {
            if (!link.User.IsActive || link.User.DeletedAt is not null)
                return Inactive();
            if (!link.IsActive)
                return await LinkAsync(organization, application, link.User, asserted, ct);
            // The address too: it says who has to enter this way, also after the organization changes its domain.
            (link.Email, link.LastUsedAt) = (asserted.Email, clock.UtcNow);
            await db.SaveChangesAsync(ct);
            return OperationResult<ApplicationUser>.Success(link.User);
        }

        if (await users.FindByEmailAsync(asserted.Email) is not { } user)
            return await CreateAsync(organization, application, asserted, ct);
        if (!user.IsActive)
            return Inactive();
        // Anybody could have created it with this address, and be in it: see FederationService.ResolveFederatedUserAsync.
        if (!user.EmailConfirmed)
            return Failure("ACCOUNT_LINKING_REQUIRED", "Nobody confirmed the address of the existing account. Recover it before signing in with this provider.");
        return await LinkAsync(organization, application, user, asserted, ct);
    }

    /// <summary>The account is held meanwhile: it is linked with the address and the credentials that it was read with, or not at all.</summary>
    private async Task<OperationResult<ApplicationUser>> LinkAsync(Organization organization, ApplicationSystem application, ApplicationUser user, Asserted asserted, CancellationToken ct) =>
        await credentials.TryWriteAsync(user, () => WriteLinkAsync(organization, application, user, asserted, ct), ct)
            ? OperationResult<ApplicationUser>.Success(user)
            : Failure("FEDERATION_RESULT_INVALID", "The account changed meanwhile. Sign in again.");

    private Task<OperationResult<ApplicationUser>?> CreateAsync(Organization organization, ApplicationSystem application, Asserted asserted, CancellationToken ct) => db.RunRetriableAsync(async () =>
    {
        // Somebody who could not enter afterwards gets no account from it.
        if (!await entry.AdmitsNewcomerAsync(users.NormalizeEmail(asserted.Email), application, ct))
            return Failure(ExternalApplicationEntry.AccessDeniedCode, "You do not have access to this application.");

        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        // Not an external user, whom only a provider signs in: this one reaches neither their data nor the rest of
        // AuthCenter, for which they get a password of their own (OrganizationOnlyAccounts).
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(), Email = asserted.Email, UserName = asserted.Email, FullName = asserted.Name ?? asserted.Email,
            EmailConfirmed = true, IsExternalUser = false, HasLocalPassword = false, IsActive = true, CreatedAt = clock.UtcNow
        };
        var created = await users.CreateAsync(user);
        if (!created.Succeeded)
        {
            return created.Errors.Any(error => error.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName))
                ? null
                : Failure("JIT_PROVISIONING_FAILED", string.Join("; ", created.Errors.Select(error => error.Description)));
        }
        if (!await TryPutLinkAsync(user, asserted, ct))
            return null;
        db.AddAudit("FEDERATION_USER_JIT_PROVISIONED", organization.Id, user.Id, nameof(OrganizationSignOn), organization.Id, new { }, clock.UtcNow, application.Code);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return OperationResult<ApplicationUser>.Success(user);
    });

    /// <summary>Inside the transaction that holds the account. False if the identity became somebody else's meanwhile.</summary>
    private async Task<bool> WriteLinkAsync(Organization organization, ApplicationSystem application, ApplicationUser user, Asserted asserted, CancellationToken ct)
    {
        var links = await db.ExternalIdentityProviders.AsNoTracking().Where(item => item.UserId == user.Id && item.Provider == asserted.ProviderKey)
            .Select(item => new { item.ProviderUserId, item.IsActive }).ToListAsync(ct);
        if (links.Exists(item => item.IsActive && item.ProviderUserId == asserted.SubjectKey))
            return true;
        if (!await TryPutLinkAsync(user, asserted, ct))
            return false;
        db.AddAudit("FEDERATION_IDENTITY_LINKED", organization.Id, user.Id, nameof(OrganizationSignOn), organization.Id, new { }, clock.UtcNow, application.Code);
        await db.SaveChangesAsync(ct);
        // Somebody who has another one of this organization is not told: for them nothing changes. Unless they had taken this one away.
        if (!links.Exists(item => item.IsActive) || links.Exists(item => item.ProviderUserId == asserted.SubjectKey))
        {
            await email.SendSecurityNoticeAsync(user.Email!, user.FullName, "Ya se puede entrar con el acceso de tu empresa",
                $"Ahora se puede entrar con tu cuenta en las aplicaciones de {organization.Name} usando el acceso de esa empresa. Sólo sirve para sus aplicaciones. Lo puedes ver en tu cuenta.", ct);
        }
        return true;
    }

    /// <summary>Adds it, or brings back the one that this same person had taken away. False if it is in use, or of somebody else.</summary>
    private async Task<bool> TryPutLinkAsync(ApplicationUser user, Asserted asserted, CancellationToken ct)
    {
        var link = await db.ExternalIdentityProviders.SingleOrDefaultAsync(item => item.Provider == asserted.ProviderKey && item.ProviderUserId == asserted.SubjectKey, ct);
        // The one read before waiting for the account may be older.
        if (link is not null)
            await db.Entry(link).ReloadAsync(ct);
        if (link is { IsActive: true } || (link is not null && link.UserId != user.Id))
            return false;
        if (link is null)
            db.ExternalIdentityProviders.Add(link = new ExternalIdentityProvider { Id = Guid.NewGuid(), UserId = user.Id, Provider = asserted.ProviderKey, ProviderUserId = asserted.SubjectKey });
        var now = clock.UtcNow;
        (link.Email, link.DisplayName) = (asserted.Email, asserted.Name);
        (link.LinkedAt, link.LastUsedAt, link.IsActive) = (now, now, true);
        return true;
    }

    private static OperationResult<ApplicationUser> Inactive() => Failure("USER_INACTIVE", "Linked user is inactive.");
    private static OperationResult<ApplicationUser> Failure(string code, string message) => OperationResult<ApplicationUser>.Failure(code, message);
}
