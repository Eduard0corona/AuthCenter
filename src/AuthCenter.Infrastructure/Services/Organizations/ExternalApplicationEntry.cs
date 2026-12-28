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

public static class EntryEligibilityExtensions
{
    /// <summary>
    /// Whether the person may sign in towards the application, which gives no access: consent asks
    /// them to accept or tells them that it is full.
    /// </summary>
    public static bool AllowsSignIn(this EntryEligibility eligibility) => eligibility is EntryEligibility.Open or EntryEligibility.Full;
}

/// <summary>Who may enter an organization's application by accepting to.</summary>
public sealed class ExternalApplicationEntry(AuthCenterDbContext db, IOptions<OrganizationSettings> settings)
{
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
