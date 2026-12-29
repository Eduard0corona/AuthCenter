using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Security;

/// <summary>
/// Identity's, except when a right password was stored with less work than today's. Identity stores it
/// again as if it were a new one, with another security stamp, which would refuse whoever else is
/// signing in with that same password.
/// </summary>
internal sealed class AccountManager(
    IUserStore<ApplicationUser> store,
    IOptions<IdentityOptions> options,
    IPasswordHasher<ApplicationUser> hasher,
    IEnumerable<IUserValidator<ApplicationUser>> userValidators,
    IEnumerable<IPasswordValidator<ApplicationUser>> passwordValidators,
    ILookupNormalizer normalizer,
    IdentityErrorDescriber errors,
    IServiceProvider services,
    ILogger<UserManager<ApplicationUser>> logger,
    AuthCenterDbContext db)
    : UserManager<ApplicationUser>(store, options, hasher, userValidators, passwordValidators, normalizer, errors, services, logger)
{
    protected override async Task<PasswordVerificationResult> VerifyPasswordAsync(IUserPasswordStore<ApplicationUser> store, ApplicationUser user, string password)
    {
        var result = await base.VerifyPasswordAsync(store, user, password);
        if (result != PasswordVerificationResult.SuccessRehashNeeded)
            return result;

        var proved = user.SecurityStamp;
        user.PasswordHash = PasswordHasher.HashPassword(user, password);
        if ((await UpdateUserAsync(user)).Succeeded)
            return PasswordVerificationResult.Success;
        // Somebody wrote the account first: with the same password, which is upgraded now or the next time, or with another one.
        await db.Entry(user).ReloadAsync(CancellationToken);
        return user.SecurityStamp == proved ? PasswordVerificationResult.Success : PasswordVerificationResult.Failed;
    }
}
