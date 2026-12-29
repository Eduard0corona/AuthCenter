using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Requests.Federation;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>An organization with an application where people only enter invited, and its panel.</summary>
internal sealed record Company(ExternalApp App, Guid Organization, OrganizationPerson Administrator, HttpClient Client) : IDisposable
{
    public WebApplicationFactory<Program> Host => App.Host;
    public string Team => $"/api/organizations/{Organization}/invitations";
    public string People => $"/api/organizations/{Organization}/applications/{App.Id}/invitations";
    public void Dispose() => Client.Dispose();
}

internal sealed record Invitation(Guid Id, string Email, string Token);

/// <summary>What an organization and the people it invites do, from the panel and from the page of the invitation.</summary>
internal static class InvitationSteps
{
    private const string Panel = DomainConstants.SystemCodes.Organizations;

    // --- Requests ------------------------------------------------------------------------------

    public static Task<HttpResponseMessage> DescribeAsync(HttpClient browser, Invitation invitation) => browser.PostAsJsonAsync("/ui-api/session/invitation/describe", new { invitation.Token });
    public static async Task<JsonElement> OfferAsync(HttpClient browser, Invitation invitation) => await DataAsync(await DescribeAsync(browser, invitation));
    public static Task<HttpResponseMessage> RegisterAsync(HttpClient browser, Invitation invitation, OrganizationPerson person) =>
        browser.PostAsJsonAsync("/ui-api/session/invitation/register", new { invitation.Token, person.FullName, person.Password });
    public static Task<HttpResponseMessage> AcceptAsync(HttpClient browser, Invitation invitation) => browser.PostAsJsonAsync("/ui-api/session/invitation/accept", new { invitation.Token });

    public static HttpClient UsingCsrf(HttpClient browser, JsonElement session)
    {
        UseCsrf(browser, session);
        return browser;
    }

    public static async Task<HttpResponseMessage> CompleteEnrollmentAsync(HttpClient browser, JsonElement enrollment)
    {
        var token = Text(enrollment, "enrollmentToken");
        var setup = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/start", new TotpEnrollmentRequest { EnrollmentToken = token }));
        return await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/complete", new TotpEnrollmentRequest { EnrollmentToken = token, TotpCode = TestTotp.Code(Text(setup, "secretBase32")) });
    }

    public static async Task<JsonElement> EnrollAsync(HttpClient browser, JsonElement enrollment) => await DataAsync(await CompleteEnrollmentAsync(browser, enrollment));

    public static LoginRequest Login(OrganizationPerson person, ExternalApp app) => new() { Email = person.Email, Password = person.Password, ApplicationCode = app.Code };
    public static ExternalApp PanelOf(WebApplicationFactory<Program> host) => new(Guid.Empty, Panel, "", null, host);

    public static async Task RevokeConsentAsync(HttpClient browser)
    {
        var consent = Assert.Single((await DataAsync(await browser.GetAsync("/oauth/consents"))).EnumerateArray());
        Assert.True((await browser.DeleteAsync($"/oauth/consents/{consent.GetProperty("id").GetGuid()}")).IsSuccessStatusCode);
    }

    public static async Task<Invitation> InviteAsync(Company company, string email, Guid? roleId = null) =>
        await SentAsync(company, await company.Client.PostAsJsonAsync(company.People, new { email, roleId }));

    public static async Task<Invitation> InviteToTeamAsync(Company company, string email, string role = "Reader")
    {
        await company.Client.AddReauthenticationProofAsync(company.Administrator.Password, "organization.member.change");
        return await SentAsync(company, await company.Client.PostAsJsonAsync(company.Team, new { email, role }));
    }

    public static async Task<Invitation> ResendAsync(Company company, Invitation invitation) => await SentAsync(company, await company.Client.PostAsync($"{company.Team}/{invitation.Id}/resend", null));
    public static Task<HttpResponseMessage> CancelAsync(Company company, Invitation invitation) => company.Client.DeleteAsync($"{company.Team}/{invitation.Id}");

    /// <summary>With the token of its link, which is only in the email.</summary>
    public static async Task<Invitation> SentAsync(Company company, HttpResponseMessage response)
    {
        var sent = await DataAsync(response);
        var email = Text(sent, "email");
        var link = (await MailsAsync(company.Host, email)).Last(mail => mail.ActionUrl?.Contains("/invitacion?token=") == true).ActionUrl!;
        return new Invitation(sent.GetProperty("id").GetGuid(), email, link[(link.IndexOf('=') + 1)..]);
    }

    // --- Expectations --------------------------------------------------------------------------

    public static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        Assert.Equal((status, code), (response.StatusCode, await ErrorCodeAsync(response)));

    public static async Task<UserApplicationAccess> AssertInAsync(Company company, Guid userId, params Guid[] roles)
    {
        var access = await InDatabaseAsync(company.Host, db => db.UserApplicationAccesses.AsNoTracking().SingleAsync(item => item.UserId == userId && item.ApplicationSystemId == company.App.Id));
        Assert.True(access.IsActive);
        var held = await InDatabaseAsync(company.Host, db => db.UserRoles
            .Where(item => item.UserId == userId && db.Roles.Any(role => role.Id == item.RoleId && role.ApplicationSystemId == company.App.Id)).Select(item => item.RoleId).ToListAsync());
        Assert.Equal(roles.Order(), held.Order());
        return access;
    }

    /// <summary>Neither in the application nor in the team, and the organization knows nothing of them.</summary>
    public static async Task AssertNotInAsync(Company company, Guid userId) => await InDatabaseAsync(company.Host, async db =>
    {
        Assert.False(await db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.ApplicationSystemId == company.App.Id && access.IsActive));
        Assert.False(await db.OrganizationMembers.AnyAsync(member => member.UserId == userId && member.OrganizationId == company.Organization));
        Assert.False(await db.OAuthConsentGrants.AnyAsync(consent => consent.UserId == userId && consent.OAuthClient.ApplicationSystemId == company.App.Id));
        return true;
    });

    public static void AssertIsNow(DateTime? time) => Assert.InRange(time!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);

    public static string Text(JsonElement item, string property) => item.GetProperty(property).GetString()!;
    public static bool Is(JsonElement item, string property) => item.GetProperty(property).GetBoolean();
    public static string Json<T>(T item) => JsonSerializer.Serialize(item);

    // --- Data ----------------------------------------------------------------------------------

    public static async Task<Company> CompanyAsync(WebApplicationFactory<Program> host, string entry = "InviteOnly")
    {
        var administrator = await CreatePersonAsync(host);
        var organization = await CreateOrganizationAsync(host, administrator);
        var client = await PanelClientAsync(host, administrator);
        var (application, secret) = await RegisterApplicationAsync(client, organization);
        var id = application.GetProperty("id").GetGuid();
        if (entry != "InviteOnly")
            await DataAsync(await client.PutAsJsonAsync($"/api/organizations/{organization}/applications/{id}", new { name = $"App {Guid.NewGuid():N}", entry }));
        var code = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync());
        return new Company(new ExternalApp(id, code, Text(application, "clientId"), secret, host), organization, administrator, client);
    }

    /// <summary>An application of AuthCenter's own that lets unconfirmed accounts sign in.</summary>
    public static Task<ExternalApp> InternalAsync(WebApplicationFactory<Program> host) => InDatabaseAsync(host, async db =>
    {
        var (code, now) = ($"IN{Guid.NewGuid():N}"[..20].ToUpperInvariant(), DateTime.UtcNow);
        var client = new OAuthClient
        {
            Id = Guid.NewGuid(), ClientId = $"client-{Guid.NewGuid():N}", DisplayName = code, ClientType = OAuthClientType.Public, GrantTypesJson = """["authorization_code"]""",
            AllowedScopesJson = """["openid","profile","email"]""", RedirectUrisJson = $"""["{RedirectUri}"]""", LoginUrl = "/login", RequirePkce = true, IsActive = true, CreatedAt = now,
            ApplicationSystem = new ApplicationSystem
            {
                Id = Guid.NewGuid(), Code = code, Name = code, IsActive = true, CreatedAt = now,
                RegistrationSettings = new ApplicationRegistrationSettings { Id = Guid.NewGuid(), RegistrationMode = ApplicationRegistrationMode.Open, AllowPasswordLogin = true, CreatedAt = now }
            }
        };
        db.OAuthClients.Add(client);
        await db.SaveChangesAsync();
        return new ExternalApp(client.ApplicationSystem.Id, code, client.ClientId, null, host);
    });

    public static Task<Guid> RoleAsync(Company company) => InDatabaseAsync(company.Host, async db =>
    {
        var name = $"role-{Guid.NewGuid():N}";
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = "Ventas", ApplicationSystemId = company.App.Id, CreatedAt = DateTime.UtcNow };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return role.Id;
    });

    public static string NewEmail() => $"{Guid.NewGuid():N}@example.com";
    public static OrganizationPerson Newcomer(string email) => new(Guid.Empty, $"Ana {Guid.NewGuid():N}", email, TestSecretGenerator.CreatePassword());

    public static Task<(string Organization, string Application)> NamesAsync(Company company) => InDatabaseAsync(company.Host, async db =>
        (await db.Organizations.Where(item => item.Id == company.Organization).Select(item => item.Name).SingleAsync(),
        await db.ApplicationSystems.Where(item => item.Id == company.App.Id).Select(item => item.Name).SingleAsync()));

    public static Task<ApplicationUser> UserAsync(WebApplicationFactory<Program> host, string email) =>
        InDatabaseAsync(host, db => db.Users.AsNoTracking().SingleAsync(user => user.NormalizedEmail == email.ToUpperInvariant()));

    public static Task<OrganizationInvitation> StoredAsync(Company company, Invitation invitation) =>
        InDatabaseAsync(company.Host, db => db.OrganizationInvitations.AsNoTracking().SingleAsync(item => item.Id == invitation.Id));

    public static async Task<IEnumerable<string>> ConsentedAsync(Company company, Guid userId) => JsonSerializer.Deserialize<string[]>(await InDatabaseAsync(company.Host, db =>
        db.OAuthConsentGrants.Where(consent => consent.UserId == userId && consent.OAuthClient.ApplicationSystemId == company.App.Id).Select(consent => consent.ScopesJson).SingleAsync()))!.Order();

    public static Task<List<AuditLog>> AuditAsync(Company company, string action) => InDatabaseAsync(company.Host, db =>
        db.AuditLogs.AsNoTracking().Where(audit => audit.OrganizationId == company.Organization && audit.Action == action).ToListAsync());

    public static Task<bool> HasPanelAsync(WebApplicationFactory<Program> host, Guid userId) => InDatabaseAsync(host, db =>
        db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.IsActive && access.ApplicationSystem.Code == Panel));

    public static Task<OrganizationMemberRole?> RoleInTeamAsync(Company company, Guid userId) => InDatabaseAsync(company.Host, db =>
        db.OrganizationMembers.Where(member => member.OrganizationId == company.Organization && member.UserId == userId).Select(member => (OrganizationMemberRole?)member.Role).SingleOrDefaultAsync());

    /// <summary>As if it had been sent that long ago.</summary>
    public static Task AgeAsync(Company company, Invitation invitation, TimeSpan age) => InDatabaseAsync(company.Host, async db =>
    {
        var stored = await db.OrganizationInvitations.SingleAsync(item => item.Id == invitation.Id);
        (stored.CreatedAt, stored.ExpiresAt) = (stored.CreatedAt - age, stored.ExpiresAt - age);
        return await db.SaveChangesAsync();
    });

    public static Task FreeAPlaceAsync(ExternalApp app) => InDatabaseAsync(app.Host, async db =>
    {
        db.Remove(await db.UserApplicationAccesses.FirstAsync(access => access.ApplicationSystemId == app.Id && access.IsActive));
        return await db.SaveChangesAsync();
    });

    public static async Task<IReadOnlyList<OutboxMail>> MailsAsync(WebApplicationFactory<Program> host, string email)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return [.. (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.ToEmail.Equals(email, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>A provider of the application, whose word about an address is enough to link the account.</summary>
    public static async Task<Guid> CreateProviderAsync(WebApplicationFactory<Program> host, ExternalApp app, FakeOidcProvider idp)
    {
        using var admin = await AdministratorAsync(host);
        await admin.AddReauthenticationProofAsync(AuthCenterWebApplicationFactory.AdminPassword, "admin.federation.change");
        return (await DataAsync(await admin.PostAsJsonAsync("/api/federation/providers", new UpsertFederationProviderRequest
        {
            ApplicationSystemId = app.Id, Name = $"Idp-{Guid.NewGuid():N}", Protocol = "Oidc", Issuer = idp.Issuer, ClientId = idp.ClientId, ClientSecret = idp.ClientSecret,
            JitProvisioningEnabled = true, AccountLinkingMode = "VerifiedEmail", RequireVerifiedEmail = true
        }))).GetProperty("id").GetGuid();
    }
}
