using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An application with one of each thing an application has, and people and groups related to it in
/// different ways, written straight to the database. It belongs to an organization or, to check that
/// a request is valid, to nobody.
/// </summary>
internal sealed class ExternalApplicationScenario
{
    private readonly WebApplicationFactory<Program> _factory;

    public ApplicationSystem Application { get; }

    /// <summary>Has access and <see cref="AssignedRole"/>, owns the application and waits for another role.</summary>
    public ApplicationUser Holder { get; } = Person();
    /// <summary>Has nothing in the application but an old session.</summary>
    public ApplicationUser Newcomer { get; } = Person();
    /// <summary>Waits for the access to be approved.</summary>
    public ApplicationUser Waiting { get; } = Person();
    public ApplicationUser Member { get; } = Person();

    public ApplicationRole AssignedRole { get; }
    public ApplicationRole FreeRole { get; }
    public ApplicationRole ThirdRole { get; }
    public ApplicationRole InactiveRole { get; }
    public Permission GrantedPermission { get; }
    public Permission FreePermission { get; }
    public Permission InactivePermission { get; }
    public UserApplicationAccess HolderAccess { get; }
    public DirectoryGroup LinkedGroup { get; } = Group();
    public DirectoryGroup FreeGroup { get; } = Group();
    public OAuthClient Client { get; }
    public ApiResource Api { get; }
    public ApplicationAccessPolicyVersion Policy { get; }
    public ApplicationAccessPolicyRule PolicyRule { get; }
    public EventHook Hook { get; }
    public EventHookDelivery DeadDelivery { get; }
    public FederationProvider Provider { get; }
    public FederationRoutingRule FirstRoute { get; }
    public FederationRoutingRule SecondRoute { get; }
    public UserProfileAttributeDefinition Attribute { get; }
    public ProfileMapping Mapping { get; }
    public string ProvisioningSecret { get; } = $"acp_{Guid.NewGuid():N}";
    public ProvisioningToken Provisioning { get; }
    public SamlServiceProvider Saml { get; }
    public SeparationOfDutiesRule Duties { get; }
    public AccessRequest Request { get; }
    public AccessReviewCampaign Review { get; }
    public AccessReviewItem ReviewItem { get; }

    private ExternalApplicationScenario(WebApplicationFactory<Program> factory, Guid? organizationId)
    {
        _factory = factory;
        var now = DateTime.UtcNow;
        var unique = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid();
        Application = new ApplicationSystem { Id = id, Code = $"X{unique[..12]}".ToUpperInvariant(), Name = $"App {unique}", IsActive = true, CreatedAt = now, OrganizationId = organizationId };
        AssignedRole = Role("assigned");
        FreeRole = Role("free");
        ThirdRole = Role("third");
        InactiveRole = Role("inactive", active: false);
        GrantedPermission = PermissionOf("GRANTED");
        FreePermission = PermissionOf("FREE");
        InactivePermission = PermissionOf("INACTIVE", active: false);
        HolderAccess = new UserApplicationAccess { Id = Guid.NewGuid(), UserId = Holder.Id, ApplicationSystemId = id, IsActive = true, CreatedAt = now };
        Client = new OAuthClient
        {
            Id = Guid.NewGuid(), ApplicationSystemId = id, ClientId = $"client-{unique}", DisplayName = "Client", ClientType = OAuthClientType.Confidential, HashedClientSecret = "none",
            RedirectUrisJson = "[\"https://app.example.test/callback\"]", AllowedScopesJson = "[\"openid\"]", GrantTypesJson = "[\"authorization_code\"]",
            LoginUrl = "https://app.example.test/login", CreatedAt = now
        };
        Api = new ApiResource { Id = Guid.NewGuid(), ApplicationSystemId = id, Identifier = $"https://api.example.test/{unique}", DisplayName = "Api", CreatedAt = now };
        Api.Scopes.Add(new ApiScope { Id = Guid.NewGuid(), Name = $"a{unique}.read", DisplayName = "Read", CreatedAt = now });
        Policy = new ApplicationAccessPolicyVersion { Id = Guid.NewGuid(), ApplicationSystemId = id, VersionNumber = 1, Status = AccessPolicyVersionStatus.Draft, CreatedAt = now };
        PolicyRule = new ApplicationAccessPolicyRule { Id = Guid.NewGuid(), PolicyVersionId = Policy.Id, ApplicationSystemId = id, Name = "Everyone", Priority = 10, CreatedAt = now };
        Hook = new EventHook { Id = Guid.NewGuid(), ApplicationSystemId = id, Name = $"hook-{unique}", Url = ExternalApplicationGuardTests.HookUrl, ProtectedSecret = "none", EventTypesJson = "[\"USER_CREATED\"]", CreatedAt = now };
        DeadDelivery = new EventHookDelivery { Id = Guid.NewGuid(), EventHookId = Hook.Id, EventId = Guid.NewGuid(), EventType = "USER_CREATED", PayloadJson = "{}", CreatedAt = now, NextAttemptAt = now, DeadLetteredAt = now };
        Provider = new FederationProvider
        {
            Id = Guid.NewGuid(), ApplicationSystemId = id, Name = $"idp-{unique}", Protocol = FederationProtocol.Oidc, Issuer = "https://login.example.test", ClientId = "client",
            OidcCallbackUrl = "https://authcenter.example.test/callback", CreatedAt = now
        };
        FirstRoute = Route(1);
        SecondRoute = Route(2);
        Attribute = new UserProfileAttributeDefinition { Id = Guid.NewGuid(), Key = $"k{unique[..12]}", DisplayName = "Attribute", DataType = ProfileAttributeDataType.String, CreatedAt = now };
        Mapping = new ProfileMapping { Id = Guid.NewGuid(), ApplicationSystemId = id, SourcePath = "title", TargetAttributeDefinitionId = Attribute.Id, CreatedAt = now };
        Provisioning = new ProvisioningToken
        {
            Id = Guid.NewGuid(), ApplicationSystemId = id, Name = "Provisioning", TokenHash = Hash(ProvisioningSecret),
            ScopesJson = "[\"scim.users.read\",\"scim.users.write\",\"scim.groups.read\",\"scim.groups.write\"]", CreatedAt = now, ExpiresAt = now.AddDays(1)
        };
        Saml = new SamlServiceProvider { Id = Guid.NewGuid(), ApplicationSystemId = id, Name = $"saml-{unique}", EntityId = $"https://sp.example.test/{unique}", AssertionConsumerServiceUrlsJson = "[\"https://sp.example.test/acs\"]", NameIdSalt = unique, CreatedAt = now };
        Duties = new SeparationOfDutiesRule { Id = Guid.NewGuid(), Name = $"duties-{unique}", FirstRoleId = FreeRole.Id, SecondRoleId = ThirdRole.Id, CreatedAt = now };
        Request = new AccessRequest { Id = Guid.NewGuid(), UserId = Waiting.Id, ApplicationSystemId = id, Source = AccessRequestSource.Administrator, Status = AccessRequestStatus.Pending, CreatedAt = now };
        Review = new AccessReviewCampaign { Id = Guid.NewGuid(), Name = "Review", ApplicationSystemId = id, Status = AccessReviewStatus.Active, CreatedAt = now, DueAt = now.AddDays(7) };
        ReviewItem = new AccessReviewItem { Id = Guid.NewGuid(), CampaignId = Review.Id, UserId = Holder.Id, HasDirectAccess = true };

        ApplicationRole Role(string name, bool active = true) => new()
        {
            Id = Guid.NewGuid(), Name = $"{name}-{unique}", NormalizedName = $"{name}-{unique}".ToUpperInvariant(), DisplayName = name, ApplicationSystemId = id, IsActive = active,
            ConcurrencyStamp = unique, CreatedAt = now
        };
        Permission PermissionOf(string code, bool active = true) => new() { Id = Guid.NewGuid(), ApplicationSystemId = id, Code = $"{code}_{unique}".ToUpperInvariant(), Name = code, IsActive = active, CreatedAt = now };
        FederationRoutingRule Route(int priority) => new() { Id = Guid.NewGuid(), FederationProviderId = Provider.Id, Priority = priority, EmailDomain = $"d{priority}.example.test", CreatedAt = now };
    }

    /// <param name="arrange">Changes the scenario before it is saved.</param>
    public static async Task<ExternalApplicationScenario> CreateAsync(WebApplicationFactory<Program> factory, bool external = true, Action<ExternalApplicationScenario>? arrange = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var now = DateTime.UtcNow;
        Organization? organization = null;
        if (external)
        {
            organization = new Organization { Id = Guid.NewGuid(), Name = $"Acme {Guid.NewGuid():N}", Status = OrganizationStatus.Active, CreatedAt = now, AcceptedTermsVersion = "2026-12", AcceptedTermsAt = now };
            db.Organizations.Add(organization);
        }
        var scenario = new ExternalApplicationScenario(factory, organization?.Id);
        if (organization is not null)
            organization.CreatedByUserId = scenario.Holder.Id;
        arrange?.Invoke(scenario);
        db.AddRange(
            scenario.Application, scenario.Holder, scenario.Newcomer, scenario.Waiting, scenario.Member, scenario.AssignedRole, scenario.FreeRole, scenario.ThirdRole, scenario.InactiveRole,
            scenario.GrantedPermission, scenario.FreePermission, scenario.InactivePermission, scenario.HolderAccess, scenario.LinkedGroup, scenario.FreeGroup, scenario.Client, scenario.Api,
            scenario.Policy, scenario.PolicyRule, scenario.Hook, scenario.DeadDelivery, scenario.Provider, scenario.FirstRoute, scenario.SecondRoute, scenario.Attribute, scenario.Mapping, scenario.Provisioning,
            scenario.Saml, scenario.Duties, scenario.Request, scenario.Review, scenario.ReviewItem);
        var applicationId = scenario.Application.Id;
        db.AddRange(
            new ApplicationRegistrationSettings { Id = Guid.NewGuid(), ApplicationSystemId = applicationId, AllowPasswordLogin = true, CreatedAt = now },
            new ApplicationBrandingSettings { Id = Guid.NewGuid(), ApplicationSystemId = applicationId, DisplayName = "Brand", CreatedAt = now },
            new ApplicationGovernance { ApplicationSystemId = applicationId, AccessRequestsEnabled = true, CreatedAt = now },
            new ApplicationOwner { Id = Guid.NewGuid(), ApplicationSystemId = applicationId, UserId = scenario.Holder.Id, CreatedAt = now },
            new AccessRequest { Id = Guid.NewGuid(), UserId = scenario.Holder.Id, ApplicationSystemId = applicationId, RequestedRoleId = scenario.FreeRole.Id, Status = AccessRequestStatus.Pending, CreatedAt = now },
            new UserApplicationAccess { Id = Guid.NewGuid(), UserId = scenario.Waiting.Id, ApplicationSystemId = applicationId, IsActive = false, CreatedAt = now },
            new RolePermission { RoleId = scenario.AssignedRole.Id, PermissionId = scenario.GrantedPermission.Id },
            new RolePermission { RoleId = scenario.InactiveRole.Id, PermissionId = scenario.InactivePermission.Id },
            new IdentityUserRole<Guid> { UserId = scenario.Holder.Id, RoleId = scenario.AssignedRole.Id },
            new IdentityUserRole<Guid> { UserId = scenario.Holder.Id, RoleId = scenario.InactiveRole.Id },
            new GroupApplicationAssignment { GroupId = scenario.LinkedGroup.Id, ApplicationSystemId = applicationId, CreatedAt = now },
            new GroupRoleAssignment { GroupId = scenario.LinkedGroup.Id, RoleId = scenario.AssignedRole.Id, CreatedAt = now },
            new UserGroupMembership { GroupId = scenario.LinkedGroup.Id, UserId = scenario.Member.Id, CreatedAt = now },
            new UserGroupMembership { GroupId = scenario.FreeGroup.Id, UserId = scenario.Member.Id, CreatedAt = now },
            new ScimResourceLink { Id = Guid.NewGuid(), ApplicationSystemId = applicationId, ResourceType = "User", ResourceId = scenario.Holder.Id, ExternalId = "holder", CreatedAt = now, UpdatedAt = now });
        foreach (var person in new[] { scenario.Holder, scenario.Newcomer, scenario.Waiting, scenario.Member })
            db.RefreshTokens.Add(new RefreshToken { Id = Guid.NewGuid(), UserId = person.Id, ApplicationCode = scenario.Application.Code, TokenHash = Guid.NewGuid().ToString("N"), CreatedAt = now, ExpiresAt = now.AddDays(1) });
        await db.SaveChangesAsync();
        return scenario;
    }

    public async Task<T> InDatabaseAsync<T>(Func<AuthCenterDbContext, Task<T>> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());
    }

    /// <summary>
    /// The application as it is stored, table by table, with everything in it and the sessions people
    /// have in it; and how many people, audit events and queued messages there are, because a refused
    /// request writes nothing at all.
    /// </summary>
    public Task<Dictionary<string, string>> SnapshotAsync() => InDatabaseAsync(async db =>
    {
        var id = Application.Id;
        var roles = db.Roles.Where(role => role.ApplicationSystemId == id).Select(role => role.Id);
        var snapshot = new Dictionary<string, string>();
        await AddAsync("application", db.ApplicationSystems.Where(item => item.Id == id));
        await AddAsync("registration", db.ApplicationRegistrationSettings.Where(item => item.ApplicationSystemId == id));
        await AddAsync("branding", db.ApplicationBrandingSettings.Where(item => item.ApplicationSystemId == id));
        await AddAsync("roles", db.Roles.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("permissions", db.Permissions.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("role permissions", db.RolePermissions.Where(item => roles.Contains(item.RoleId)).OrderBy(item => item.RoleId).ThenBy(item => item.PermissionId));
        await AddAsync("clients", db.OAuthClients.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("accesses", db.UserApplicationAccesses.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("user roles", db.UserRoles.Where(item => roles.Contains(item.RoleId)).OrderBy(item => item.UserId).ThenBy(item => item.RoleId));
        await AddAsync("group accesses", db.GroupApplicationAssignments.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.GroupId));
        await AddAsync("group roles", db.GroupRoleAssignments.Where(item => roles.Contains(item.RoleId)).OrderBy(item => item.GroupId).ThenBy(item => item.RoleId));
        await AddAsync("tokens", db.RefreshTokens.Where(item => item.ApplicationCode == Application.Code).OrderBy(item => item.Id));
        await AddAsync("apis", db.ApiResources.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("api scopes", db.ApiScopes.Where(item => item.ApiResource.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("policies", db.ApplicationAccessPolicyVersions.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("policy rules", db.ApplicationAccessPolicyRules.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("event hooks", db.EventHooks.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("event deliveries", db.EventHookDeliveries.Where(item => item.EventHook.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("identity providers", db.FederationProviders.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("routing rules", db.FederationRoutingRules.Where(item => item.FederationProvider.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("profile mappings", db.ProfileMappings.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("provisioning tokens", db.ProvisioningTokens.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("scim links", db.ScimResourceLinks.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("saml", db.SamlServiceProviders.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("governance", db.ApplicationGovernance.Where(item => item.ApplicationSystemId == id));
        await AddAsync("owners", db.ApplicationOwners.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("requests", db.AccessRequests.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("duties", db.SeparationOfDutiesRules.Where(item => roles.Contains(item.FirstRoleId) || roles.Contains(item.SecondRoleId)).OrderBy(item => item.Id));
        await AddAsync("reviews", db.AccessReviewCampaigns.Where(item => item.ApplicationSystemId == id).OrderBy(item => item.Id));
        await AddAsync("review items", db.AccessReviewItems.Where(item => item.Campaign.ApplicationSystemId == id).OrderBy(item => item.Id));
        snapshot["people"] = (await db.Users.CountAsync()).ToString();
        snapshot["groups"] = (await db.DirectoryGroups.CountAsync()).ToString();
        snapshot["audit events"] = (await db.AuditLogs.CountAsync()).ToString();
        snapshot["messages"] = (await db.OutboxMessages.CountAsync()).ToString();
        return snapshot;

        async Task AddAsync<T>(string name, IQueryable<T> rows) where T : class =>
            snapshot[name] = JsonSerializer.Serialize(await rows.AsNoTracking().ToListAsync());
    });

    /// <summary>What a snapshot taken now has different, by table.</summary>
    public async Task<IReadOnlyList<string>> ChangesSinceAsync(Dictionary<string, string> before)
    {
        var now = await SnapshotAsync();
        return before.Where(table => now[table.Key] != table.Value).Select(table => $"{table.Key}: {table.Value} -> {now[table.Key]}").ToList();
    }

    private static ApplicationUser Person()
    {
        var email = $"person-{Guid.NewGuid():N}@example.com";
        return new ApplicationUser
        {
            Id = Guid.NewGuid(), FullName = "Person", Email = email, UserName = email, NormalizedEmail = email.ToUpperInvariant(), NormalizedUserName = email.ToUpperInvariant(),
            EmailConfirmed = true, SecurityStamp = Guid.NewGuid().ToString("N"), IsActive = true, CreatedAt = DateTime.UtcNow
        };
    }

    private static DirectoryGroup Group()
    {
        var name = $"Group {Guid.NewGuid():N}";
        return new DirectoryGroup { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = true, CreatedAt = DateTime.UtcNow };
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
