using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// The link of an email proves the inbox, and not who created the account: anybody could have done it with
/// the address of somebody else. So an address is confirmed only for whoever also proves that the account is
/// theirs, with its password or its open session, or takes it by choosing a password (<see cref="UnconfirmedAccount"/>).
/// </summary>
public sealed class AddressProofs(
    AuthCenterDbContext db,
    UserManager<ApplicationUser> users,
    IRefreshTokenService refreshTokens,
    LastingCredentials credentials,
    ITransientStateStore state,
    IAuditService audit,
    IDateTimeProvider clock)
{
    /// <summary>The answer to a link that is not good, whatever the account is, or if there is none.</summary>
    private static OperationResult InvalidLink() => OperationResult.Failure("INVALID_TOKEN", "Email confirmation failed.");

    internal static OperationResult ProofRequired(string message) => OperationResult.Failure("ACCOUNT_PROOF_REQUIRED", message);

    public async Task<OperationResult> ConfirmAsync(ConfirmEmailRequest request, string? ipAddress, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(request.Email);
        // First of all: nobody without the link learns anything of the account.
        if (user is not { IsActive: true } || !await IsConfirmationAsync(user, request.Token))
            return InvalidLink();
        // It lasts longer than its use. There is nothing left to confirm, and it must not become a way to take a confirmed account.
        if (user.EmailConfirmed)
            return request.NewPassword is null ? OperationResult.Success() : InvalidLink();

        if (request.NewPassword is { } newPassword)
        {
            var taken = await TakeAsync(user.Id, account => IsConfirmationAsync(account, request.Token), newPassword, ipAddress, ct);
            if (taken is not { IsSuccess: true })
                return taken ?? InvalidLink();
        }
        else
        {
            if (!credentials.AreInOpenSessionOf(user))
            {
                if (!user.HasLocalPassword || user.PasswordHash is null || string.IsNullOrEmpty(request.Password))
                    return ProofRequired("Prove that the account is yours with its password or its open session, or choose a new password.");
                // Not as at sign-in, which counts the failures and locks: whoever has the link has the inbox, and would be shut out.
                if (users.PasswordHasher.VerifyHashedPassword(user, user.PasswordHash, request.Password) == PasswordVerificationResult.Failed)
                {
                    await audit.LogAsync("ACCOUNT_PASSWORD_FAILED", user.Id, ipAddress: ipAddress, metadata: new { reason = "EmailConfirmation" }, ct: ct);
                    return OperationResult.Failure("INVALID_PASSWORD", "Incorrect password.");
                }
            }
            // Only if nobody took the account since the proof was looked at.
            if (!await credentials.TryWriteAsync(user, () => WriteConfirmedAsync(user, ct), ct))
                return InvalidLink();
        }

        await audit.LogAsync("EMAIL_CONFIRMED", user.Id, ipAddress: ipAddress, ct: ct);
        return OperationResult.Success();
    }

    /// <summary>Whether it is a good link to recover the password. The first thing to look at, for the same reason.</summary>
    public Task<bool> IsResetAsync(ApplicationUser user, string token) =>
        users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token);

    private Task<bool> IsConfirmationAsync(ApplicationUser user, string token) =>
        users.VerifyUserTokenAsync(user, users.Options.Tokens.EmailConfirmationTokenProvider, UserManager<ApplicationUser>.ConfirmEmailTokenPurpose, token);

    private async Task<bool> WriteConfirmedAsync(ApplicationUser user, CancellationToken ct)
    {
        // The account is held, so what others wrote since it was read is not in the way.
        await db.Entry(user).ReloadAsync(ct);
        user.EmailConfirmed = true;
        return (await users.UpdateAsync(user)).Succeeded;
    }

    /// <summary>The same with the link to recover the password, for an account that nobody confirmed. Null if somebody just did.</summary>
    public Task<OperationResult?> TakeWithResetAsync(Guid userId, ResetPasswordRequest request, string? ipAddress, CancellationToken ct) =>
        TakeAsync(userId, user => IsResetAsync(user, request.Token), request.NewPassword, ipAddress, ct);

    /// <summary>
    /// Gives the account to whoever has the link, with the name that it has and only this password. Null if it
    /// is no longer unconfirmed. The caller looked at the link already, before all this work could tell anybody
    /// without a good one that the account is unconfirmed; here it is looked at again, because it may have changed.
    /// </summary>
    private async Task<OperationResult?> TakeAsync(Guid userId, Func<ApplicationUser, Task<bool>> isLinkOf, string password, string? ipAddress, CancellationToken ct)
    {
        // Chosen here, so that if the answer to the commit is lost the next attempt knows that it was this request.
        var auditId = Guid.NewGuid();
        var wasGivenSomething = false;
        var result = await db.RunRetriableAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            if (await db.AuditLogs.AnyAsync(item => item.Id == auditId, ct))
                return OperationResult.Success();
            var account = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == userId && user.IsActive, ct);
            if (account is null || !await isLinkOf(account))
                return InvalidLink();
            if (await UnconfirmedAccount.FindWeaknessesAsync(users, account, password) is { Count: > 0 } weaknesses)
                return OperationResult.Failure("WEAK_PASSWORD", string.Join(" ", weaknesses), weaknesses);

            await UnconfirmedAccount.EndGrantsAsync(db, refreshTokens, userId, ct);
            if (!await UnconfirmedAccount.TryHoldAsync(db, userId, clock.UtcNow, ct))
                return null;
            // Now that nothing more can be given to it.
            wasGivenSomething = await UnconfirmedAccount.WasGivenSomethingAsync(db, userId, ct);
            await UnconfirmedAccount.TakeBackAsync(
                db, users, refreshTokens, await db.Users.SingleAsync(user => user.Id == userId, ct), account.FullName, password, clock.UtcNow, ct, wasGivenSomething);
            db.AuditLogs.Add(new AuditLog
            {
                Id = auditId,
                Action = "ACCOUNT_TAKEN_BACK",
                UserId = userId,
                EntityName = nameof(ApplicationUser),
                EntityId = userId.ToString(),
                IpAddress = ipAddress,
                MetadataJson = JsonSerializer.Serialize(new { keptSecondFactor = wasGivenSomething }),
                CreatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return OperationResult.Success();
        });

        // Wrong codes of whoever had the account before are not the owner's.
        if (result is { IsSuccess: true } && !wasGivenSomething)
            await SecondFactorAttempts.ClearAsync(state, userId, ct);
        return result;
    }
}
