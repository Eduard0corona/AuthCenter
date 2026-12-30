using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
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
    /// <summary>What a request leaves for the next one in the name of a person: sign-ins under way and proofs of who they are.</summary>
    private static readonly string[] PurposesWithAPerson =
    [
        AuthService.EnrollmentPurpose, ApplicationJoinService.OfferPurpose, FederationService.ResultPurpose,
        ReauthenticationService.CeremonyPurpose, ReauthenticationService.ProofPurpose
    ];

    /// <summary>
    /// Whether somebody gave the account anything beyond what registering gives to anybody. Then whoever takes
    /// it with the link of an email does not skip its second factor.
    /// </summary>
    public static Task<bool> WasGivenSomethingAsync(AuthCenterDbContext db, Guid userId, CancellationToken ct) => db.Users.AnyAsync(user => user.Id == userId &&
        (user.GroupMemberships.Any() ||
        db.OrganizationMembers.Any(member => member.UserId == userId) ||
        db.ApplicationOwners.Any(owner => owner.UserId == userId) ||
        // Where not everybody enters, somebody let them in.
        user.ApplicationAccesses.Any(access => access.IsActive && access.ApplicationSystem.RegistrationSettings!.RegistrationMode != ApplicationRegistrationMode.Open) ||
        db.UserRoles.Any(held => held.UserId == userId && !db.ApplicationRegistrationSettings.Any(registration => registration.DefaultRoleId == held.RoleId))), ct);

    /// <summary>What Identity has against the password, before anything is changed.</summary>
    public static async Task<List<string>> FindWeaknessesAsync(UserManager<ApplicationUser> users, ApplicationUser account, string password)
    {
        foreach (var validator in users.PasswordValidators)
        {
            if (await validator.ValidateAsync(users, account, password) is { Succeeded: false } weak)
                return weak.Errors.Select(error => error.Description).ToList();
        }
        return [];
    }

    /// <summary>
    /// Keeps everybody else from changing the account until the transaction of the caller ends. False if it
    /// is no longer unconfirmed, or active.
    /// </summary>
    public static async Task<bool> TryHoldAsync(AuthCenterDbContext db, Guid userId, DateTime now, CancellationToken ct) =>
        !db.Database.IsRelational() ||
        await db.Users
            .Where(user => user.Id == userId && !user.EmailConfirmed && user.IsActive)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.UpdatedAt, now), ct) == 1;

    /// <summary>
    /// Ends the sessions and the refresh tokens of every client, which are told, and the codes not yet
    /// redeemed. Whoever renews one holds its row and then needs that of the account, so this goes before
    /// holding the account; and again after, for what they wrote meanwhile.
    /// </summary>
    public static async Task EndGrantsAsync(AuthCenterDbContext db, IRefreshTokenService refreshTokens, Guid userId, CancellationToken ct)
    {
        await refreshTokens.RevokeAllForUserAsync(userId, ct);
        await DeleteAsync(db, db.OAuthAuthorizationCodes.Where(code => code.UserId == userId && !code.IsUsed), ct);
    }

    /// <summary>
    /// Makes it its owner's, with this name and only this password. Everything that signs in or was signed
    /// in goes away, and what a stranger decided for the person. The caller holds the account.
    /// </summary>
    /// <param name="wasGivenSomething">
    /// Then its second factor stays, with the places that it knows, which may ask for it: a stolen mailbox must
    /// not be enough to skip it. So does the profile, which others may have written.
    /// </param>
    public static async Task TakeBackAsync(
        AuthCenterDbContext db, UserManager<ApplicationUser> users, IRefreshTokenService refreshTokens,
        ApplicationUser user, string fullName, string password, DateTime now, CancellationToken ct, bool wasGivenSomething = false)
    {
        user.FullName = fullName;
        user.EmailConfirmed = true;
        user.PasswordHash = users.PasswordHasher.HashPassword(user, password);
        (user.HasLocalPassword, user.MustChangePassword, user.IsExternalUser) = (true, false, false);
        (user.AccessFailedCount, user.LockoutEnd) = (0, null);
        if (!wasGivenSomething)
            (user.PictureUrl, user.PhoneNumber, user.PhoneNumberConfirmed) = (null, null, false);
        user.UpdatedAt = now;
        user.Version++;

        await EndGrantsAsync(db, refreshTokens, user.Id, ct);
        await DeleteAsync(db, db.UserPasskeys.Where(passkey => passkey.UserId == user.Id), ct);
        await DeleteAsync(db, db.UserTrustedDevices.Where(device => device.UserId == user.Id), ct);
        await DeleteAsync(db, db.ExternalIdentityProviders.Where(provider => provider.UserId == user.Id), ct);
        await DeleteAsync(db, db.OAuthConsentGrants.Where(consent => consent.UserId == user.Id), ct);
        if (!wasGivenSomething)
        {
            await DeleteAsync(db, db.UserMfaCredentials.Where(factor => factor.UserId == user.Id), ct);
            // Or the owner would be the one who signs in from an unknown place.
            await DeleteAsync(db, db.AuthenticationObservations.Where(observation => observation.UserId == user.Id), ct);
        }
        // Some write the id without hyphens.
        var (id, compactId) = (user.Id.ToString("D"), user.Id.ToString("N"));
        await DeleteAsync(db, db.TransientStates.Where(state => PurposesWithAPerson.Contains(state.Purpose) &&
            state.Value != null && (state.Value.Contains(id) || state.Value.Contains(compactId))), ct);

        // It saves all of it. With the stamp end the links to reset the password or change the address, and
        // the sign-ins under way (see CredentialMark).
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
