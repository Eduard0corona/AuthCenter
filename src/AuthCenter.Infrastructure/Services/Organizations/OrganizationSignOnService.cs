using System.Security.Cryptography.X509Certificates;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Federation;
using AuthCenter.Infrastructure.Services.Saml;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

internal sealed class OrganizationSignOnService(
    AuthCenterDbContext db,
    OrganizationChanges changes,
    FederationService federation,
    SamlUpstream saml,
    SamlIdentityProviderKeys itself,
    IDataProtectionProvider dataProtection,
    IEmailService email,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options,
    IOptions<OidcSettings> oidc,
    IOptions<JwtSettings> jwt,
    ILogger<OrganizationSignOnService> logger) : IOrganizationSignOnService
{
    /// <summary>The tenant of every personal Microsoft account, in the issuer of each of its versions.</summary>
    private const string PersonalMicrosoftAccounts = "9188040d-6c67-4c5b-b112-36a304b66dad";

    /// <summary>As the certificates of AuthCenter's own providers.</summary>
    private const int MinimumKeySize = 2048;

    private readonly OrganizationSettings _settings = options.Value;
    private readonly IDataProtector _secrets = dataProtection.CreateProtector(OidcUpstream.SecretPurpose);

    public Task<OrganizationSignOnDto> GetAsync(OrganizationAccess access, CancellationToken ct = default) => ReadAsync(access.OrganizationId, ct);

    // --- Preparing and trying it ---------------------------------------------------------------

    /// <summary>A provider as it was asked for, in the shape it is stored in. What is null may be kept from the one before.</summary>
    private sealed record Configuration(FederationProtocol Protocol, string Issuer, string? ClientId, string? ProtectedSecret, string? SingleSignOnUrl, string? Certificate);

    public async Task<OperationResult<OrganizationSignOnDto>> SaveConnectionAsync(OrganizationAccess access, SaveSignOnConnectionRequest request, CancellationToken ct = default)
    {
        if (!_settings.SignOnEnabled)
            return NotAvailable<OrganizationSignOnDto>();
        var read = Read(request);
        if (!read.IsSuccess)
            return Failure(read.ErrorCode, read.Message);

        return await ChangeAsync(access, async eventId =>
        {
            var signOn = await FindAsync(access, ct);
            var isNew = signOn is null;
            signOn ??= new OrganizationSignOn { OrganizationId = access.OrganizationId, CreatedAt = clock.UtcNow };
            // The first time too: whoever saw nothing set up does not replace what somebody else just saved.
            if (!signOn.TryAdvance(request.Version))
                return Conflict();
            var connections = await ConnectionsOf(access.OrganizationId).ToListAsync(ct);
            var draft = connections.Find(item => !item.IsLive);
            var configuration = Complete(read.Data!, draft ?? connections.Find(item => item.IsLive));
            if (configuration is { Protocol: FederationProtocol.Oidc, ProtectedSecret: null })
                return Refused("A client secret is required for a provider, or a client, that did not have one stored.");
            if (configuration is { Protocol: FederationProtocol.Saml2, Certificate: null })
                return Refused("The signing certificate is required for a provider that did not have one stored.");

            if (isNew)
                db.OrganizationSignOns.Add(signOn);
            else
                signOn.UpdatedAt = clock.UtcNow;
            if (draft is not null)
                db.OrganizationSignOnConnections.Remove(draft);
            Audit(eventId, "ORGANIZATION_SIGN_ON_SAVED", access, new
            {
                protocol = configuration.Protocol.ToString(), configuration.Issuer, configuration.ClientId, configuration.SingleSignOnUrl, secretChanged = read.Data!.ProtectedSecret is not null
            });
            // The old draft goes first: only one fits.
            await db.SaveChangesAsync(ct);
            // A new row, and not the same one changed: a test that is under way is of what it began with.
            db.OrganizationSignOnConnections.Add(new OrganizationSignOnConnection
            {
                Id = Guid.NewGuid(), OrganizationId = access.OrganizationId, Protocol = configuration.Protocol, Issuer = configuration.Issuer, ClientId = configuration.ClientId,
                ProtectedClientSecret = configuration.ProtectedSecret, SamlSingleSignOnUrl = configuration.SingleSignOnUrl, SamlSigningCertificatePem = configuration.Certificate, CreatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync(ct);
            return Made(new Notice("Se guardó un proveedor de identidad",
                "guardó un proveedor de identidad en la empresa",
                "Sirve para que sus personas entren con él a las aplicaciones de la empresa. Todavía no cambia nada: antes hay que probarlo y activarlo."));
        }, ct);
    }

    /// <summary>What is wrong with it whoever stored what before; the shape of each field was already checked.</summary>
    private OperationResult<Configuration> Read(SaveSignOnConnectionRequest request)
    {
        static OperationResult<Configuration> Refuse(string message) => OperationResult<Configuration>.Failure("INVALID_SIGN_ON_CONNECTION", message);

        var issuer = request.Issuer.Trim();
        if (IsItself(issuer))
            return Refuse("AuthCenter cannot be its own identity provider.");
        if (request.Protocol == nameof(FederationProtocol.Oidc))
        {
            if (issuer.Contains(PersonalMicrosoftAccounts, StringComparison.OrdinalIgnoreCase))
                return Refuse("Personal Microsoft accounts are not of the organization. Use the issuer of its own tenant.");
            var secret = request.ClientSecret?.Trim();
            return OperationResult<Configuration>.Success(new(FederationProtocol.Oidc, issuer, request.ClientId!.Trim(), string.IsNullOrEmpty(secret) ? null : _secrets.Protect(secret), null, null));
        }

        if (!IsSamlAvailable)
            return Refuse("AuthCenter has no SAML certificate at the moment. Use OpenID Connect.");
        var singleSignOnUrl = request.SamlSingleSignOnUrl!.Trim();
        if (IsItself(singleSignOnUrl))
            return Refuse("AuthCenter cannot be its own identity provider.");
        string? pem = null;
        if (!string.IsNullOrWhiteSpace(request.SamlSigningCertificatePem))
        {
            if (!SamlUpstream.TryCertificate(request.SamlSigningCertificatePem, out var parsed))
                return Refuse("The signing certificate is not one in PEM format.");
            using var certificate = parsed!;
            using var key = certificate.GetRSAPublicKey();
            if (key is not { KeySize: >= MinimumKeySize })
                return Refuse($"The signing certificate must have an RSA key of at least {MinimumKeySize} bits.");
            // Only the certificate, whatever came with it.
            pem = certificate.ExportCertificatePem();
        }
        return OperationResult<Configuration>.Success(new(FederationProtocol.Saml2, issuer, null, null, singleSignOnUrl, pem));
    }

    /// <summary>
    /// What was left out, from the one before if it is the same provider. With another one it would be
    /// sending the secret to whatever address somebody writes, without knowing it.
    /// </summary>
    private static Configuration Complete(Configuration asked, OrganizationSignOnConnection? before)
    {
        if (before is null || before.Protocol != asked.Protocol || before.Issuer != asked.Issuer || before.ClientId != asked.ClientId)
            return asked;
        return asked with { ProtectedSecret = asked.ProtectedSecret ?? before.ProtectedClientSecret, Certificate = asked.Certificate ?? before.SamlSigningCertificatePem };
    }

    /// <summary>By its name as a provider, or by where it is.</summary>
    private bool IsItself(string address)
    {
        if (address == itself.EntityId)
            return true;
        var host = HostOf(address);
        return host is not null && (host == HostOf(jwt.Value.Issuer) || host == HostOf(oidc.Value.NormalizedPublicOrigin));

        static string? HostOf(string? address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri.IdnHost.TrimEnd('.').ToLowerInvariant() : null;
    }

    /// <summary>
    /// Without it, a draft that nobody finishes would keep the one that worked from being turned on again. It
    /// changes nothing that people use, so nobody has to be told.
    /// </summary>
    public Task<OperationResult<OrganizationSignOnDto>> DiscardDraftAsync(OrganizationAccess access, CancellationToken ct = default) =>
        ChangeAsync(access, async eventId =>
        {
            if (await ConnectionsOf(access.OrganizationId).SingleOrDefaultAsync(item => !item.IsLive, ct) is not { } draft || await FindAsync(access, ct) is not { } signOn)
                return NotConfigured<Notice?>("There is no identity provider being prepared.");
            signOn.TryAdvance(null);
            signOn.UpdatedAt = clock.UtcNow;
            db.OrganizationSignOnConnections.Remove(draft);
            Audit(eventId, "ORGANIZATION_SIGN_ON_DRAFT_DISCARDED", access, new { protocol = draft.Protocol.ToString(), draft.Issuer, draft.ClientId });
            await db.SaveChangesAsync(ct);
            return OperationResult<Notice?>.Success(null);
        }, ct);

    public async Task<OperationResult<StartFederationResponse>> StartTestAsync(OrganizationAccess access, string browserBinding, CancellationToken ct = default)
    {
        if (!_settings.SignOnEnabled)
            return NotAvailable<StartFederationResponse>();
        var connections = await ConnectionsOf(access.OrganizationId).AsNoTracking().ToListAsync(ct);
        return (connections.Find(item => !item.IsLive) ?? connections.Find(item => item.IsLive)) is { } connection
            ? await federation.StartOrganizationTestAsync(connection, access.UserId, browserBinding, ct)
            : NotConfigured<StartFederationResponse>("There is no identity provider to test yet.");
    }

    public async Task<OperationResult<SignOnTestDto>> CompleteTestAsync(OrganizationAccess access, string handle, string? browserBinding, CancellationToken ct = default)
    {
        if (!_settings.SignOnEnabled)
            return NotAvailable<SignOnTestDto>();
        var taken = await federation.TakeOrganizationTestAsync(access, handle, browserBinding, ct);
        if (!taken.IsSuccess)
            return OperationResult<SignOnTestDto>.Failure(taken.ErrorCode, taken.Message);

        var test = taken.Data!;
        var eventId = Guid.NewGuid();
        SignOnTestDto? told = null;
        return await changes.RunAsync(access, async () =>
        {
            // Recorded by the attempt before, of whose commit only the answer was lost.
            if (told is not null && await IsMadeAsync(eventId, ct))
                return OperationResult<SignOnTestDto>.Success(told);

            var connection = await ConnectionsOf(access.OrganizationId).SingleOrDefaultAsync(item => item.Id == test.ConnectionId, ct);
            // It was saved again, or discarded, since the test began: it says nothing of what there is now, so nothing is recorded.
            if (connection is null)
                return OperationResult<SignOnTestDto>.Success(Told(null, test.ErrorCode ?? "FEDERATION_PROVIDER_NOT_FOUND"));

            // With the domains of now, as it will be when somebody enters.
            var (address, error) = test.Identity is { } identity
                ? OrganizationSignOnRules.Accept(connection, identity, await OrganizationDomains.VerifiedAsync(db, access.OrganizationId, ct))
                : (null, test.ErrorCode);
            if (error is null)
                (connection.TestedAt, connection.TestedEmail) = (clock.UtcNow, address);
            Audit(eventId, "ORGANIZATION_SIGN_ON_TESTED", access, new { succeeded = error is null, errorCode = error });
            await db.SaveChangesAsync(ct);
            return OperationResult<SignOnTestDto>.Success(told = Told(address, error));
        }, ct);

        SignOnTestDto Told(string? address, string? error) => new()
        {
            Succeeded = error is null,
            Email = address ?? test.Identity?.Email ?? test.Identity?.PreferredUserName,
            Name = test.Identity?.Name,
            ErrorCode = error
        };
    }

    // --- Turning it on and off -----------------------------------------------------------------

    public async Task<OperationResult<OrganizationSignOnDto>> ActivateAsync(OrganizationAccess access, SignOnOptionsRequest request, CancellationToken ct = default)
    {
        if (!_settings.SignOnEnabled)
            return NotAvailable<OrganizationSignOnDto>();
        return await ChangeAsync(access, async eventId =>
        {
            var connections = await ConnectionsOf(access.OrganizationId).ToListAsync(ct);
            var (draft, live) = (connections.Find(item => !item.IsLive), connections.Find(item => item.IsLive));
            if (await FindAsync(access, ct) is not { } signOn || (draft ?? live) is not { } connection)
                return NotConfigured<Notice?>("There is no identity provider to turn on yet.");
            if (!signOn.TryAdvance(request.Version))
                return Conflict();
            if (await OrganizationDomains.VerifiedAsync(db, access.OrganizationId, ct) is [])
                return OperationResult<Notice?>.Failure("SIGN_ON_NEEDS_DOMAIN", "Verify a domain of the organization first: the provider only speaks for its addresses.");
            if (connection.TestedAt is null)
                return OperationResult<Notice?>.Failure("SIGN_ON_NOT_TESTED", "Test the identity provider as it is saved now, with success, before turning it on.");
            if (!await ApplyAsync(access, signOn, request, ct))
                return ApplicationNotFound();

            (signOn.IsActive, signOn.ActivatedAt) = (true, clock.UtcNow);
            Audit(eventId, "ORGANIZATION_SIGN_ON_ACTIVATED", access, new
            {
                protocol = connection.Protocol.ToString(), connection.Issuer, connection.ClientId, request.IsRequired, request.CountsAsSecondFactor, request.AdmittingApplicationIds
            });
            if (draft is not null && live is not null)
                db.OrganizationSignOnConnections.Remove(live);
            // The one that worked goes before the other takes its place: only one fits. Nobody sees it in between.
            await db.SaveChangesAsync(ct);
            connection.IsLive = true;
            await db.SaveChangesAsync(ct);
            return Made(new Notice("Se activó el inicio de sesión de la empresa",
                "activó el inicio de sesión con el proveedor de identidad de la empresa",
                request.IsRequired
                    ? "Quien tenga un correo de sus dominios entra a las aplicaciones de la empresa sólo con ese proveedor."
                    : "Quien tenga un correo de sus dominios puede entrar a las aplicaciones de la empresa con ese proveedor."));
        }, ct);
    }

    public async Task<OperationResult<OrganizationSignOnDto>> ChangeOptionsAsync(OrganizationAccess access, SignOnOptionsRequest request, CancellationToken ct = default)
    {
        if (!_settings.SignOnEnabled)
            return NotAvailable<OrganizationSignOnDto>();
        return await ChangeAsync(access, async eventId =>
        {
            if (await FindAsync(access, ct) is not { IsActive: true } signOn)
                return NotConfigured<Notice?>("The identity provider of the organization is off. Turn it on with these options.");
            if (!signOn.TryAdvance(request.Version))
                return Conflict();
            var before = new { signOn.IsRequired, signOn.CountsAsSecondFactor };
            if (!await ApplyAsync(access, signOn, request, ct))
                return ApplicationNotFound();

            Audit(eventId, "ORGANIZATION_SIGN_ON_CHANGED", access, new { from = before, to = new { request.IsRequired, request.CountsAsSecondFactor }, request.AdmittingApplicationIds });
            await db.SaveChangesAsync(ct);
            return Made(new Notice("Cambió el inicio de sesión de la empresa",
                "cambió las opciones del inicio de sesión con el proveedor de identidad de la empresa",
                request.IsRequired
                    ? "Ahora, quien tenga un correo de sus dominios entra a las aplicaciones de la empresa sólo con ese proveedor."
                    : "Ahora, quien tenga un correo de sus dominios puede entrar a las aplicaciones de la empresa con ese proveedor o de la forma normal."));
        }, ct);
    }

    /// <summary>Also while AuthCenter does not offer it, so that it does not come back on by itself.</summary>
    public Task<OperationResult<OrganizationSignOnDto>> DeactivateAsync(OrganizationAccess access, CancellationToken ct = default) =>
        ChangeAsync(access, async eventId =>
        {
            if (await FindAsync(access, ct) is not { IsActive: true } signOn)
                return OperationResult<Notice?>.Success(null);
            (signOn.IsActive, signOn.UpdatedAt) = (false, clock.UtcNow);
            Audit(eventId, "ORGANIZATION_SIGN_ON_DEACTIVATED", access, new { });
            await db.SaveChangesAsync(ct);
            return Made(new Notice("Se desactivó el inicio de sesión de la empresa",
                "desactivó el inicio de sesión con el proveedor de identidad de la empresa",
                "Sus personas vuelven a entrar a las aplicaciones de la forma normal."));
        }, ct);

    /// <summary>The options, and who enters each application without an invitation. False, with nothing to save, if one of them is not of the organization.</summary>
    private async Task<bool> ApplyAsync(OrganizationAccess access, OrganizationSignOn signOn, SignOnOptionsRequest request, CancellationToken ct)
    {
        var applications = await ApplicationsOf(access.OrganizationId).Include(application => application.RegistrationSettings).ToListAsync(ct);
        var admitting = request.AdmittingApplicationIds.ToHashSet();
        if (!admitting.IsSubsetOf(applications.Select(application => application.Id)))
            return false;

        var now = clock.UtcNow;
        (signOn.IsRequired, signOn.CountsAsSecondFactor, signOn.UpdatedAt) = (request.IsRequired, request.CountsAsSecondFactor, now);
        foreach (var application in applications.Where(application => application.RegistrationSettings!.AdmitsOrganizationPeople != admitting.Contains(application.Id)))
        {
            application.RegistrationSettings!.AdmitsOrganizationPeople = admitting.Contains(application.Id);
            // The application too, which takes it to its next version: its own page shows this.
            application.RegistrationSettings.UpdatedAt = application.UpdatedAt = now;
        }
        return true;
    }

    // --- Changes -------------------------------------------------------------------------------

    /// <param name="Done">What whoever made the change did: it goes after their address and before the name of the organization.</param>
    private sealed record Notice(string Subject, string Done, string Effect);

    /// <param name="change">Records its event with the id that it gets. Without a notice, there is nobody to tell.</param>
    private async Task<OperationResult<OrganizationSignOnDto>> ChangeAsync(OrganizationAccess access, Func<Guid, Task<OperationResult<Notice?>>> change, CancellationToken ct)
    {
        var eventId = Guid.NewGuid();
        var isRepeated = false;
        Notice? notice = null;
        var result = await changes.RunAsync(access, async () =>
        {
            // Made by the attempt before, of whose commit only the answer was lost: it is no conflict with itself, and has to be told.
            if (isRepeated && await IsMadeAsync(eventId, ct))
                return OperationResult<OrganizationSignOnDto>.Success(await ReadAsync(access.OrganizationId, ct));

            (isRepeated, notice) = (true, null);
            var made = await change(eventId);
            if (!made.IsSuccess)
                return Failure(made.ErrorCode, made.Message);
            notice = made.Data;
            return OperationResult<OrganizationSignOnDto>.Success(await ReadAsync(access.OrganizationId, ct));
        }, ct);
        if (result.IsSuccess && notice is not null)
            await NotifyAsync(access, notice);
        return result;
    }

    /// <summary>It is already made: neither a failed email nor a caller that left undoes it, or leaves the others without theirs.</summary>
    private async Task NotifyAsync(OrganizationAccess access, Notice notice)
    {
        try
        {
            var organization = await db.Organizations.AsNoTracking().Where(item => item.Id == access.OrganizationId).Select(item => item.Name).SingleAsync(CancellationToken.None);
            var actor = await db.Users.AsNoTracking().Where(user => user.Id == access.UserId).Select(user => user.Email).SingleAsync(CancellationToken.None);
            var administrators = await OrganizationMemberships.ActiveAdministrators(db).AsNoTracking()
                .Where(member => member.OrganizationId == access.OrganizationId && member.User.Email != null)
                .Select(member => new { member.User.Email, member.User.FullName })
                .ToListAsync(CancellationToken.None);
            var detail = $"{actor} {notice.Done} «{organization}». {notice.Effect} Si no esperabas este cambio, revísalo en «Inicio de sesión».";
            foreach (var administrator in administrators)
                await SendAsync(administrator.Email!, administrator.FullName, detail);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The administrators of organization {OrganizationId} were not told of a change in how it signs in.", access.OrganizationId);
        }

        async Task SendAsync(string address, string name, string detail)
        {
            try
            {
                await email.SendNotificationAsync(address, name, notice.Subject, detail, $"{oidc.Value.NormalizedPublicOrigin}/empresas/{access.OrganizationId}/inicio-de-sesion", "Abrir Inicio de sesión",
                    EmailLanguage.Spanish, CancellationToken.None);
            }
            catch (Exception exception)
            {
                // A message that could not be saved would be tried again with each of the next ones.
                db.ChangeTracker.Clear();
                logger.LogError(exception, "Could not queue an email about how organization {OrganizationId} signs in.", access.OrganizationId);
            }
        }
    }

    private Task<bool> IsMadeAsync(Guid eventId, CancellationToken ct) => db.AuditLogs.AnyAsync(audit => audit.Id == eventId, ct);

    private void Audit(Guid eventId, string action, OrganizationAccess access, object metadata) =>
        db.AddAudit(action, access.OrganizationId, access.UserId, nameof(OrganizationSignOn), access.OrganizationId, metadata, clock.UtcNow, id: eventId);

    private static OperationResult<Notice?> Made(Notice notice) => OperationResult<Notice?>.Success(notice);
    private static OperationResult<Notice?> Conflict() => OperationResult<Notice?>.Failure(VersionedUpdates.ConflictCode, "How the organization signs in changed after it was loaded.");
    private static OperationResult<Notice?> Refused(string message) => OperationResult<Notice?>.Failure("INVALID_SIGN_ON_CONNECTION", message);
    private static OperationResult<Notice?> ApplicationNotFound() => OperationResult<Notice?>.Failure("APPLICATION_NOT_FOUND", "Application not found in this organization.");
    private static OperationResult<T> NotConfigured<T>(string message) => OperationResult<T>.Failure("SIGN_ON_NOT_CONFIGURED", message);
    private static OperationResult<T> NotAvailable<T>() => OperationResult<T>.Failure("SIGN_ON_NOT_AVAILABLE", "AuthCenter does not offer organizations to sign in with their own identity provider at the moment.");
    private static OperationResult<OrganizationSignOnDto> Failure(string code, string message) => OperationResult<OrganizationSignOnDto>.Failure(code, message);

    // --- Data ----------------------------------------------------------------------------------

    private Task<OrganizationSignOn?> FindAsync(OrganizationAccess access, CancellationToken ct) =>
        db.OrganizationSignOns.SingleOrDefaultAsync(signOn => signOn.OrganizationId == access.OrganizationId, ct);

    private IQueryable<OrganizationSignOnConnection> ConnectionsOf(Guid organizationId) =>
        db.OrganizationSignOnConnections.Where(connection => connection.OrganizationId == organizationId);

    private IQueryable<ApplicationSystem> ApplicationsOf(Guid organizationId) =>
        db.ApplicationSystems.Where(application => application.OrganizationId == organizationId);

    private bool IsSamlAvailable => saml.IsConfigured &&
        federation.GetServiceProviderInfo() is { SamlEntityId: not null, SamlAssertionConsumerServiceUrl: not null };

    private async Task<OrganizationSignOnDto> ReadAsync(Guid organizationId, CancellationToken ct)
    {
        if (!_settings.SignOnEnabled)
            return new OrganizationSignOnDto();
        var signOn = await db.OrganizationSignOns.AsNoTracking().SingleOrDefaultAsync(item => item.OrganizationId == organizationId, ct);
        var connections = await ConnectionsOf(organizationId).AsNoTracking().ToListAsync(ct);
        var serviceProvider = IsSamlAvailable ? federation.GetServiceProviderInfo() : null;
        return new OrganizationSignOnDto
        {
            IsAvailable = true,
            SamlAvailable = serviceProvider is not null,
            IsActive = signOn?.IsActive ?? false,
            IsRequired = signOn?.IsRequired ?? false,
            CountsAsSecondFactor = signOn?.CountsAsSecondFactor ?? false,
            Version = signOn?.Version ?? 0,
            VerifiedDomains = (await OrganizationDomains.VerifiedAsync(db, organizationId, ct)).Order(StringComparer.Ordinal).ToList(),
            Live = ToDto(connections.Find(item => item.IsLive)),
            Draft = ToDto(connections.Find(item => !item.IsLive)),
            CallbackUrl = federation.OrganizationOidcCallbackUrl(organizationId),
            SamlEntityId = serviceProvider?.SamlEntityId,
            SamlAcsUrl = serviceProvider?.SamlAssertionConsumerServiceUrl,
            Applications = await ApplicationsOf(organizationId).AsNoTracking()
                .OrderBy(application => application.Name).ThenBy(application => application.Id)
                .Select(application => new SignOnApplicationDto
                {
                    Id = application.Id,
                    Name = application.Name,
                    AdmitsOrganizationPeople = application.RegistrationSettings!.AdmitsOrganizationPeople
                })
                .ToListAsync(ct)
        };
    }

    private static SignOnConnectionDto? ToDto(OrganizationSignOnConnection? connection)
    {
        if (connection is null)
            return null;
        SamlUpstream.TryCertificate(connection.SamlSigningCertificatePem, out var parsed);
        using var certificate = parsed;
        return new SignOnConnectionDto
        {
            Protocol = connection.Protocol.ToString(),
            Issuer = connection.Issuer,
            ClientId = connection.ClientId,
            HasClientSecret = connection.ProtectedClientSecret is not null,
            SamlSingleSignOnUrl = connection.SamlSingleSignOnUrl,
            CertificateExpiresAt = certificate?.NotAfter.ToUniversalTime(),
            TestedAt = connection.TestedAt,
            TestedEmail = connection.TestedEmail
        };
    }
}
