using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// The security stamp that the account of the open session had when its request was let in, and the
/// organization whose identity provider opened it, if one did. Nobody's without a session.
/// </summary>
public sealed class OpenSession
{
    public Guid? UserId { get; private set; }
    public string? SecurityStamp { get; private set; }

    public Guid? OrganizationId { get; private set; }

    public void Set(Guid userId, string? securityStamp, Guid? organizationId = null) => (UserId, SecurityStamp, OrganizationId) = (userId, securityStamp, organizationId);
}

/// <summary>
/// Writes what will let somebody in later: a passkey, a linked provider, a second factor, a trusted
/// device. Only while the account has the credentials that whoever asks for it proved: a request that was
/// already past the session check when the account went back to its owner, or its password was reset,
/// would leave them a way in behind it.
/// </summary>
public sealed class LastingCredentials(AuthCenterDbContext db, UserManager<ApplicationUser> users, OpenSession session)
{
    public const string ChangedCode = "CREDENTIALS_CHANGED";
    public const string ChangedMessage = "The credentials of the account changed. Sign in again.";

    /// <summary>Whether the account as it was read is still the one of the session.</summary>
    public bool AreThoseOf(ApplicationUser user) => user.SecurityStamp == ProvedBy(user);

    /// <summary>Whether whoever asks is signed in to this account. What they then change goes through <see cref="TryWriteAsync"/>.</summary>
    public bool AreInOpenSessionOf(ApplicationUser user) => session.UserId == user.Id;

    private string? ProvedBy(ApplicationUser user) => session.UserId == user.Id ? session.SecurityStamp : user.SecurityStamp;

    /// <param name="write">
    /// Saves it, or returns false to leave everything as it was. The account is held meanwhile, and whoever
    /// takes it back waits and then finds it. It runs again from the start after a transient fault.
    /// </param>
    public Task<bool> TryWriteAsync(ApplicationUser user, Func<Task<bool>> write, CancellationToken ct)
    {
        var proved = ProvedBy(user);
        return db.RunRetriableAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            var account = db.Users.Where(item => item.Id == user.Id && item.IsActive && item.SecurityStamp == proved);
            // An update that changes nothing takes the row until the transaction ends.
            var isHeld = db.Database.IsRelational()
                ? await account.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), ct) == 1
                : await account.AnyAsync(ct);
            if (!isHeld || !await write())
                return false;
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return true;
        });
    }

    /// <param name="isNew">Otherwise it must still be there: Identity would add one that was just taken away.</param>
    public Task<bool> TrySavePasskeyAsync(ApplicationUser user, UserPasskeyInfo passkey, bool isNew, CancellationToken ct) => TryWriteAsync(user, async () =>
    {
        // The account is held, so what others wrote since it was read is not in the way.
        await db.Entry(user).ReloadAsync(ct);
        return (isNew || await users.GetPasskeyAsync(user, passkey.CredentialId) is not null) &&
            (await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded;
    }, ct);
}
