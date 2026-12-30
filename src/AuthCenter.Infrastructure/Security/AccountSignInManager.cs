using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Security;

/// <summary>
/// Identity's, except when somebody else writes the account while a password is being checked. Identity
/// then gives up the count of failures and answers that the password is wrong: a right one is refused,
/// and a wrong one is not counted.
/// </summary>
internal sealed class AccountSignInManager(
    UserManager<ApplicationUser> users,
    IHttpContextAccessor context,
    IUserClaimsPrincipalFactory<ApplicationUser> claims,
    IOptions<IdentityOptions> options,
    ILogger<SignInManager<ApplicationUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<ApplicationUser> confirmation,
    AuthCenterDbContext db)
    : SignInManager<ApplicationUser>(users, context, claims, options, logger, schemes, confirmation)
{
    /// <summary>
    /// Checks again, from the start, against the account as the other left it: it may be locked by now,
    /// or have another password. It ends, because each turn takes a write of the account, and wrong
    /// passwords lock it.
    /// </summary>
    public override async Task<SignInResult> CheckPasswordSignInAsync(ApplicationUser user, string password, bool lockoutOnFailure)
    {
        while (true)
        {
            var result = await base.CheckPasswordSignInAsync(user, password, lockoutOnFailure);
            var entry = db.Entry(user);
            if (entry.State != EntityState.Modified)
                return result;

            // What the check changed was not saved, as far as EF Core knows.
            var read = entry.Property(account => account.ConcurrencyStamp).OriginalValue;
            var written = user.ConcurrencyStamp;
            await entry.ReloadAsync();
            if (entry.State == EntityState.Detached || !user.IsActive)
                return SignInResult.Failed;
            // It was saved after all, and only the answer was lost: the failure is counted. A count at zero
            // is of a right password, or of the failure that locked the account, and checking again tells.
            if (user.ConcurrencyStamp == written && user.AccessFailedCount > 0)
                return result;
            // Nobody else wrote it: it was refused for another reason, and would be again.
            if (user.ConcurrencyStamp == read)
                return result;
        }
    }
}
