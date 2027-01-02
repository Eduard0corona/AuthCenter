using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

public sealed class SsoAccessGate : ISsoAccessGate
{
    private const string ProviderReason = "OrganizationSignInRequired";

    private readonly AuthCenterDbContext _db;
    private readonly IUserAccessService _userAccess;
    private readonly IAccessPolicyService _accessPolicies;
    private readonly IAuthenticationRiskService _authenticationRisk;
    private readonly IDateTimeProvider _clock;
    private readonly ExternalApplicationEntry _entry;
    private readonly OrganizationSettings _organizations;

    public SsoAccessGate(
        AuthCenterDbContext db,
        IUserAccessService userAccess,
        IAccessPolicyService accessPolicies,
        IAuthenticationRiskService authenticationRisk,
        IDateTimeProvider clock,
        ExternalApplicationEntry entry,
        IOptions<OrganizationSettings> organizations)
    {
        _db = db;
        _userAccess = userAccess;
        _accessPolicies = accessPolicies;
        _authenticationRisk = authenticationRisk;
        _clock = clock;
        _entry = entry;
        _organizations = organizations.Value;
    }

    public async Task<SsoSessionInfo?> ResolveSessionAsync(Guid? userId, Guid? sessionId, CancellationToken ct = default)
    {
        if (userId is not { } user || sessionId is not { } session)
            return null;
        var now = _clock.UtcNow;
        // The single sign-on session is the browser's refresh token row that belongs to no client.
        var row = await _db.RefreshTokens.AsNoTracking()
            .Where(token => token.Id == session && token.UserId == user && token.OAuthClientId == null &&
                token.RevokedAt == null && token.ExpiresAt > now && token.User.IsActive)
            .Select(token => new { token.AuthenticatedAt, token.CreatedAt, token.AuthenticationMethods, token.AssuranceLevel, token.ApplicationCode, token.OrganizationId, token.ExpiresAt })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;
        var methods = AuthenticationContext.ParseMethods(row.AuthenticationMethods);
        return new SsoSessionInfo(
            user,
            session,
            row.AuthenticatedAt ?? row.CreatedAt,
            methods.Count > 0 ? methods : [DomainConstants.AuthenticationMethods.Password],
            row.AssuranceLevel is { } level && Enum.IsDefined(typeof(AuthenticationAssuranceLevel), level)
                ? (AuthenticationAssuranceLevel)level
                : AuthenticationAssuranceLevel.Password,
            row.ApplicationCode,
            row.OrganizationId,
            row.OrganizationId is null ? null : row.ExpiresAt);
    }

    public async Task<SsoAccessDecision> EvaluateAsync(
        SsoSessionInfo session,
        Guid applicationSystemId,
        AuthenticationAssuranceLevel? requestedAssurance,
        string? ipAddress,
        string? userAgent,
        bool offersEntry = false,
        CancellationToken ct = default)
    {
        // Before anything else: even a denial would tell whoever runs that provider what the person has here.
        var owner = await OwnerAsync(applicationSystemId, ct);
        if (session.IsOfAnotherOrganization(owner))
            return new SsoAccessDecision(SsoAccessOutcome.SignInAgain, session.Assurance, null, "OrganizationSession");

        // Before the access: what the provider proves may be what gives it. A passkey is not the provider, which
        // never gives its level, so whoever is asked for both would go from one to the other for ever.
        var needsProvider = await NeedsProviderAsync(session.UserId, owner, ct);
        if (needsProvider && session.OrganizationId is null)
        {
            var outcome = requestedAssurance >= AuthenticationAssuranceLevel.PhishingResistant ? SsoAccessOutcome.Denied : SsoAccessOutcome.SignInAgain;
            return new SsoAccessDecision(outcome, session.Assurance, null, ProviderReason);
        }

        EntryEligibility? entry = null;
        if (!await _userAccess.HasActiveAccessAsync(session.UserId, applicationSystemId, ct))
        {
            entry = offersEntry ? await _entry.CheckAsync(session.UserId, applicationSystemId, ct, session.OrganizationId) : EntryEligibility.NotOpen;
            if (entry == EntryEligibility.NotOpen)
                return new SsoAccessDecision(SsoAccessOutcome.Denied, session.Assurance, null, "NoApplicationAccess");
        }

        var password = await OutsidePasswordAsync(session, applicationSystemId, ct);
        if (password == OutsidePassword.Refused)
            return new SsoAccessDecision(SsoAccessOutcome.SignInAgain, session.Assurance, null, "PasswordFromOutside", entry);

        var signals = await _authenticationRisk.AssessAndRecordAsync(session.UserId, ipAddress, userAgent, ct: ct);
        var policy = await _accessPolicies.EvaluateAsync(new AccessPolicyEvaluationContext(
            session.UserId,
            applicationSystemId,
            ipAddress,
            _clock.UtcNow,
            signals.RiskLevel,
            session.Assurance), ct);
        if (!policy.IsAllowed)
            return new SsoAccessDecision(SsoAccessOutcome.Denied, session.Assurance, policy, "AccessPolicy");

        var required = policy.RequiredAssuranceLevel;
        if (policy.RequireMfa && required < AuthenticationAssuranceLevel.Mfa)
            required = AuthenticationAssuranceLevel.Mfa;
        var applicationRequiresMfa = await _db.ApplicationRegistrationSettings.AsNoTracking()
            .AnyAsync(item => item.ApplicationSystemId == applicationSystemId && item.RequireMfa, ct);
        var userHasMfa = await _db.UserMfaCredentials.AsNoTracking()
            .AnyAsync(item => item.UserId == session.UserId && item.IsEnabled, ct);
        if ((applicationRequiresMfa || userHasMfa) && required < AuthenticationAssuranceLevel.Mfa)
            required = AuthenticationAssuranceLevel.Mfa;
        if (requestedAssurance is { } requested && requested > required)
            required = requested;

        if (session.Assurance >= required)
            return new SsoAccessDecision(SsoAccessOutcome.Allowed, required, policy, "Allowed", entry);
        if (needsProvider && required >= AuthenticationAssuranceLevel.PhishingResistant)
            return new SsoAccessDecision(SsoAccessOutcome.Denied, required, null, ProviderReason, entry);
        // The stepped-up session would be this application's, as if its password had been written here,
        // and would then open the applications that admit none.
        return password == OutsidePassword.Accepted
            ? new SsoAccessDecision(SsoAccessOutcome.SignInAgain, required, policy, "PasswordFromOutside", entry)
            : new SsoAccessDecision(SsoAccessOutcome.StepUp, required, policy, "StepUpRequired", entry);
    }

    public async Task<bool> RequiresSignInAsync(SsoSessionInfo session, Guid applicationSystemId, CancellationToken ct = default) =>
        session.IsOfAnotherOrganization(await OwnerAsync(applicationSystemId, ct)) ||
        await OutsidePasswordAsync(session, applicationSystemId, ct) == OutsidePassword.Refused;

    public async Task<bool> RequiresOrganizationProviderAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default) =>
        await NeedsProviderAsync(userId, await OwnerAsync(applicationSystemId, ct), ct);

    private async Task<bool> NeedsProviderAsync(Guid userId, Guid? owner, CancellationToken ct) =>
        owner is { } organizationId && await OrganizationSignOnRules.IsRequiredAsync(_db, _organizations, organizationId, userId, ct);

    /// <summary>The organization of the application. Null for AuthCenter's own.</summary>
    private Task<Guid?> OwnerAsync(Guid applicationSystemId, CancellationToken ct) =>
        _db.ApplicationSystems.Where(item => item.Id == applicationSystemId).Select(item => item.OrganizationId).SingleOrDefaultAsync(ct);

    private enum OutsidePassword { None, Accepted, Refused }

    /// <summary>
    /// What an application of AuthCenter's own does with a password written where anybody can register.
    /// None: there is no such password, or the application is one of those where they are written.
    /// </summary>
    private async Task<OutsidePassword> OutsidePasswordAsync(SsoSessionInfo session, Guid applicationSystemId, CancellationToken ct)
    {
        if (!session.Methods.Contains(DomainConstants.AuthenticationMethods.Password))
            return OutsidePassword.None;
        var fromOutside = session.ApplicationCode == DomainConstants.SystemCodes.Organizations ||
            await _db.ApplicationSystems.AnyAsync(item => item.Code == session.ApplicationCode && item.OrganizationId != null, ct);
        if (!fromOutside || !await _db.ApplicationSystems.AnyAsync(item =>
                item.Id == applicationSystemId && item.OrganizationId == null && item.Code != DomainConstants.SystemCodes.Organizations, ct))
            return OutsidePassword.None;
        return await _db.ApplicationRegistrationSettings.AnyAsync(item => item.ApplicationSystemId == applicationSystemId && !item.AllowPasswordLogin, ct)
            ? OutsidePassword.Refused
            : OutsidePassword.Accepted;
    }
}
