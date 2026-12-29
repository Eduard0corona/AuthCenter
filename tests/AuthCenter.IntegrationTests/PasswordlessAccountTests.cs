using System.Net;
using System.Net.Http.Json;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An account created without a password, for an application that asked for none. Recovering the password
/// from an organization's application gives it one, unless something outside the organizations governs it.
/// </summary>
public sealed class PasswordlessAccountTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Panel = DomainConstants.SystemCodes.Organizations;

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    [Fact] public Task WhenTheApplicationTurnsToPasswords_TheyGetOneByRecovering() => CheckTurnToPasswordsAsync(On);
    [RelationalFact] public Task WhenTheApplicationTurnsToPasswords_TheyGetOneByRecovering_OnSqlServer() => CheckTurnToPasswordsAsync(hosts.SqlServer);

    private static async Task CheckTurnToPasswordsAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        await ChangeAccessAsync(company, new { entry = "InviteOnly", allowEmailLink = true });
        var invitation = await InviteAsync(company, NewEmail());
        var person = Newcomer(invitation.Email);
        using (var browser = BrowserOf(host))
        {
            UsingCsrf(browser, await DataAsync(await RegisterAsync(browser, invitation, person)));
            await DataAsync(await AcceptAsync(browser, invitation));
        }
        await ChangeAccessAsync(company, new { entry = "InviteOnly", allowPassword = true });
        using var later = BrowserOf(host);
        Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(await later.PostAsJsonAsync("/ui-api/session/login", Login(person, company.App))));

        await RecoverAsync(host, person.Email, company.App.Code);

        var mail = Assert.Single(await MailsAsync(host, person.Email), mail => mail.Kind == "password-reset");
        Assert.True((await later.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = person.Email, Token = mail.Secret, NewPassword = person.Password })).IsSuccessStatusCode);
        Assert.True((await UserAsync(host, person.Email)).HasLocalPassword);
        UsingCsrf(later, await DataAsync(await later.PostAsJsonAsync("/ui-api/session/login", Login(person, company.App))));
        // They were in, and still are.
        Assert.NotEmpty(Answer(await AuthorizeAsync(later, company.App))["code"].ToString());
    }

    [Fact] public Task OnlyWhoeverNobodyElseGoverns_GetsOne() => CheckWhoGetsOneAsync(On);
    [RelationalFact] public Task OnlyWhoeverNobodyElseGoverns_GetsOne_OnSqlServer() => CheckWhoGetsOneAsync(hosts.SqlServer);

    private static async Task CheckWhoGetsOneAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        using var another = await CompanyAsync(host);
        var own = await InternalAsync(host);
        var (role, internalRole) = (await RoleAsync(company), await AddRoleAsync(own));
        var panel = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Code == Panel).Select(item => item.Id).SingleAsync());
        var now = DateTime.UtcNow;

        var situations = new Dictionary<string, (bool GetsOne, Func<AuthCenterDbContext, ApplicationUser, Task> Prepare)>
        {
            ["with nothing"] = (true, (_, _) => Task.CompletedTask),
            ["in applications of organizations"] = (true, (db, user) =>
            {
                db.AddRange(Access(user, company.App.Id), Access(user, another.App.Id), Held(user, role));
                return Task.CompletedTask;
            }),
            ["in a team"] = (true, (db, user) =>
            {
                db.AddRange(Access(user, panel), new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = user.Id, CreatedAt = now });
                return Task.CompletedTask;
            }),
            ["with a group of the panel"] = (true, (db, user) => { InGroup(db, user, panel, null); return Task.CompletedTask; }),
            ["with a provider that they unlinked"] = (true, (db, user) => { db.Add(Provider(user, isActive: false)); return Task.CompletedTask; }),
            ["with a provider"] = (false, (db, user) => { db.Add(Provider(user, isActive: true)); return Task.CompletedTask; }),
            ["from a directory"] = (false, (db, user) =>
            {
                db.Add(new ScimResourceLink { Id = Guid.NewGuid(), ApplicationSystemId = own.Id, ResourceType = "User", ResourceId = user.Id, CreatedAt = now, UpdatedAt = now });
                return Task.CompletedTask;
            }),
            ["external"] = (false, (_, user) => { user.IsExternalUser = true; return Task.CompletedTask; }),
            ["unconfirmed"] = (false, (_, user) => { user.EmailConfirmed = false; return Task.CompletedTask; }),
            ["off"] = (false, (_, user) => { user.IsActive = false; return Task.CompletedTask; }),
            ["in an internal application"] = (false, (db, user) => { db.Add(Access(user, own.Id)); return Task.CompletedTask; }),
            ["withdrawn from an internal application"] = (false, (db, user) => { db.Add(Access(user, own.Id, isActive: false)); return Task.CompletedTask; }),
            ["with a role of an internal application"] = (false, (db, user) => { db.Add(Held(user, internalRole)); return Task.CompletedTask; }),
            ["with a role of no application"] = (false, async (db, user) =>
            {
                var name = $"role-{Guid.NewGuid():N}";
                var general = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = "General", CreatedAt = now };
                db.Add(general);
                await db.SaveChangesAsync();
                db.Add(Held(user, general.Id));
            }),
            ["with a group of an internal application"] = (false, (db, user) => { InGroup(db, user, own.Id, null); return Task.CompletedTask; }),
            ["with a group that gives an internal role"] = (false, (db, user) => { InGroup(db, user, null, internalRole); return Task.CompletedTask; })
        };
        var gotOne = new List<string>();
        foreach (var (situation, (_, prepare)) in situations)
        {
            var email = await CreateAsync(host, prepare);

            await RecoverAsync(host, email, company.App.Code);

            if ((await MailsAsync(host, email)).Any())
                gotOne.Add(situation);
        }
        Assert.True(situations.Where(item => item.Value.GetsOne).Select(item => item.Key).SequenceEqual(gotOne), $"Got one: {string.Join(", ", gotOne)}.");

        UserApplicationAccess Access(ApplicationUser user, Guid application, bool isActive = true) =>
            new() { Id = Guid.NewGuid(), UserId = user.Id, ApplicationSystemId = application, IsActive = isActive, CreatedAt = now, RevokedAt = isActive ? null : now };
        ExternalIdentityProvider Provider(ApplicationUser user, bool isActive) =>
            new() { Id = Guid.NewGuid(), UserId = user.Id, Provider = "Google", ProviderUserId = user.Id.ToString(), Email = user.Email!, LinkedAt = now, IsActive = isActive };
        static IdentityUserRole<Guid> Held(ApplicationUser user, Guid role) => new() { UserId = user.Id, RoleId = role };
        void InGroup(AuthCenterDbContext db, ApplicationUser user, Guid? application, Guid? given)
        {
            var group = new DirectoryGroup { Id = Guid.NewGuid(), Name = $"Group {Guid.NewGuid():N}", NormalizedName = $"GROUP {Guid.NewGuid():N}", IsActive = true, CreatedAt = now };
            db.AddRange(group, new UserGroupMembership { GroupId = group.Id, UserId = user.Id, CreatedAt = now });
            if (application is { } applicationId)
                db.Add(new GroupApplicationAssignment { GroupId = group.Id, ApplicationSystemId = applicationId, CreatedAt = now });
            if (given is { } roleId)
                db.Add(new GroupRoleAssignment { GroupId = group.Id, RoleId = roleId, CreatedAt = now });
        }
    }

    /// <summary>Internal applications, AuthCenter itself and the panel go on as they were: only whoever has a password recovers it.</summary>
    [Fact]
    public async Task FromAnInternalApplication_NothingChanges()
    {
        var own = await CreateInternalAsync(On);
        var withPassword = await CreatePersonAsync(On);

        foreach (var code in new[] { own.Code, DomainConstants.SystemCodes.AuthCenter, Panel, $"NONE{Guid.NewGuid():N}" })
        {
            var email = await CreateAsync(On, (_, _) => Task.CompletedTask);
            await RecoverAsync(On, email, code);
            Assert.Empty(await MailsAsync(On, email));

            var before = (await MailsAsync(On, withPassword.Email)).Count;
            await RecoverAsync(On, withPassword.Email, code);
            Assert.Equal(before + 1, (await MailsAsync(On, withPassword.Email)).Count);
        }
    }

    private static async Task RecoverAsync(WebApplicationFactory<Program> host, string email, string code)
    {
        using var browser = BrowserOf(host);
        // The same answer for everybody.
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = email, ApplicationCode = code })).StatusCode);
    }

    private static async Task ChangeAccessAsync(Company company, object access) =>
        await DataAsync(await company.Client.PutAsJsonAsync($"/api/organizations/{company.Organization}/applications/{company.App.Id}/access", access));

    /// <summary>A confirmed account without a password, and what else is prepared for it.</summary>
    private static Task<string> CreateAsync(WebApplicationFactory<Program> host, Func<AuthCenterDbContext, ApplicationUser, Task> prepare) => InDatabaseAsync(host, async db =>
    {
        var email = NewEmail();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(), FullName = "Ana Prueba", Email = email, NormalizedEmail = email.ToUpperInvariant(), UserName = email, NormalizedUserName = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"), EmailConfirmed = true, IsActive = true, CreatedAt = DateTime.UtcNow
        };
        db.Users.Add(user);
        await prepare(db, user);
        await db.SaveChangesAsync();
        return email;
    });
}
