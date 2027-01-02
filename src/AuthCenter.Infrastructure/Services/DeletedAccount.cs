using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <summary>What deleting an account does, whoever asks for it.</summary>
internal static class DeletedAccount
{
    /// <summary>
    /// Takes the personal data that the providers gave out of every identity the person ever linked. The rows
    /// stay, with the identifier of the provider: without it the same identity would start another account, and
    /// a company's provider would give it back the access that an administrator had withdrawn. The caller has
    /// already saved the account as deleted, in its transaction, so nobody links another meanwhile.
    /// </summary>
    public static async Task ForgetLinkedIdentitiesAsync(AuthCenterDbContext db, ApplicationUser deleted, CancellationToken ct)
    {
        foreach (var identity in await db.ExternalIdentityProviders.Where(item => item.UserId == deleted.Id).ToListAsync(ct))
            (identity.Email, identity.DisplayName, identity.PictureUrl) = (deleted.Email!, null, null);
    }
}
