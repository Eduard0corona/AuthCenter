using System.Net;
using System.Net.Http.Json;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An account created without a password, for an application that asked for none. Recovering the password from
/// an organization's application, or from the panel, gives it one, unless something outside the organizations
/// governs it or it never had to do with any.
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyWhoeverNobodyElseGoverns_GetsOne(bool fromPanel) => CheckWhoGetsOneAsync(On, fromPanel);

    [RelationalFact] public Task OnlyWhoeverNobodyElseGoverns_GetsOne_OnSqlServer() => CheckWhoGetsOneAsync(hosts.SqlServer, fromPanel: true);

    private static async Task CheckWhoGetsOneAsync(WebApplicationFactory<Program> host, bool fromPanel)
    {
        using var company = await CompanyAsync(host);
        using var another = await CompanyAsync(host);
        var own = await InternalAsync(host);
        var (role, internalRole) = (await RoleAsync(company), await AddRoleAsync(own));
        var panel = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Code == Panel).Select(item => item.Id).SingleAsync());
        var now = DateTime.UtcNow;

        var situations = new Dictionary<string, (bool GetsOne, Func<AuthCenterDbContext, ApplicationUser, Task> Prepare)>
        {
            ["in applications of organizations"] = (true, (db, user) =>
            {
                db.AddRange(Access(user, company.App.Id), Access(user, another.App.Id), Held(user, role));
                return Task.CompletedTask;
            }),
            ["withdrawn from an application of an organization"] = (true, (db, user) => { db.Add(Access(user, company.App.Id, isActive: false)); return Task.CompletedTask; }),
            ["invited to an application"] = (true, (db, user) => { db.Add(Invitation(user, company.App.Id)); return Task.CompletedTask; }),
            ["invited to a team, with an invitation that ended"] = (true, (db, user) => { db.Add(Invitation(user, null, ended: true)); return Task.CompletedTask; }),
            ["out of the team that they accepted to join"] = (true, (db, user) => { db.Add(Invitation(user, null, accepted: true)); return Task.CompletedTask; }),
            ["in a team"] = (true, (db, user) =>
            {
                db.AddRange(Access(user, panel), new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = user.Id, CreatedAt = now });
                return Task.CompletedTask;
            }),
            ["with a group of the panel"] = (true, (db, user) => { InGroup(db, user, panel, null); db.Add(Access(user, company.App.Id)); return Task.CompletedTask; }),
            ["with a provider that they unlinked"] = (true, (db, user) => { db.AddRange(Provider(user, isActive: false), Access(user, company.App.Id)); return Task.CompletedTask; }),
            ["linked by the provider of an organization, and nothing else"] = (true, (db, user) => { db.Add(Provider(user, isActive: true, OfOrganization())); return Task.CompletedTask; }),
            ["unlinked from the provider of an organization"] = (true, (db, user) => { db.Add(Provider(user, isActive: false, OfOrganization())); return Task.CompletedTask; }),
            ["with nothing"] = (false, (_, _) => Task.CompletedTask),
            // The panel alone is of AuthCenter: its administrator gives it to anybody.
            ["with the panel and nothing else"] = (false, (db, user) => { db.Add(Access(user, panel)); return Task.CompletedTask; }),
            ["with a provider"] = (false, (db, user) => { db.Add(Provider(user, isActive: true)); return Task.CompletedTask; }),
            ["with a provider of an internal application"] = (false, (db, user) => { db.Add(Provider(user, isActive: true, $"Federation:{Guid.NewGuid():N}")); return Task.CompletedTask; }),
            ["with a provider besides that of an organization"] = (false, (db, user) =>
            {
                db.AddRange(Provider(user, isActive: true), Provider(user, isActive: true, OfOrganization()));
                return Task.CompletedTask;
            }),
            ["in an internal application, and linked by the provider of an organization"] = (false, (db, user) =>
            {
                db.AddRange(Access(user, own.Id), Provider(user, isActive: true, OfOrganization()));
                return Task.CompletedTask;
            }),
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
        foreach (var (situation, (getsOne, prepare)) in situations)
        {
            // What refuses them is what the situation says, and not that they are strangers to every organization.
            var isStranger = situation is "with nothing" or "with the panel and nothing else";
            var email = await CreateAsync(host, async (db, user) =>
            {
                if (!getsOne && !isStranger)
                    db.Add(Access(user, another.App.Id));
                await prepare(db, user);
            });

            await RecoverAsync(host, email, fromPanel ? Panel : company.App.Code);

            // Whoever has not confirmed the address gets the email that confirms it, and no password.
            if ((await MailsAsync(host, email)).Any(mail => mail.Kind == "password-reset"))
                gotOne.Add(situation);
        }
        Assert.True(situations.Where(item => item.Value.GetsOne).Select(item => item.Key).SequenceEqual(gotOne), $"Got one: {string.Join(", ", gotOne)}.");

        UserApplicationAccess Access(ApplicationUser user, Guid application, bool isActive = true) =>
            new() { Id = Guid.NewGuid(), UserId = user.Id, ApplicationSystemId = application, IsActive = isActive, CreatedAt = now, RevokedAt = isActive ? null : now };
        OrganizationInvitation Invitation(ApplicationUser user, Guid? application, bool accepted = false, bool ended = false) => new()
        {
            Id = Guid.NewGuid(), OrganizationId = company.Organization, ApplicationSystemId = application, MemberRole = application is null ? OrganizationMemberRole.Administrator : null,
            Email = accepted ? null : user.Email, NormalizedEmail = accepted ? null : user.NormalizedEmail, TokenHash = $"{Guid.NewGuid():N}", CreatedAt = now, ExpiresAt = now.AddDays(7),
            InvitedByUserId = company.Administrator.Id, AcceptedAt = accepted ? now : null, AcceptedByUserId = accepted ? user.Id : null, EndedAt = ended ? now : null
        };
        string OfOrganization() => OrganizationSignOnIdentities.ProviderKey(company.Organization);
        ExternalIdentityProvider Provider(ApplicationUser user, bool isActive, string name = "Google") =>
            new() { Id = Guid.NewGuid(), UserId = user.Id, Provider = name, ProviderUserId = user.Id.ToString(), Email = user.Email!, LinkedAt = now, IsActive = isActive };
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

    /// <summary>Internal applications and AuthCenter itself go on as they were: only whoever has a password recovers it.</summary>
    [Fact]
    public async Task FromAnInternalApplication_NothingChanges()
    {
        var own = await CreateInternalAsync(On);
        var withPassword = await CreatePersonAsync(On);

        using var company = await CompanyAsync(On);

        foreach (var code in new[] { own.Code, DomainConstants.SystemCodes.AuthCenter, $"NONE{Guid.NewGuid():N}" })
        {
            var email = await CreateAsync(On, (db, user) =>
            {
                db.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = user.Id, ApplicationSystemId = company.App.Id, IsActive = true, CreatedAt = DateTime.UtcNow });
                return Task.CompletedTask;
            });
            await RecoverAsync(On, email, code);
            Assert.Empty(await MailsAsync(On, email));

            var before = (await MailsAsync(On, withPassword.Email)).Count;
            await RecoverAsync(On, withPassword.Email, code);
            Assert.Equal(before + 1, (await MailsAsync(On, withPassword.Email)).Count);
        }
    }

    /// <summary>
    /// Whoever came into a team by an emailed link opens the panel with another one, and there everything
    /// that matters asks for their password.
    /// </summary>
    [Fact]
    public async Task AnAdministratorWithoutAPassword_GetsOneFromThePanel_AndGoesOn()
    {
        using var company = await CompanyAsync(On);
        var email = NewEmail();
        await ChangeAccessAsync(company, new { entry = "InviteOnly", allowEmailLink = true });
        var person = Newcomer(email);
        // Their account comes from the application, which asks for no password.
        using (var browser = BrowserOf(On))
            UsingCsrf(browser, await DataAsync(await RegisterAsync(browser, await InviteAsync(company, email), person)));
        Assert.False((await UserAsync(On, email)).HasLocalPassword);
        await InDatabaseAsync(On, async db =>
        {
            db.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = (await db.Users.SingleAsync(user => user.Email == email)).Id, Role = OrganizationMemberRole.Administrator, CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });

        await RecoverAsync(On, email, Panel);

        var mail = Assert.Single(await MailsAsync(On, email), mail => mail.Kind == "password-reset");
        Assert.Equal((PasswordEmailReason.FirstPassword, EmailLanguage.Spanish, null), (mail.PasswordReason, mail.Language, mail.ToName));
        Assert.Contains($"application={Panel}", mail.ActionUrl);
        using var later = BrowserOf(On);
        Assert.True((await later.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = email, Token = mail.Secret, NewPassword = person.Password })).IsSuccessStatusCode);
        var user = await UserAsync(On, email);
        using var panel = await PanelClientAsync(On, person with { Id = user.Id });
        // The proof that the panel asks for.
        await panel.AddReauthenticationProofAsync(person.Password, "organization.member.change");
        await DataAsync(await panel.PostAsJsonAsync(company.Team, new { email = NewEmail(), role = "Reader" }));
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
