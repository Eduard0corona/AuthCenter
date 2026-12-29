using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// An account that nobody confirmed: anybody could have created it with the address of somebody else, and
/// be waiting for its owner. Once the owner proves the address, whoever had it must be left with no way in.
/// </summary>
internal static class UnconfirmedAccount
{
    /// <summary>
    /// Keeps everybody else from changing the account until the transaction of the caller ends. False if it
    /// is no longer unconfirmed, or active.
    /// </summary>
    public static async Task<bool> TryHoldAsync(AuthCenterDbContext db, Guid userId, DateTime now, CancellationToken ct) => !db.Database.IsRelational() ||
        await db.Users.Where(user => user.Id == userId && !user.EmailConfirmed && user.IsActive).ExecuteUpdateAsync(setters => setters.SetProperty(user => user.UpdatedAt, now), ct) == 1;

    /// <summary>
    /// Makes it its owner's, with this name and only this password, or none. Everything that signs in or
    /// was signed in goes away, and what a stranger decided for the person. What others gave to the address
    /// stays: accesses, roles, groups and memberships, which are of whoever has it.
    /// </summary>
    /// <param name="passwordHash">Null for an account without password.</param>
    public static async Task TakeBackAsync(
        AuthCenterDbContext db, UserManager<ApplicationUser> users, IRefreshTokenService refreshTokens, ApplicationUser user, string fullName, string? passwordHash, DateTime now, CancellationToken ct)
    {
        user.FullName = fullName;
        user.EmailConfirmed = true;
        (user.PasswordHash, user.HasLocalPassword, user.MustChangePassword, user.IsExternalUser) = (passwordHash, passwordHash is not null, false, false);
        (user.AccessFailedCount, user.LockoutEnd) = (0, null);
        (user.PictureUrl, user.PhoneNumber, user.PhoneNumberConfirmed) = (null, null, false);
        user.UpdatedAt = now;
        user.Version++;

        // Sessions and the refresh tokens of every client, which are told; and the codes not yet redeemed.
        await refreshTokens.RevokeAllForUserAsync(user.Id, ct);
        await DeleteAsync(db, db.OAuthAuthorizationCodes.Where(code => code.UserId == user.Id && !code.IsUsed), ct);
        await DeleteAsync(db, db.UserPasskeys.Where(passkey => passkey.UserId == user.Id), ct);
        await DeleteAsync(db, db.UserMfaCredentials.Where(factor => factor.UserId == user.Id), ct);
        await DeleteAsync(db, db.UserTrustedDevices.Where(device => device.UserId == user.Id), ct);
        await DeleteAsync(db, db.ExternalIdentityProviders.Where(provider => provider.UserId == user.Id), ct);
        await DeleteAsync(db, db.OAuthConsentGrants.Where(consent => consent.UserId == user.Id), ct);
        // Or the owner would be the one who signs in from an unknown place.
        await DeleteAsync(db, db.AuthenticationObservations.Where(observation => observation.UserId == user.Id), ct);
        // Sign-ins left halfway, which end in a session or a new factor. Some write the id without hyphens.
        var (id, compactId) = (user.Id.ToString("D"), user.Id.ToString("N"));
        await DeleteAsync(db, db.TransientStates.Where(state => state.Value != null && (state.Value.Contains(id) || state.Value.Contains(compactId))), ct);

        // It saves all of it, and with the stamp the links to reset the password or change the address end.
        var updated = await users.UpdateSecurityStampAsync(user);
        if (!updated.Succeeded)
            throw new InvalidOperationException($"The account could not be taken back: {string.Join(", ", updated.Errors.Select(error => error.Code))}.");
    }

    /// <summary>In one statement, because what is read first may have been used, or cleaned up, before it is deleted.</summary>
    private static async Task DeleteAsync<T>(AuthCenterDbContext db, IQueryable<T> items, CancellationToken ct) where T : class
    {
        if (db.Database.IsRelational())
            await items.ExecuteDeleteAsync(ct);
        else
            db.RemoveRange(await items.ToListAsync(ct));
    }
}
