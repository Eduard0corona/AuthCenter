using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What accepting would do for somebody without access to an organization's application.</summary>
public enum EntryEligibility
{
    /// <summary>They would enter.</summary>
    Open,
    /// <summary>Nothing: it is not open, or not to them, who may have been withdrawn from it.</summary>
    NotOpen,
    /// <summary>They would enter once they confirm their address.</summary>
    EmailNotConfirmed,
    /// <summary>They would enter if there were room: it is in testing and has as many people as it may.</summary>
    Full
}

/// <param name="HasAccess">False for whoever may sign in only to be asked, at consent, whether they enter.</param>
/// <param name="NeedsConfirmedEmail">Not allowed, but only until they confirm their address.</param>
public sealed record SignInCheck(bool IsAllowed, bool HasAccess, bool NeedsConfirmedEmail);

/// <summary>Who may enter an organization's application by accepting to.</summary>
public sealed class ExternalApplicationEntry(AuthCenterDbContext db, IUserAccessService userAccess, IOptions<OrganizationSettings> settings)
{
    /// <summary>
    /// Whether somebody who proved who they are may have a session towards the application, which
    /// gives no access by itself. An internal one asks for the access. An organization's also lets in
    /// whoever could enter it, or could if there were room, and asks everybody for a confirmed address.
    /// </summary>
    public async Task<SignInCheck> CheckSignInAsync(Guid userId, Guid applicationSystemId, CancellationToken ct)
    {
        if (await userAccess.HasActiveAccessAsync(userId, applicationSystemId, ct))
        {
            var isUnconfirmed = await db.ApplicationSystems.AnyAsync(application => application.Id == applicationSystemId && application.OrganizationId != null, ct)
                && !await db.Users.AnyAsync(user => user.Id == userId && user.EmailConfirmed, ct);
            return new SignInCheck(!isUnconfirmed, true, isUnconfirmed);
        }
        var eligibility = await CheckAsync(userId, applicationSystemId, ct);
        return new SignInCheck(eligibility is EntryEligibility.Open or EntryEligibility.Full, false, eligibility == EntryEligibility.EmailNotConfirmed);
    }

    /// <summary>Whether somebody without access could enter by accepting. NotOpen for internal applications.</summary>
    public async Task<EntryEligibility> CheckAsync(Guid userId, Guid applicationSystemId, CancellationToken ct)
    {
        var application = await db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings)
            .SingleOrDefaultAsync(item => item.Id == applicationSystemId, ct);
        if (application is not { OrganizationId: not null, IsActive: true, RegistrationSettings: { RegistrationMode: ApplicationRegistrationMode.Open } registration })
            return EntryEligibility.NotOpen;

        // Any record of access counts: a withdrawn one is a decision that accepting must not undo.
        var person = await db.Users
            .Where(user => user.Id == userId && user.IsActive && user.DeletedAt == null && !user.ApplicationAccesses.Any(access => access.ApplicationSystemId == applicationSystemId))
            .Select(user => new { user.Email, user.EmailConfirmed })
            .SingleOrDefaultAsync(ct);
        if (person?.Email is null || !EmailDomains.IsAllowed(person.Email, registration.AllowedEmailDomains))
            return EntryEligibility.NotOpen;
        if (!person.EmailConfirmed)
            return EntryEligibility.EmailNotConfirmed;

        return ExternalApplications.IsInTesting(application) &&
            await db.UserApplicationAccesses.CountAsync(access => access.ApplicationSystemId == applicationSystemId && access.IsActive, ct) >= settings.Value.MaxPeopleInTesting
                ? EntryEligibility.Full
                : EntryEligibility.Open;
    }
}
