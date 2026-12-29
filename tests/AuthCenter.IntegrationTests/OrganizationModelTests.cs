using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AuthCenter.Contracts.Requests.Applications;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

public sealed class OrganizationModelTests(AuthCenterWebApplicationFactory factory) : IClassFixture<AuthCenterWebApplicationFactory>
{
    private const string BeforeOrganizations = "20260926170104_AddAccessGovernance";

    private readonly AuthCenterWebApplicationFactory _factory = factory;

    [Fact]
    public async Task PanelApplication_IsSeededWithItsRequirements()
    {
        using var scope = _factory.Services.CreateScope();
        await AssertPanelApplicationAsync(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());
    }

    [Fact]
    public async Task PanelApplication_CannotBeDeactivated_NorWeakened()
    {
        using var admin = await CreateAdminClientAsync();
        Guid panelId;
        using (var scope = _factory.Services.CreateScope())
            panelId = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().ApplicationSystems
                .Where(item => item.Code == DomainConstants.SystemCodes.Organizations)
                .Select(item => item.Id)
                .SingleAsync();

        await AssertRequiredAsync(await admin.PatchAsync($"/api/applications/{panelId}/deactivate", null));
        await AssertRequiredAsync(await admin.PutAsJsonAsync($"/api/applications/{panelId}", PanelUpdate(requireMfa: false)));
        await AssertRequiredAsync(await admin.PutAsJsonAsync($"/api/applications/{panelId}", PanelUpdate(requireEmailConfirmation: false)));
        foreach (var mode in new[] { ApplicationRegistrationMode.Closed, ApplicationRegistrationMode.InviteOnly, ApplicationRegistrationMode.ApprovalRequired })
            await AssertRequiredAsync(await admin.PutAsJsonAsync($"/api/applications/{panelId}", PanelUpdate(mode: mode)));

        using (var scope = _factory.Services.CreateScope())
            await AssertPanelApplicationAsync(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());

        // An update that keeps the safeguards is accepted.
        var kept = await admin.PutAsJsonAsync($"/api/applications/{panelId}", PanelUpdate());
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
    }

    [Fact]
    public async Task OrganizationPermissions_BelongToSuperAdminOnly()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();

        Task<string[]> GrantedAsync(string role) => db.RolePermissions
            .Where(grant => db.Roles.Any(item => item.Id == grant.RoleId && item.Name == $"{DomainConstants.SystemCodes.AuthCenter}:{role}") &&
                grant.Permission.Code.StartsWith("AUTHCENTER_ORGANIZATIONS_"))
            .Select(grant => grant.Permission.Code)
            .OrderBy(code => code)
            .ToArrayAsync();

        Assert.Equal(
            [DomainConstants.Permissions.OrganizationsRead, DomainConstants.Permissions.OrganizationsWrite],
            await GrantedAsync(DomainConstants.Roles.SuperAdmin));
        Assert.Empty(await GrantedAsync(DomainConstants.Roles.Admin));
        Assert.Contains(DomainConstants.Permissions.OrganizationsRead, DomainConstants.Permissions.All);
        Assert.Contains(DomainConstants.Permissions.OrganizationsWrite, DomainConstants.Permissions.All);
    }

    [RelationalFact]
    public async Task Migration_CreatesWhatProductionDoesNotSeed()
    {
        var options = SqlServerHardeningTests.CreateOptions(SqlServerHardeningTests.BuildIsolatedConnectionString());
        await using var db = new AuthCenterDbContext(options);
        try
        {
            var migrator = db.Database.GetService<IMigrator>();
            await migrator.MigrateAsync(BeforeOrganizations);
            // An earlier migration always creates AUTHCENTER; its roles come from the bootstrap.
            var authCenterId = await db.ApplicationSystems
                .Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter)
                .Select(item => item.Id)
                .SingleAsync();
            var superAdmin = Role(authCenterId, DomainConstants.Roles.SuperAdmin);
            var admin = Role(authCenterId, DomainConstants.Roles.Admin);
            db.Roles.AddRange(superAdmin, admin);
            await db.SaveChangesAsync();

            await migrator.MigrateAsync();
            await AssertMigratedAsync(db, superAdmin.Id, admin.Id);

            // Reverting withdraws the permissions; applying it again duplicates nothing.
            await migrator.MigrateAsync(BeforeOrganizations);
            Assert.False(await db.Permissions.AnyAsync(item => item.Code.StartsWith("AUTHCENTER_ORGANIZATIONS_")));
            await migrator.MigrateAsync();
            await AssertMigratedAsync(db, superAdmin.Id, admin.Id);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    [RelationalFact]
    public async Task Migration_OfAnEmptyDatabase_CreatesNothing()
    {
        var options = SqlServerHardeningTests.CreateOptions(SqlServerHardeningTests.BuildIsolatedConnectionString());
        await using var db = new AuthCenterDbContext(options);
        try
        {
            await db.Database.MigrateAsync();

            // Without a SuperAdmin there is no installation to upgrade: the seeder creates the panel.
            Assert.False(await db.ApplicationSystems.AnyAsync(item => item.Code == DomainConstants.SystemCodes.Organizations));
            Assert.False(await db.Permissions.AnyAsync(item => item.Code.StartsWith("AUTHCENTER_ORGANIZATIONS_")));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static async Task AssertMigratedAsync(AuthCenterDbContext db, Guid superAdminId, Guid adminId)
    {
        db.ChangeTracker.Clear();
        await AssertPanelApplicationAsync(db);
        var granted = await db.RolePermissions
            .Where(grant => grant.Permission.Code.StartsWith("AUTHCENTER_ORGANIZATIONS_"))
            .OrderBy(grant => grant.Permission.Code)
            .Select(grant => new { grant.RoleId, grant.Permission.Code })
            .ToListAsync();
        Assert.Equal(
            [DomainConstants.Permissions.OrganizationsRead, DomainConstants.Permissions.OrganizationsWrite],
            granted.Select(grant => grant.Code));
        Assert.All(granted, grant => Assert.Equal(superAdminId, grant.RoleId));
        Assert.DoesNotContain(granted, grant => grant.RoleId == adminId);
    }

    /// <summary>The same expectations for the seeded application and the migrated one.</summary>
    private static async Task AssertPanelApplicationAsync(AuthCenterDbContext db)
    {
        var panel = await db.ApplicationSystems.AsNoTracking()
            .Include(item => item.RegistrationSettings)
            .Include(item => item.BrandingSettings)
            .SingleAsync(item => item.Code == DomainConstants.SystemCodes.Organizations);
        Assert.Equal("AuthCenter para empresas", panel.Name);
        Assert.Equal("Self-service panel for organizations", panel.Description);
        Assert.True(panel.IsActive);
        Assert.Null(panel.OrganizationId);
        Assert.False(panel.DeactivatedWithOrganization);
        var settings = Assert.IsType<ApplicationRegistrationSettings>(panel.RegistrationSettings);
        Assert.Equal(ApplicationRegistrationMode.Open, settings.RegistrationMode);
        Assert.True(settings.RequireEmailConfirmation);
        Assert.True(settings.RequireMfa);
        Assert.True(settings.AllowPasswordLogin);
        Assert.True(settings.AllowMagicLink);
        Assert.False(settings.AllowGoogleLogin);
        Assert.False(settings.AllowMicrosoftLogin);
        Assert.False(settings.AllowGitHubLogin);
        Assert.False(settings.AllowAppleLogin);
        Assert.Null(settings.DefaultRoleId);
        Assert.Null(settings.AllowedEmailDomains);
        Assert.Equal("AuthCenter para empresas", panel.BrandingSettings?.DisplayName);
    }

    private static ApplicationRole Role(Guid applicationId, string name) => new()
    {
        Id = Guid.NewGuid(),
        Name = $"{DomainConstants.SystemCodes.AuthCenter}:{name}",
        NormalizedName = $"{DomainConstants.SystemCodes.AuthCenter}:{name}".ToUpperInvariant(),
        DisplayName = name,
        ApplicationSystemId = applicationId,
        IsSystemRole = true,
        IsActive = true,
        CreatedAt = DateTime.UtcNow
    };

    private static UpdateApplicationRequest PanelUpdate(
        bool requireMfa = true,
        bool requireEmailConfirmation = true,
        ApplicationRegistrationMode mode = ApplicationRegistrationMode.Open) => new()
    {
        Name = "AuthCenter para empresas",
        Description = "Self-service panel for organizations",
        RegistrationMode = mode.ToString(),
        AllowPasswordLogin = true,
        AllowMagicLink = true,
        RequireEmailConfirmation = requireEmailConfirmation,
        RequireMfa = requireMfa
    };

    private static async Task AssertRequiredAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<object>>();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("SYSTEM_APPLICATION_REQUIRED", body?.ErrorCode);
    }

    private async Task<HttpClient> CreateAdminClientAsync()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = AuthCenterWebApplicationFactory.AdminEmail,
            Password = AuthCenterWebApplicationFactory.AdminPassword,
            ApplicationCode = DomainConstants.SystemCodes.AuthCenter
        });
        var auth = (await response.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }
}
