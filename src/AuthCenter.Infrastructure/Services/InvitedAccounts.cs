using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <param name="Application">The one to sign in to, with its registration settings.</param>
internal sealed record InvitedAccount(ApplicationUser User, ApplicationSystem Application, bool IsToTeam);

/// <summary>
/// The account of an invited address, for whoever has the link: a new one, or one that nobody confirmed,
/// which goes back to its owner (<see cref="UnconfirmedAccount"/>). It neither signs in nor accepts.
/// </summary>
public sealed class InvitedAccounts(
    AuthCenterDbContext db,
    UserManager<ApplicationUser> users,
    IRefreshTokenService refreshTokens,
    ITransientStateStore state,
    InvitationAcceptance invitations,
    IDateTimeProvider clock)
{
    private static OperationResult<Guid> AccountExists() =>
        OperationResult<Guid>.Failure("ACCOUNT_EXISTS", "This email address already has an account. Sign in to accept the invitation.");

    internal async Task<OperationResult<InvitedAccount>> RegisterAsync(RegisterInvitedRequest request, string? ipAddress, string? userAgent, CancellationToken ct)
    {
        // Chosen here, so that if the answer to the commit is lost the next attempt knows that it was this request.
        var auditId = Guid.NewGuid();
        InvitationAcceptance.Offer? offer = null;
        OperationResult<Guid> registered;
        try
        {
            registered = await db.RunRetriableAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
                var found = await invitations.FindOfferAsync(request.Token, ct);
                if (!found.IsSuccess)
                    return OperationResult<Guid>.Failure(found.ErrorCode, found.Message);
                offer = found.Data!;
                if (await invitations.RequiresProviderAsync(offer, ct))
                    return OperationResult<Guid>.Failure(OrganizationSignOnRules.ProviderRequiredCode, OrganizationSignOnRules.ProviderRequiredMessage);

                var changed = offer.Account is { } account
                    ? await TakeBackAsync(account, offer.State, request, auditId, ct)
                    : await CreateAsync(offer, request, ct);
                if (!changed.IsSuccess || await db.AuditLogs.AnyAsync(audit => audit.Id == auditId, ct))
                    return changed;

                db.AuditLogs.Add(new AuditLog
                {
                    Id = auditId,
                    Action = offer.Account is null ? "USER_REGISTERED" : "ACCOUNT_TAKEN_BACK",
                    UserId = changed.Data,
                    ApplicationCode = offer.Application.Code,
                    EntityName = nameof(ApplicationUser),
                    EntityId = changed.Data.ToString(),
                    IpAddress = ipAddress,
                    UserAgent = userAgent,
                    MetadataJson = JsonSerializer.Serialize(new { invitationId = offer.Invitation.Id }),
                    CreatedAt = clock.UtcNow
                });
                await db.SaveChangesAsync(ct);
                if (transaction is not null)
                    await transaction.CommitAsync(ct);
                return changed;
            });
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            registered = AccountExists();
        }
        if (!registered.IsSuccess)
            return OperationResult<InvitedAccount>.Failure(registered.ErrorCode, registered.Message, registered.Details);

        // Wrong codes of whoever had the account before are not the owner's.
        if (offer!.Account is not null)
            await SecondFactorAttempts.ClearAsync(state, registered.Data, ct);
        var user = await users.FindByIdAsync(registered.Data.ToString());
        return OperationResult<InvitedAccount>.Success(new InvitedAccount(user!, offer.Application, offer.IsToTeam));
    }

    private async Task<OperationResult<Guid>> CreateAsync(InvitationAcceptance.Offer offer, RegisterInvitedRequest request, CancellationToken ct)
    {
        var usesPasswords = offer.Application.RegistrationSettings!.AllowPasswordLogin;
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            FullName = request.FullName,
            Email = offer.Invitation.Email,
            UserName = offer.Invitation.Email,
            // The link reached it.
            EmailConfirmed = true,
            HasLocalPassword = usesPasswords,
            IsActive = true,
            CreatedAt = clock.UtcNow
        };
        var created = usesPasswords ? await users.CreateAsync(user, request.Password ?? string.Empty) : await users.CreateAsync(user);
        if (created.Succeeded)
            return OperationResult<Guid>.Success(user.Id);
        // Another request created it since this one looked, as when it reaches the unique index.
        return created.Errors.Any(error => error.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName))
            ? AccountExists()
            : Weak(created.Errors.Select(error => error.Description).ToList());
    }

    private async Task<OperationResult<Guid>> TakeBackAsync(
        ApplicationUser account, InvitedAccountState accountState, RegisterInvitedRequest request, Guid auditId, CancellationToken ct)
    {
        if (accountState == InvitedAccountState.Ready)
        {
            return await db.AuditLogs.AnyAsync(audit => audit.Id == auditId, ct)
                ? OperationResult<Guid>.Success(account.Id)
                : AccountExists();
        }
        if (accountState is InvitedAccountState.NeedsRecovery or InvitedAccountState.NeedsAdministrator)
            return NeedsRecovery();
        // Always one, whatever the application of the invitation uses: they may have signed in elsewhere with the one that goes.
        var password = request.Password ?? string.Empty;
        if (await UnconfirmedAccount.FindWeaknessesAsync(users, account, password) is { Count: > 0 } weaknesses)
            return Weak(weaknesses);

        await UnconfirmedAccount.EndGrantsAsync(db, refreshTokens, account.Id, ct);
        if (!await UnconfirmedAccount.TryHoldAsync(db, account.Id, clock.UtcNow, ct))
            return AccountExists();
        // Again, now that nothing more can be given to it.
        if (await UnconfirmedAccount.WasGivenSomethingAsync(db, account.Id, ct))
            return NeedsRecovery();
        await UnconfirmedAccount.TakeBackAsync(
            db, users, refreshTokens, await db.Users.SingleAsync(user => user.Id == account.Id, ct), request.FullName, password, clock.UtcNow, ct);
        return OperationResult<Guid>.Success(account.Id);
    }

    private static OperationResult<Guid> NeedsRecovery() =>
        OperationResult<Guid>.Failure("ACCOUNT_NEEDS_RECOVERY", "This email address has an account that is in use. Recover it and open the invitation again.");

    private static OperationResult<Guid> Weak(List<string> weaknesses) =>
        OperationResult<Guid>.Failure("WEAK_PASSWORD", string.Join("; ", weaknesses), weaknesses);
}
