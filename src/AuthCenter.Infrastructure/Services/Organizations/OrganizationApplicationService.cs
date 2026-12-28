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
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationApplicationService(
    AuthCenterDbContext db,
    IOrganizationAccessService authorization,
    IRefreshTokenService refreshTokens,
    IMemoryCache cache,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options,
    IOptions<OidcSettings> oidc) : IOrganizationApplicationService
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
            return await ChangeAsync(access, async () =>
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
            application.Name = name;
            application.UpdatedAt = clock.UtcNow;
            settings.RegistrationMode = Enum.Parse<ApplicationRegistrationMode>(request.Entry);
            settings.UpdatedAt = clock.UtcNow;
            // The names that signing in and consenting show.
            application.BrandingSettings!.DisplayName = name;
            client.DisplayName = name;
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationApplicationDto>.Success(await ToDtoAsync(client, ct));
        }, ct);

    public Task<OperationResult<OrganizationApplicationDto>> UpdateConnectionAsync(
        OrganizationAccess access, Guid applicationId, UpdateApplicationConnectionRequest request, CancellationToken ct = default) =>
        ChangeApplicationAsync(access, applicationId, async client =>
        {
            if (!client.TryAdvance(request.Version))
                return OperationResult<OrganizationApplicationDto>.Failure(VersionedUpdates.ConflictCode, "The connection changed after it was loaded.");

            // They are compared, character by character, with what browsers send.
            client.RedirectUrisJson = JsonSerializer.Serialize(request.RedirectUris.Select(WebAddresses.WithAsciiHost));
            client.PostLogoutRedirectUrisJson = JsonSerializer.Serialize(request.PostLogoutRedirectUris.Select(WebAddresses.WithAsciiHost));
            client.AllowedCorsOriginsJson = JsonSerializer.Serialize(OAuthClientService.NormalizeOrigins(request.AllowedOrigins.Select(WebAddresses.WithAsciiHost)));
            client.BackchannelLogoutUri = string.IsNullOrWhiteSpace(request.BackchannelLogoutUri) ? null : WebAddresses.WithAsciiHost(request.BackchannelLogoutUri);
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

    // --- Changes -------------------------------------------------------------------------------

    private async Task<OperationResult<T>> ChangeApplicationAsync<T>(
        OrganizationAccess access, Guid applicationId, Func<OAuthClient, Task<OperationResult<T>>> change, CancellationToken ct)
    {
        string? code = null;
        try
        {
            return await ChangeAsync(access, async () =>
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

    /// <summary>One change of the organization at a time, by who still administers it; saved whole or not at all.</summary>
    private Task<OperationResult<T>> ChangeAsync<T>(OrganizationAccess access, Func<Task<OperationResult<T>>> change, CancellationToken ct) =>
        db.RunRetriableAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await OrganizationLock.AcquireAsync(db, access.OrganizationId, ct);
            var current = await authorization.CheckAsync(access.OrganizationId, access.UserId, OrganizationAccessLevel.Administrator, isChange: true, ct);
            if (!current.IsSuccess)
                return OperationResult<T>.Failure(current.ErrorCode, current.Message);

            var result = await change();
            if (result.IsSuccess && transaction is not null)
                await transaction.CommitAsync(ct);
            return result;
        });

    private void Audit(string action, OrganizationAccess access, OAuthClient client, object metadata) =>
        db.AddAudit(action, access.OrganizationId, access.UserId, nameof(ApplicationSystem), client.ApplicationSystemId, metadata, clock.UtcNow);

    // Those that are off do not count: they cannot be deleted, and would fill the limit forever.
    private async Task<bool> IsLimitReachedAsync(OrganizationAccess access, CancellationToken ct) =>
        await db.ApplicationSystems.CountAsync(application => application.OrganizationId == access.OrganizationId && application.IsActive, ct) >= _settings.MaxApplications;

    private OperationResult<T> LimitReached<T>() =>
        OperationResult<T>.Failure("APPLICATION_LIMIT_REACHED", $"An organization can have at most {_settings.MaxApplications} active applications.");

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
            RedirectUris = Values(client.RedirectUrisJson),
            PostLogoutRedirectUris = Values(client.PostLogoutRedirectUrisJson),
            AllowedOrigins = Values(client.AllowedCorsOriginsJson),
            BackchannelLogoutUri = client.BackchannelLogoutUri,
            MaxPeopleInTesting = _settings.MaxPeopleInTesting,
            CreatedAt = application.CreatedAt,
            Version = application.Version,
            ConnectionVersion = client.Version
        };
    }

    private static string TypeName(OAuthClientType type) => type == OAuthClientType.Confidential ? Web : Browser;

    private static List<string> Values(string json) => JsonSerializer.Deserialize<List<string>>(json) ?? [];
}
