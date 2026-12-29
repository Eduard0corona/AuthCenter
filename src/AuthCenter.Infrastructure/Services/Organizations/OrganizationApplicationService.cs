using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.OAuth;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationApplicationService(
    AuthCenterDbContext db,
    OrganizationChanges changes,
    IRefreshTokenService refreshTokens,
    IMemoryCache cache,
    IEmailService email,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options,
    IOptions<OidcSettings> oidc,
    ILogger<OrganizationApplicationService> logger) : IOrganizationApplicationService
{
    private const string CodeCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string Web = "Web";
    private const string Browser = "Browser";

    private static readonly (string Code, string Message) NotFound = ("APPLICATION_NOT_FOUND", "Application not found in this organization.");

    private readonly OrganizationSettings _settings = options.Value;

    public async Task<OrganizationApplicationListDto> GetAsync(OrganizationAccess access, CancellationToken ct = default)
    {
        var people = ExternalApplications.People(db);
        var applications = await ClientsOf(access).AsNoTracking()
            .OrderBy(client => client.ApplicationSystem.Name).ThenBy(client => client.ApplicationSystemId)
            .Select(client => new { client.ApplicationSystem, client.ClientType, People = people.Count(item => item.ApplicationSystemId == client.ApplicationSystemId) })
            .ToListAsync(ct);
        return new OrganizationApplicationListDto
        {
            Applications = applications.Select(item => new OrganizationApplicationSummaryDto
            {
                Id = item.ApplicationSystem.Id,
                Name = item.ApplicationSystem.Name,
                Type = TypeName(item.ClientType),
                IsActive = item.ApplicationSystem.IsActive,
                InTesting = ExternalApplications.IsInTesting(item.ApplicationSystem),
                People = item.People
            }).ToList(),
            MaxPeopleInTesting = _settings.MaxPeopleInTesting,
            CanCreate = access.Role == OrganizationMemberRole.Administrator
                && await db.Organizations.AnyAsync(organization => organization.Id == access.OrganizationId && organization.Status == OrganizationStatus.Active, ct)
                && !await IsLimitReachedAsync(access, ct)
        };
    }

    public async Task<OrganizationApplicationDto?> GetByIdAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default) =>
        await FindAsync(ClientsOf(access).AsNoTracking(), applicationId, ct) is { } client ? await ToDtoAsync(client, ct) : null;

    public async Task<OperationResult<CreatedOrganizationApplicationDto>> CreateAsync(
        OrganizationAccess access, CreateOrganizationApplicationRequest request, CancellationToken ct = default)
    {
        try
        {
            return await changes.RunAsync(access, async () =>
            {
                if (await IsLimitReachedAsync(access, ct))
                    return LimitReached<CreatedOrganizationApplicationDto>();

                var type = request.Type == Web ? OAuthClientType.Confidential : OAuthClientType.Public;
                var (secret, hash) = type == OAuthClientType.Confidential ? OAuthClientService.CreateSecret() : (null, null);
                var client = NewApplication(access.OrganizationId, request.Name.Trim(), type, ExternalApplications.Propose(type, new Uri(request.Url)), hash);
                db.OAuthClients.Add(client);
                Audit("ORGANIZATION_APPLICATION_CREATED", access, client, new { client.ApplicationSystem.Name, type = TypeName(type), client.ClientId });
                await db.SaveChangesAsync(ct);
                return OperationResult<CreatedOrganizationApplicationDto>.Success(new() { Application = await ToDtoAsync(client, ct), ClientSecret = secret });
            }, ct);
        }
        finally
        {
            // Whatever the outcome, here and below: a commit that failed to answer may have been made.
            cache.Remove(OAuthClientService.CorsOriginsCacheKey);
        }
    }

    public Task<OperationResult<OrganizationApplicationDto>> UpdateAsync(
        OrganizationAccess access, Guid applicationId, UpdateOrganizationApplicationRequest request, CancellationToken ct = default) =>
        ChangeApplicationAsync(access, applicationId, async client =>
        {
            var application = client.ApplicationSystem;
            if (!application.TryAdvance(request.Version))
                return OperationResult<OrganizationApplicationDto>.Failure(VersionedUpdates.ConflictCode, "The application changed after it was loaded.");

            var name = request.Name.Trim();
            var settings = application.RegistrationSettings!;
            Audit("ORGANIZATION_APPLICATION_UPDATED", access, client, new
            {
                from = new { application.Name, entry = settings.RegistrationMode.ToString() },
                to = new { name, entry = request.Entry }
            });
            Rename(client, name);
            application.UpdatedAt = clock.UtcNow;
            settings.RegistrationMode = Enum.Parse<ApplicationRegistrationMode>(request.Entry);
            settings.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));
        }, ct);

    public Task<OperationResult<OrganizationApplicationDto>> UpdateAccessAsync(
        OrganizationAccess access, Guid applicationId, UpdateApplicationAccessRequest request, CancellationToken ct = default) =>
        ChangeApplicationAsync(access, applicationId, async client =>
        {
            var application = client.ApplicationSystem;
            if (!application.TryAdvance(request.Version))
                return OperationResult<OrganizationApplicationDto>.Failure(VersionedUpdates.ConflictCode, "The application changed after it was loaded.");

            var settings = application.RegistrationSettings!;
            // No foreign key keeps it: whoever deletes a role waits for the same lock and looks for it here.
            var roles = await db.Roles.AsNoTracking()
                .Where(role => (role.Id == request.DefaultRoleId || role.Id == settings.DefaultRoleId) && role.ApplicationSystemId == applicationId && role.IsActive && !role.IsSystemRole)
                .ToDictionaryAsync(role => role.Id, role => role.DisplayName, ct);
            if (request.DefaultRoleId is { } roleId && !roles.ContainsKey(roleId))
                return OperationResult<OrganizationApplicationDto>.Failure("ROLE_NOT_FOUND", "Role not found in this application.");

            var before = Recorded();
            settings.RegistrationMode = Enum.Parse<ApplicationRegistrationMode>(request.Entry);
            settings.AllowPasswordLogin = request.AllowPassword;
            settings.AllowMagicLink = request.AllowEmailLink;
            settings.RequireMfa = request.RequireMfa;
            settings.AllowedEmailDomains = request.EmailDomains.Count == 0 ? null : EmailDomains.Join(request.EmailDomains);
            settings.DefaultRoleId = request.DefaultRoleId;
            settings.UpdatedAt = application.UpdatedAt = clock.UtcNow;
            Audit("ORGANIZATION_APPLICATION_ACCESS_CHANGED", access, client, new { from = before, to = Recorded() });
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));

            object Recorded()
            {
                var now = AccessOf(settings);
                // The role by its name: it may be deleted once it is no longer this one.
                return new { now.Entry, now.AllowPassword, now.AllowEmailLink, now.RequireMfa, now.EmailDomains, DefaultRole = now.DefaultRoleId is { } id ? roles.GetValueOrDefault(id) : null };
            }
        }, ct);

    public Task<OperationResult<OrganizationApplicationDto>> UpdateAppearanceAsync(
        OrganizationAccess access, Guid applicationId, UpdateApplicationAppearanceRequest request, CancellationToken ct = default) =>
        ChangeApplicationAsync(access, applicationId, async client =>
        {
            var application = client.ApplicationSystem;
            if (!application.TryAdvance(request.Version))
                return OperationResult<OrganizationApplicationDto>.Failure(VersionedUpdates.ConflictCode, "The application changed after it was loaded.");

            var branding = application.BrandingSettings!;
            var (logo, support, privacy, terms) = (Address(request.LogoUrl), Address(request.SupportUrl), Address(request.PrivacyUrl), Address(request.TermsUrl));
            if (!ExternalApplications.IsInTesting(application))
            {
                // As in the connection: only those that each field did not have.
                var added = new[] { (logo, branding.LogoUrl), (support, branding.SupportUrl), (privacy, branding.PrivacyUrl), (terms, branding.TermsUrl) }
                    .Where(field => field.Item1 != field.Item2).Select(field => field.Item1).OfType<string>();
                if (ProductionRules.Problems(added, await OrganizationDomains.VerifiedAsync(db, access.OrganizationId, ct)) is { Count: > 0 } problems)
                    return AddressesRefused("ADDRESS_NOT_IN_VERIFIED_DOMAIN", "The application is in production, which does not admit some of the new addresses.", problems);
            }

            var before = AppearanceOf(application);
            Rename(client, request.Name.Trim());
            branding.PrimaryColor = request.PrimaryColor.ToUpperInvariant();
            branding.BackgroundColor = request.BackgroundColor.ToUpperInvariant();
            (branding.LogoUrl, branding.SupportUrl, branding.PrivacyUrl, branding.TermsUrl) = (logo, support, privacy, terms);
            branding.UpdatedAt = application.UpdatedAt = clock.UtcNow;
            Audit("ORGANIZATION_APPLICATION_APPEARANCE_CHANGED", access, client, new { from = before, to = AppearanceOf(application) });
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));

            static string? Address(string? value) => string.IsNullOrWhiteSpace(value) ? null : WebAddresses.WithAsciiHost(value);
        }, ct);

    public Task<OperationResult<OrganizationApplicationDto>> UpdateConnectionAsync(
        OrganizationAccess access, Guid applicationId, UpdateApplicationConnectionRequest request, CancellationToken ct = default) =>
        ChangeApplicationAsync(access, applicationId, async client =>
        {
            if (!client.TryAdvance(request.Version))
                return OperationResult<OrganizationApplicationDto>.Failure(VersionedUpdates.ConflictCode, "The connection changed after it was loaded.");

            // They are compared, character by character, with what browsers send.
            var redirectUris = request.RedirectUris.Select(WebAddresses.WithAsciiHost).ToList();
            var postLogoutRedirectUris = request.PostLogoutRedirectUris.Select(WebAddresses.WithAsciiHost).ToList();
            var allowedOrigins = OAuthClientService.NormalizeOrigins(request.AllowedOrigins.Select(WebAddresses.WithAsciiHost));
            var backchannelLogoutUri = string.IsNullOrWhiteSpace(request.BackchannelLogoutUri) ? null : WebAddresses.WithAsciiHost(request.BackchannelLogoutUri);
            if (!ExternalApplications.IsInTesting(client.ApplicationSystem))
            {
                // Only what each list did not have: a domain that was lost cuts nothing that already works.
                // An address of another list is new here, where it is allowed something else.
                var added = redirectUris.Except(Values(client.RedirectUrisJson))
                    .Concat(postLogoutRedirectUris.Except(Values(client.PostLogoutRedirectUrisJson)))
                    .Concat(allowedOrigins.Except(Values(client.AllowedCorsOriginsJson)));
                if (backchannelLogoutUri is not null && backchannelLogoutUri != client.BackchannelLogoutUri)
                    added = added.Append(backchannelLogoutUri);
                if (ProductionRules.Problems(added, await OrganizationDomains.VerifiedAsync(db, access.OrganizationId, ct)) is { Count: > 0 } problems)
                    return AddressesRefused("ADDRESS_NOT_IN_VERIFIED_DOMAIN", "The application is in production, which does not admit some of the new addresses.", problems);
            }
            client.RedirectUrisJson = JsonSerializer.Serialize(redirectUris);
            client.PostLogoutRedirectUrisJson = JsonSerializer.Serialize(postLogoutRedirectUris);
            client.AllowedCorsOriginsJson = JsonSerializer.Serialize(allowedOrigins);
            client.BackchannelLogoutUri = backchannelLogoutUri;
            client.UpdatedAt = clock.UtcNow;
            Audit("ORGANIZATION_APPLICATION_CONNECTION_CHANGED", access, client, new
            {
                redirectUris = Values(client.RedirectUrisJson),
                postLogoutRedirectUris = Values(client.PostLogoutRedirectUrisJson),
                allowedOrigins = Values(client.AllowedCorsOriginsJson),
                client.BackchannelLogoutUri
            });
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));
        }, ct);

    public Task<OperationResult<RotateClientSecretResponse>> RotateSecretAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default) =>
        ChangeApplicationAsync(access, applicationId, async client =>
        {
            if (client.ClientType != OAuthClientType.Confidential)
                return OperationResult<RotateClientSecretResponse>.Failure("APPLICATION_WITHOUT_SECRET", "An application in the browser has no secret.");

            var (secret, hash) = OAuthClientService.CreateSecret();
            client.HashedClientSecret = hash;
            client.UpdatedAt = clock.UtcNow;
            Audit("ORGANIZATION_APPLICATION_SECRET_ROTATED", access, client, new { client.ClientId });
            await db.SaveChangesAsync(ct);
            return OperationResult<RotateClientSecretResponse>.Success(new RotateClientSecretResponse { ClientSecret = secret });
        }, ct);

    public Task<OperationResult<OrganizationApplicationDto>> SetActiveAsync(OrganizationAccess access, Guid applicationId, bool active, CancellationToken ct = default) =>
        ChangeApplicationAsync(access, applicationId, async client =>
        {
            var application = client.ApplicationSystem;
            if (application.IsActive != active)
            {
                if (active && await IsLimitReachedAsync(access, ct))
                    return LimitReached<OrganizationApplicationDto>();

                application.IsActive = active;
                application.UpdatedAt = clock.UtcNow;
                Audit(active ? "ORGANIZATION_APPLICATION_ACTIVATED" : "ORGANIZATION_APPLICATION_DEACTIVATED", access, client, new { application.Name });
                await db.SaveChangesAsync(ct);
                // Once it is off, so that it gets no new grant behind the ones that end.
                if (!active)
                    await refreshTokens.RevokeApplicationGrantsAsync(application.Id, ct);
            }
            return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));
        }, ct);

    private sealed record Promotion(DateTime At, string OrganizationName, string ApplicationName, IReadOnlyList<string> Domains);

    public async Task<OperationResult<OrganizationApplicationDto>> PromoteAsync(
        OrganizationAccess access, Guid applicationId, PromoteApplicationRequest request, CancellationToken ct = default)
    {
        Promotion? promotion = null;
        var result = await ChangeApplicationAsync(access, applicationId, async client =>
        {
            var application = client.ApplicationSystem;
            if (!ExternalApplications.IsInTesting(application))
            {
                // Already told, unless it was this request that did it and only the answer of its commit was lost.
                if (promotion?.At != application.ProductionAt)
                    promotion = null;
                return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));
            }

            promotion = null;
            if (!application.IsActive)
                return OperationResult<OrganizationApplicationDto>.Failure("APPLICATION_INACTIVE", "The application is off. Activate it first.");
            if (client.Version != request.ConnectionVersion)
                return OperationResult<OrganizationApplicationDto>.Failure(VersionedUpdates.ConflictCode, "The connection changed after it was loaded.");
            var verified = await OrganizationDomains.VerifiedAsync(db, access.OrganizationId, ct);
            if (ProductionRules.Problems(client, application.BrandingSettings, verified) is { Count: > 0 } problems)
                return AddressesRefused("APPLICATION_NOT_READY", "The application has addresses that production does not admit.", problems);

            var domains = ProductionRules.Addresses(client, application.BrandingSettings)
                .Select(address => ProductionRules.DomainOf(address, verified)!).Distinct().ToList();
            var organization = await db.Organizations.Where(item => item.Id == access.OrganizationId).Select(item => item.Name).SingleAsync(ct);
            promotion = new Promotion(clock.UtcNow, organization, application.Name, domains);
            application.ProductionAt = promotion.At;
            application.UpdatedAt = promotion.At;
            Audit("ORGANIZATION_APPLICATION_PROMOTED", access, client, new { application.Name, domains });
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));
        }, ct);
        if (result.IsSuccess && promotion is not null)
            await NotifyAdministratorAsync(access.OrganizationId, applicationId, promotion);
        return result;
    }

    /// <summary>The application is already in production: neither a failed email nor a caller that left undoes it or hides it.</summary>
    private async Task NotifyAdministratorAsync(Guid organizationId, Guid applicationId, Promotion promotion)
    {
        // There may be none while self-service is off.
        if (string.IsNullOrWhiteSpace(_settings.AdministratorEmail))
            return;
        try
        {
            await email.SendNotificationAsync(
                _settings.AdministratorEmail,
                "administrador de AuthCenter",
                $"{promotion.ApplicationName} pasó a producción",
                $"La empresa «{promotion.OrganizationName}» pasó a producción su aplicación «{promotion.ApplicationName}». " +
                    $"{(promotion.Domains.Count == 1 ? "Dominio comprobado" : "Dominios comprobados")}: {string.Join(", ", promotion.Domains)}.",
                $"{oidc.Value.NormalizedPublicOrigin}/admin-v2/organizations/{organizationId}",
                "Ver la empresa",
                EmailLanguage.Spanish,
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            // A message that could not be saved would be tried again with whatever is saved next.
            db.ChangeTracker.Clear();
            logger.LogError(exception, "Could not queue the email about application {ApplicationId}, which went to production.", applicationId);
        }
    }

    // --- Changes -------------------------------------------------------------------------------

    private async Task<OperationResult<T>> ChangeApplicationAsync<T>(
        OrganizationAccess access, Guid applicationId, Func<OAuthClient, Task<OperationResult<T>>> change, CancellationToken ct)
    {
        string? code = null;
        try
        {
            return await changes.RunAsync(access, async () =>
            {
                if (await FindAsync(ClientsOf(access), applicationId, ct) is not { } client)
                    return OperationResult<T>.Failure(NotFound.Code, NotFound.Message);
                code = client.ApplicationSystem.Code;
                return await change(client);
            }, ct);
        }
        finally
        {
            if (code is not null)
            {
                cache.Remove($"app_settings:{code}");
                cache.Remove(OAuthClientService.CorsOriginsCacheKey);
            }
        }
    }

    /// <summary>In its record and in the names that signing in and consenting show.</summary>
    private static void Rename(OAuthClient client, string name) =>
        client.ApplicationSystem.Name = client.ApplicationSystem.BrandingSettings!.DisplayName = client.DisplayName = name;

    private void Audit(string action, OrganizationAccess access, OAuthClient client, object metadata) =>
        db.AddAudit(action, access.OrganizationId, access.UserId, nameof(ApplicationSystem), client.ApplicationSystemId, metadata, clock.UtcNow, client.ApplicationSystem.Code);

    // Those that are off do not count: they cannot be deleted, and would fill the limit forever.
    private async Task<bool> IsLimitReachedAsync(OrganizationAccess access, CancellationToken ct) =>
        await db.ApplicationSystems.CountAsync(application => application.OrganizationId == access.OrganizationId && application.IsActive, ct) >= _settings.MaxApplications;

    private OperationResult<T> LimitReached<T>() =>
        OperationResult<T>.Failure("APPLICATION_LIMIT_REACHED", $"An organization can have at most {_settings.MaxApplications} active applications.");

    private static OperationResult<OrganizationApplicationDto> AddressesRefused(string code, string message, IEnumerable<AddressProblem> problems) =>
        OperationResult<OrganizationApplicationDto>.Failure(code, message,
            problems.Select(problem => $"'{problem.Address}' must use HTTPS in a verified domain of the organization.").ToList());

    // --- Data ----------------------------------------------------------------------------------

    /// <summary>The applications of the organization, each through its one client.</summary>
    private IQueryable<OAuthClient> ClientsOf(OrganizationAccess access) =>
        db.OAuthClients.Where(client => client.ApplicationSystem.OrganizationId == access.OrganizationId);

    private static Task<OAuthClient?> FindAsync(IQueryable<OAuthClient> clients, Guid applicationId, CancellationToken ct) => clients
        .Include(client => client.ApplicationSystem).ThenInclude(application => application.RegistrationSettings)
        .Include(client => client.ApplicationSystem).ThenInclude(application => application.BrandingSettings)
        .SingleOrDefaultAsync(client => client.ApplicationSystemId == applicationId, ct);

    private OAuthClient NewApplication(Guid organizationId, string name, OAuthClientType type, ProposedConnection connection, string? hashedSecret)
    {
        var now = clock.UtcNow;
        var application = new ApplicationSystem
        {
            Id = Guid.NewGuid(),
            // Neither says whose it is nor what it is called: both are unique in all of AuthCenter.
            Code = $"X{RandomNumberGenerator.GetString(CodeCharacters, 20)}",
            Name = name,
            OrganizationId = organizationId,
            IsActive = true,
            CreatedAt = now,
            RegistrationSettings = new ApplicationRegistrationSettings
            {
                Id = Guid.NewGuid(),
                RegistrationMode = ApplicationRegistrationMode.InviteOnly,
                RequireEmailConfirmation = true,
                AllowPasswordLogin = true,
                CreatedAt = now
            },
            BrandingSettings = new ApplicationBrandingSettings { Id = Guid.NewGuid(), DisplayName = name, CreatedAt = now }
        };
        return new OAuthClient
        {
            Id = Guid.NewGuid(),
            ApplicationSystemId = application.Id,
            ApplicationSystem = application,
            ClientId = $"app-{RandomNumberGenerator.GetString(CodeCharacters, 24).ToLowerInvariant()}",
            HashedClientSecret = hashedSecret,
            DisplayName = name,
            ClientType = type,
            GrantTypesJson = JsonSerializer.Serialize(ExternalApplications.GrantTypes(type)),
            AllowedScopesJson = JsonSerializer.Serialize(ExternalApplications.Scopes(type)),
            RedirectUrisJson = JsonSerializer.Serialize(connection.RedirectUris),
            PostLogoutRedirectUrisJson = JsonSerializer.Serialize(connection.PostLogoutRedirectUris),
            AllowedCorsOriginsJson = JsonSerializer.Serialize(connection.Origins),
            BackchannelLogoutUri = connection.BackchannelLogoutUri,
            // Whoever leaves only this application keeps their session: the notice is of the person.
            BackchannelLogoutSessionRequired = false,
            // Relative: AuthCenter's own page, in whatever domain it was reached.
            LoginUrl = "/login",
            AccessTokenLifetimeSeconds = 900,
            RequirePkce = true,
            AutoConsent = false,
            IsActive = true,
            CreatedAt = now
        };
    }

    private async Task<OrganizationApplicationDto> ToDtoAsync(OAuthClient client, CancellationToken ct)
    {
        var application = client.ApplicationSystem;
        var problems = ProductionRules.Problems(client, application.BrandingSettings, await OrganizationDomains.VerifiedAsync(db, application.OrganizationId!.Value, ct));
        return new OrganizationApplicationDto
        {
            Id = application.Id,
            Name = application.Name,
            Type = TypeName(client.ClientType),
            IsActive = application.IsActive,
            InTesting = ExternalApplications.IsInTesting(application),
            People = await ExternalApplications.People(db).CountAsync(item => item.ApplicationSystemId == application.Id, ct),
            ClientId = client.ClientId,
            Authority = oidc.Value.NormalizedPublicOrigin,
            Scopes = Values(client.AllowedScopesJson),
            Entry = application.RegistrationSettings!.RegistrationMode.ToString(),
            Access = AccessOf(application.RegistrationSettings),
            Appearance = AppearanceOf(application),
            RedirectUris = Values(client.RedirectUrisJson),
            PostLogoutRedirectUris = Values(client.PostLogoutRedirectUrisJson),
            AllowedOrigins = Values(client.AllowedCorsOriginsJson),
            BackchannelLogoutUri = client.BackchannelLogoutUri,
            MaxPeopleInTesting = _settings.MaxPeopleInTesting,
            CreatedAt = application.CreatedAt,
            ProductionAt = application.ProductionAt,
            ProductionProblems = problems.Select(problem => new ApplicationAddressProblemDto { Address = problem.Address, Reason = problem.Reason }).ToList(),
            Version = application.Version,
            ConnectionVersion = client.Version
        };
    }

    private static ApplicationAccessDto AccessOf(ApplicationRegistrationSettings settings) => new()
    {
        Entry = settings.RegistrationMode.ToString(),
        AllowPassword = settings.AllowPasswordLogin,
        AllowEmailLink = settings.AllowMagicLink,
        RequireMfa = settings.RequireMfa,
        EmailDomains = EmailDomains.Split(settings.AllowedEmailDomains),
        DefaultRoleId = settings.DefaultRoleId
    };

    private static ApplicationAppearanceDto AppearanceOf(ApplicationSystem application)
    {
        var branding = application.BrandingSettings!;
        return new()
        {
            Name = application.Name,
            PrimaryColor = branding.PrimaryColor,
            BackgroundColor = branding.BackgroundColor,
            LogoUrl = branding.LogoUrl,
            SupportUrl = branding.SupportUrl,
            PrivacyUrl = branding.PrivacyUrl,
            TermsUrl = branding.TermsUrl
        };
    }

    private static string TypeName(OAuthClientType type) => type == OAuthClientType.Confidential ? Web : Browser;

    private static List<string> Values(string json) => JsonSerializer.Deserialize<List<string>>(json) ?? [];
}
