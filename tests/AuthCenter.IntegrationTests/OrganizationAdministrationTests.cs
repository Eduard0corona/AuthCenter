using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter's administrator suspends, recovers and staffs organizations; an organization's own administrator closes it.</summary>
public sealed class OrganizationAdministrationTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Api = "/api/organization-administration";
    private const string ChangePurpose = "admin.organization.change";
    private const string ClosePurpose = "organization.close";
    private const string Reason = "Reported by <several> people";
    private const OrganizationMemberRole Administrator = OrganizationMemberRole.Administrator;
    private const OrganizationMemberRole Reader = OrganizationMemberRole.Reader;

    /// <summary>A database to run a scenario against, and AuthCenter's administrator in it.</summary>
    private sealed record Host(WebApplicationFactory<Program> Factory, string AdminEmail, string AdminPassword);

    private Host InMemory => new(hosts.SwitchedOn, AuthCenterWebApplicationFactory.AdminEmail, AuthCenterWebApplicationFactory.AdminPassword);
    private Host SqlServer => new(hosts.SqlServer, SqlServerWebApplicationFactory.AdminEmail, SqlServerWebApplicationFactory.AdminPassword);

    [Fact] public Task Suspend_TurnsOffItsApplications_AndEndsOnlyTheirSessions() => SuspendAsync(InMemory);
    [Fact] public Task Suspend_TellsTheSessionsThatWentOnAfterRotating_NotTheEndedOnes() => SuspendRotatedAsync(InMemory);
    [Fact] public Task Suspend_LeavesThePanelReadOnly_WithTheReason() => ReadOnlyPanelAsync(InMemory);
    [Fact] public Task Reactivate_RestoresOnlyWhatTheSuspensionTurnedOff() => ReactivateAsync(InMemory);
    [Fact] public Task Close_HidesItFromThePanel_AndOnlyAnAdministratorReopensIt() => CloseAndReopenAsync(InMemory);
    [Fact] public Task SuspendingAClosedOne_StillBlocksItsAdministrators() => SuspendClosedAsync(InMemory);
    [Fact] public Task AppointAdministrator_PromotesOrAdds_AndEmailsTheWholeTeam() => AppointAsync(InMemory);
    [Fact] public Task AppointAdministrator_NeedsAnActiveConfirmedAccount() => RefuseIneligibleAsync(InMemory);
    [Fact] public Task AppointAdministrator_RefusesWhomThePanelWasWithdrawnFrom() => RefuseWithdrawnAsync(InMemory);
    [Fact] public Task AppointAdministrator_LeavesALinkInTheNameOutOfTheEmail() => AppointNameWithLinkAsync(InMemory);
    [Fact] public Task WithoutAdministrator_IsMarkedAndFiltered() => WithoutAdministratorAsync(InMemory);
    [Fact] public Task AdministratorWithdrawnFromThePanel_LeavesTheOrganizationWithoutOne() => WithdrawnAdministratorAsync(InMemory);
    [Fact] public Task EachChange_NeedsReasonProofAndPermission() => RequirementsAsync(InMemory);
    [Fact] public Task EachChange_IsAudited() => AuditAsync(InMemory);
    [Fact] public Task ApplicationAndClientLists_FilterByOrganization() => FilterListsAsync(InMemory);
    [Fact] public Task Detail_ShowsItsDomains_AndWhichApplicationsAreInProduction() => DomainsAndProductionAsync(InMemory);

    [RelationalFact]
    public async Task TheseScenarios_RunOnSqlServer()
    {
        await SuspendAsync(SqlServer);
        await SuspendRotatedAsync(SqlServer);
        await ReadOnlyPanelAsync(SqlServer);
        await ReactivateAsync(SqlServer);
        await CloseAndReopenAsync(SqlServer);
        await SuspendClosedAsync(SqlServer);
        await AppointAsync(SqlServer);
        await RefuseIneligibleAsync(SqlServer);
        await RefuseWithdrawnAsync(SqlServer);
        await WithoutAdministratorAsync(SqlServer);
        await WithdrawnAdministratorAsync(SqlServer);
        await RequirementsAsync(SqlServer);
        await AuditAsync(SqlServer);
        await FilterListsAsync(SqlServer);
        await DomainsAndProductionAsync(SqlServer);
    }

    // --- Suspending and reactivating --------------------------------------------------------------

    private static async Task SuspendAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        var other = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person);
        var application = await CreateApplicationAsync(factory, organization);
        var stranger = await CreateApplicationAsync(factory, await CreateOrganizationAsync(factory, other));
        // Signed in to AuthCenter from the application, and through that session to both.
        var session = await OpenSessionAsync(factory, person, application);
        var ended = await GrantAsync(factory, application, person, session.Id);
        // From another browser too: they are told of once.
        await GrantAsync(factory, application, person, (await OpenSessionAsync(factory, person, application)).Id);
        var kept = await GrantAsync(factory, stranger, person, session.Id);
        // Whoever already signed out was already told about.
        var signedOut = await OpenSessionAsync(factory, other, application);
        await GrantAsync(factory, application, other, signedOut.Id);
        await InDatabaseAsync(factory, async db =>
        {
            (await db.RefreshTokens.SingleAsync(token => token.Id == signedOut.Id)).RevokedAt = DateTime.UtcNow;
            return await db.SaveChangesAsync();
        });
        Assert.True(await CachedAsActiveAsync(factory, application));
        using var console = await ConsoleAsync(host);

        var suspended = await DataAsync(await ChangeAsync(host, console, organization, "suspend"));

        Assert.Equal(("Suspended", Reason), (suspended.GetProperty("status").GetString(), suspended.GetProperty("statusReason").GetString()));
        Assert.NotEqual(JsonValueKind.Null, suspended.GetProperty("statusChangedAt").ValueKind);
        var shown = Assert.Single(suspended.GetProperty("applications").EnumerateArray());
        Assert.Equal((application.Id, application.Code, application.Name, false),
            (shown.GetProperty("id").GetGuid(), shown.GetProperty("code").GetString(), shown.GetProperty("name").GetString(), shown.GetProperty("isActive").GetBoolean()));
        Assert.Equal((false, true), await StateAsync(factory, application));
        Assert.Equal((true, false), await StateAsync(factory, stranger));
        Assert.False(await CachedAsActiveAsync(factory, application));

        // The clients of the application lose what they had; those of another keep it.
        Assert.Equal((true, true), await EndedAsync(factory, ended));
        Assert.Equal((false, false), await EndedAsync(factory, kept));
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(factory, application, ended)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(factory, stranger, kept)).StatusCode);
        Assert.Equal([(application.ClientId, person.Id, null)], await LogoutNoticesAsync(factory, application, stranger));

        // The person is still signed in to AuthCenter.
        using var browser = factory.CreateClient();
        browser.DefaultRequestHeaders.Authorization = new("Bearer", session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/auth/me")).StatusCode);
        Assert.Null(await InDatabaseAsync(factory, db => db.RefreshTokens.Where(token => token.Id == session.Id).Select(token => token.RevokedAt).SingleAsync()));

        // Reactivating turns the application on, not what was granted before.
        await DataAsync(await ChangeAsync(host, console, organization, "reactivate"));
        Assert.True(await CachedAsActiveAsync(factory, application));
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(factory, application, ended)).StatusCode);
    }

    private static async Task ReadOnlyPanelAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        var reader = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person, (reader, Reader));
        using var panel = await PanelClientAsync(factory, person);
        using var console = await ConsoleAsync(host);
        await DataAsync(await ChangeAsync(host, console, organization, "suspend", $"  {Reason} "));

        var shown = await DataAsync(await panel.GetAsync($"/api/organizations/{organization}"));
        Assert.Equal(("Suspended", Reason), (shown.GetProperty("status").GetString(), shown.GetProperty("statusReason").GetString()));
        Assert.Equal(2, (await DataAsync(await panel.GetAsync($"/api/organizations/{organization}/members"))).GetArrayLength());
        var change = await panel.PutAsJsonAsync($"/api/organizations/{organization}/members/{reader.Id}", new { role = "Administrator" });
        Assert.Equal((HttpStatusCode.Conflict, "ORGANIZATION_SUSPENDED"), (change.StatusCode, await ErrorCodeAsync(change)));
        var close = await CloseAsync(panel, person, organization);
        Assert.Equal((HttpStatusCode.Conflict, "ORGANIZATION_SUSPENDED"), (close.StatusCode, await ErrorCodeAsync(close)));

        await DataAsync(await ChangeAsync(host, console, organization, "reactivate"));
        shown = await DataAsync(await panel.GetAsync($"/api/organizations/{organization}"));
        Assert.Equal(("Active", null), (shown.GetProperty("status").GetString(), shown.GetProperty("statusReason").GetString()));
    }

    private static async Task ReactivateAsync(Host host)
    {
        var factory = host.Factory;
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        var on = await CreateApplicationAsync(factory, organization);
        var off = await CreateApplicationAsync(factory, organization, active: false);
        using var console = await ConsoleAsync(host);
        await AssertInvalidAsync(host, console, organization, "reactivate", "reopen");

        await DataAsync(await ChangeAsync(host, console, organization, "suspend"));
        Assert.Equal((false, true), await StateAsync(factory, on));
        Assert.Equal((false, false), await StateAsync(factory, off));
        await AssertInvalidAsync(host, console, organization, "suspend", "reopen");

        var reactivated = await DataAsync(await ChangeAsync(host, console, organization, "reactivate"));

        Assert.Equal(("Active", null), (reactivated.GetProperty("status").GetString(), reactivated.GetProperty("statusReason").GetString()));
        Assert.Equal((true, false), await StateAsync(factory, on));
        Assert.Equal((false, false), await StateAsync(factory, off));
    }

    private static async Task SuspendRotatedAsync(Host host)
    {
        var factory = host.Factory;
        var (goesOn, signedOut, unknown) = (await CreatePersonAsync(factory), await CreatePersonAsync(factory), await CreatePersonAsync(factory));
        var organization = await CreateOrganizationAsync(factory, goesOn);
        var application = await CreateApplicationAsync(factory, organization);
        var sessions = new List<TestSession>();
        foreach (var person in new[] { goesOn, signedOut, unknown })
        {
            var session = await OpenSessionAsync(factory, person, application);
            await GrantAsync(factory, application, person, session.Id);
            sessions.Add(session);
        }
        // The session keeps the identifier of its first token, whatever becomes of the ones that follow.
        await RotateAsync(factory, sessions[0], family: true, ended: false);
        await RotateAsync(factory, sessions[1], family: true, ended: true);
        // Before families were recorded: how it went on is not known, so it is told.
        await RotateAsync(factory, sessions[2], family: false, ended: true);
        using var console = await ConsoleAsync(host);

        await DataAsync(await ChangeAsync(host, console, organization, "suspend"));

        Assert.Equal(
            new[] { (application.ClientId, goesOn.Id, (Guid?)null), (application.ClientId, unknown.Id, null) }.OrderBy(notice => notice.Item2),
            (await LogoutNoticesAsync(factory, application)).OrderBy(notice => notice.UserId));
    }

    // --- Closing and reopening --------------------------------------------------------------------

    private static async Task CloseAndReopenAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        var reader = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person, (reader, Reader));
        var on = await CreateApplicationAsync(factory, organization);
        var off = await CreateApplicationAsync(factory, organization, active: false);
        var session = await OpenSessionAsync(factory, person, on);
        var grant = await GrantAsync(factory, on, person, session.Id);
        using var panel = await PanelClientAsync(factory, person);
        using var readerPanel = await PanelClientAsync(factory, reader);

        var withoutRole = await CloseAsync(readerPanel, reader, organization);
        Assert.Equal((HttpStatusCode.Forbidden, "ORGANIZATION_ROLE_REQUIRED"), (withoutRole.StatusCode, await ErrorCodeAsync(withoutRole)));
        var withoutProof = await panel.PostAsync($"/api/organizations/{organization}/close", null);
        Assert.Equal((HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED"), (withoutProof.StatusCode, await ErrorCodeAsync(withoutProof)));
        Assert.Equal((true, false), await StateAsync(factory, on));

        Assert.Equal(HttpStatusCode.OK, (await CloseAsync(panel, person, organization)).StatusCode);

        Assert.Equal((false, true), await StateAsync(factory, on));
        Assert.Equal((false, false), await StateAsync(factory, off));
        Assert.Equal((true, true), await EndedAsync(factory, grant));
        Assert.Equal([(on.ClientId, person.Id, null)], await LogoutNoticesAsync(factory, on));
        foreach (var client in new[] { panel, readerPanel })
        {
            Assert.Empty((await DataAsync(await client.GetAsync("/api/organizations"))).GetProperty("organizations").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/organizations/{organization}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await CloseAsync(panel, person, organization)).StatusCode);

        // Only AuthCenter's administrator still sees it.
        using var console = await ConsoleAsync(host);
        Assert.Equal("Closed", (await DataAsync(await console.GetAsync($"{Api}/{organization}"))).GetProperty("status").GetString());
        await AssertInvalidAsync(host, console, organization, "reactivate");

        var reopened = await DataAsync(await ChangeAsync(host, console, organization, "reopen"));

        Assert.Equal(("Active", null), (reopened.GetProperty("status").GetString(), reopened.GetProperty("statusReason").GetString()));
        Assert.Equal((true, false), await StateAsync(factory, on));
        Assert.Equal((false, false), await StateAsync(factory, off));
        Assert.Equal("Active", (await DataAsync(await panel.GetAsync($"/api/organizations/{organization}"))).GetProperty("status").GetString());
    }

    private static async Task SuspendClosedAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person);
        var application = await CreateApplicationAsync(factory, organization);
        using var panel = await PanelClientAsync(factory, person);
        using var console = await ConsoleAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await CloseAsync(panel, person, organization)).StatusCode);
        Assert.True((await DataAsync(await panel.GetAsync("/api/organizations"))).GetProperty("canCreate").GetBoolean());

        await DataAsync(await ChangeAsync(host, console, organization, "suspend"));

        panel.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var refused = await panel.PostAsJsonAsync("/api/organizations", new { name = $"Beta {Guid.NewGuid():N}", acceptedTermsVersion = "2026-12" });
        Assert.Equal((HttpStatusCode.Forbidden, "ORGANIZATION_CREATION_BLOCKED"), (refused.StatusCode, await ErrorCodeAsync(refused)));
        // What closing turned off comes back with the reactivation, which leaves it active.
        Assert.Equal((false, true), await StateAsync(factory, application));
        Assert.Equal("Active", (await DataAsync(await ChangeAsync(host, console, organization, "reactivate"))).GetProperty("status").GetString());
        Assert.Equal((true, false), await StateAsync(factory, application));
    }

    // --- Appointing an administrator --------------------------------------------------------------

    private static async Task AppointAsync(Host host)
    {
        var factory = host.Factory;
        var founder = await CreatePersonAsync(factory);
        var reader = await CreatePersonAsync(factory);
        var newcomer = await CreatePersonAsync(factory);
        var gone = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, founder, (reader, Reader), (gone, Reader));
        var name = await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Name).SingleAsync());
        await SetActiveAsync(factory, gone, false);
        using var console = await ConsoleAsync(host);

        var promoted = await DataAsync(await AppointAsync(host, console, organization, $" {reader.Email.ToUpperInvariant()} "));

        Assert.Equal("Administrator", RoleOf(promoted, reader));
        Assert.Equal(3, promoted.GetProperty("members").GetArrayLength());
        AssertAppointment(await MailAsync(factory, name), reader, name, founder, reader);

        // A suspended one can be staffed too.
        await DataAsync(await ChangeAsync(host, console, organization, "suspend"));
        var added = await DataAsync(await AppointAsync(host, console, organization, newcomer.Email));

        Assert.Equal("Administrator", RoleOf(added, newcomer));
        Assert.Equal("Suspended", added.GetProperty("status").GetString());
        AssertAppointment((await MailAsync(factory, name)).Skip(2), newcomer, name, founder, reader, newcomer);

        var again = await AppointAsync(host, console, organization, newcomer.Email);
        Assert.Equal((HttpStatusCode.Conflict, "USER_ALREADY_ADMINISTRATOR"), (again.StatusCode, await ErrorCodeAsync(again)));
        await SetStatusAsync(factory, organization, OrganizationStatus.Closed);
        var closed = await AppointAsync(host, console, organization, gone.Email);
        Assert.Equal((HttpStatusCode.Conflict, "ORGANIZATION_STATE_INVALID"), (closed.StatusCode, await ErrorCodeAsync(closed)));
        Assert.Equal(5, (await MailAsync(factory, name)).Count);
    }

    private static async Task RefuseIneligibleAsync(Host host)
    {
        var factory = host.Factory;
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        var unconfirmed = await CreatePersonAsync(factory, emailConfirmed: false);
        var inactive = await CreatePersonAsync(factory);
        await SetActiveAsync(factory, inactive, false);
        using var console = await ConsoleAsync(host);
        var answers = new HashSet<string>();

        foreach (var email in new[] { $"nobody-{Guid.NewGuid():N}@example.com", unconfirmed.Email, inactive.Email })
        {
            var response = await AppointAsync(host, console, organization, email);
            Assert.Equal((HttpStatusCode.Conflict, "USER_NOT_ELIGIBLE"), (response.StatusCode, await ErrorCodeAsync(response)));
            answers.Add(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("message").GetString()!);
        }

        // Nothing tells which of them has an account.
        Assert.Single(answers);
        Assert.Equal(1, await InDatabaseAsync(factory, db => db.OrganizationMembers.CountAsync(member => member.OrganizationId == organization)));
        Assert.Empty(await AuditsAsync(factory, organization));
    }

    private static async Task RefuseWithdrawnAsync(Host host)
    {
        var factory = host.Factory;
        var withdrawn = await CreatePersonAsync(factory);
        var throughGroup = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory), (withdrawn, Reader));
        var panel = await InDatabaseAsync(factory, db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync());
        await InDatabaseAsync(factory, async db =>
        {
            var now = DateTime.UtcNow;
            var group = new DirectoryGroup { Id = Guid.NewGuid(), Name = $"Group {Guid.NewGuid():N}", NormalizedName = $"GROUP {Guid.NewGuid():N}", IsActive = true, CreatedAt = now };
            db.DirectoryGroups.Add(group);
            db.GroupApplicationAssignments.Add(new GroupApplicationAssignment { GroupId = group.Id, ApplicationSystemId = panel, CreatedAt = now });
            db.UserGroupMemberships.Add(new UserGroupMembership { GroupId = group.Id, UserId = throughGroup.Id, CreatedAt = now });
            foreach (var person in new[] { withdrawn, throughGroup })
                db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = panel, IsActive = false, CreatedAt = now, RevokedAt = now });
            return await db.SaveChangesAsync();
        });
        using var console = await ConsoleAsync(host);

        var refused = await AppointAsync(host, console, organization, withdrawn.Email);

        Assert.Equal((HttpStatusCode.Conflict, "PANEL_ACCESS_WITHDRAWN"), (refused.StatusCode, await ErrorCodeAsync(refused)));
        Assert.Equal(Reader, await InDatabaseAsync(factory, db => db.OrganizationMembers.Where(member => member.OrganizationId == organization && member.UserId == withdrawn.Id).Select(member => member.Role).SingleAsync()));
        Assert.Empty(await AuditsAsync(factory, organization));

        // Once an administrator gives it back they can be appointed, and so can who has it through a group.
        await InDatabaseAsync(factory, async db =>
        {
            var access = await db.UserApplicationAccesses.SingleAsync(item => item.UserId == withdrawn.Id && item.ApplicationSystemId == panel);
            (access.IsActive, access.RevokedAt) = (true, null);
            return await db.SaveChangesAsync();
        });
        Assert.Equal("Administrator", RoleOf(await DataAsync(await AppointAsync(host, console, organization, withdrawn.Email)), withdrawn));
        Assert.Equal("Administrator", RoleOf(await DataAsync(await AppointAsync(host, console, organization, throughGroup.Email)), throughGroup));
    }

    private static async Task AppointNameWithLinkAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        await InDatabaseAsync(factory, async db =>
        {
            (await db.Users.SingleAsync(item => item.Id == person.Id)).FullName = "Gana en evil.com";
            return await db.SaveChangesAsync();
        });
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        var name = await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Name).SingleAsync());
        using var console = await ConsoleAsync(host);

        await DataAsync(await AppointAsync(host, console, organization, person.Email));

        var mails = await MailAsync(factory, name);
        Assert.Equal(2, mails.Count);
        Assert.All(mails, mail => Assert.Equal($"El administrador de AuthCenter nombró un nuevo administrador de la empresa «{name}».", mail.Secret));
    }

    /// <summary>What the panel tells whoever cannot confirm their identity because the account has no password.</summary>
    [Fact]
    public async Task AnAccountWithoutPassword_GetsOneFromAnInvitation_NotFromTheRecoveryLink()
    {
        var factory = InMemory.Factory;
        var person = await CreatePersonAsync(factory);
        await InDatabaseAsync(factory, async db =>
        {
            var user = await db.Users.SingleAsync(item => item.Id == person.Id);
            (user.HasLocalPassword, user.PasswordHash) = (false, null);
            return await db.SaveChangesAsync();
        });
        using var panel = await PanelClientAsync(factory, person);
        var refused = await panel.PostAsJsonAsync("/api/auth/reauth/password", new { password = person.Password, purpose = ClosePurpose });
        Assert.Equal("INVALID_REAUTHENTICATION", await ErrorCodeAsync(refused));

        async Task<OutboxMail[]> MailsAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.ToEmail == person.Email).ToArray();
        }
        using var anyone = factory.CreateClient();
        Assert.True((await anyone.PostAsJsonAsync("/api/auth/forgot-password", new { email = person.Email, applicationCode = DomainConstants.SystemCodes.Organizations })).IsSuccessStatusCode);
        Assert.Empty(await MailsAsync());

        using var console = await ConsoleAsync(InMemory);
        var application = await InDatabaseAsync(factory, db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync());
        await DataAsync(await console.PostAsJsonAsync("/api/users/invitations", new { fullName = person.FullName, email = person.Email, applicationSystemId = application, roleIds = Array.Empty<Guid>() }));
        var invitation = Assert.Single(await MailsAsync());
        Assert.True((await anyone.PostAsJsonAsync("/api/auth/reset-password", new { email = person.Email, token = invitation.Secret, newPassword = person.Password })).IsSuccessStatusCode);

        using var again = await PanelClientAsync(factory, person);
        await DataAsync(await again.PostAsJsonAsync("/api/auth/reauth/password", new { password = person.Password, purpose = ClosePurpose }));
    }

    [Fact]
    public async Task AppointAdministrator_IsNotUndoneByAFailedEmail()
    {
        await using var factory = hosts.SwitchedOn.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IEmailService>(_ => DispatchProxy.Create<IEmailService, Unavailable>()))));
        var host = InMemory with { Factory = factory };
        var person = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        using var console = await ConsoleAsync(host);

        Assert.Equal("Administrator", RoleOf(await DataAsync(await AppointAsync(host, console, organization, person.Email)), person));
    }

    /// <summary>A message that cannot be saved must not stay in the way of the next ones.</summary>
    [Fact]
    public async Task AppointAdministrator_AFailedEmail_DoesNotStopTheOthers()
    {
        await using var factory = hosts.SwitchedOn.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddScoped<OutboxEmailService>();
            services.Replace(ServiceDescriptor.Scoped(provider =>
            {
                var email = DispatchProxy.Create<IEmailService, FirstCannotBeSaved>();
                var proxy = (FirstCannotBeSaved)(object)email;
                proxy.Database = provider.GetRequiredService<AuthCenterDbContext>();
                proxy.Outbox = provider.GetRequiredService<OutboxEmailService>();
                return email;
            }));
        }));
        var host = InMemory with { Factory = factory };
        var person = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory), (await CreatePersonAsync(factory), Reader));
        var name = await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Name).SingleAsync());
        using var console = await ConsoleAsync(host);

        await DataAsync(await AppointAsync(host, console, organization, person.Email));

        Assert.Equal(2, (await MailAsync(factory, name)).Select(mail => mail.ToEmail).Distinct().Count());
    }

    /// <summary>The outbox, except that the first message of the request breaks a rule of the database.</summary>
    public class FirstCannotBeSaved : DispatchProxy
    {
        private bool _failed;

        public AuthCenterDbContext Database { get; set; } = null!;
        public IEmailService Outbox { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_failed)
                return targetMethod!.Invoke(Outbox, args);
            _failed = true;
            Database.OutboxMessages.Add(new OutboxMessage { Id = Guid.NewGuid(), Type = "email.v1", ProtectedPayload = null!, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow });
            return Database.SaveChangesAsync();
        }
    }

    /// <summary>A service that fails whatever it is asked.</summary>
    public class Unavailable : DispatchProxy
    {
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException("Unavailable.");
    }

    // --- The console's list -----------------------------------------------------------------------

    private static async Task WithdrawnAdministratorAsync(Host host)
    {
        var factory = host.Factory;
        var withdrawn = await CreatePersonAsync(factory);
        // Never opened the panel, but may: nothing was withdrawn from them.
        var newcomer = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, withdrawn, (newcomer, Reader));
        await SetPanelAccessAsync(factory, withdrawn, active: false);
        using var console = await ConsoleAsync(host);
        async Task<bool> HasAdministratorAsync()
        {
            var shown = (await DataAsync(await console.GetAsync($"{Api}/{organization}"))).GetProperty("hasAdministrator").GetBoolean();
            var listed = (await DataAsync(await console.GetAsync($"{Api}?search={newcomer.Email}&withoutAdministrator={!shown}"))).GetProperty("items").EnumerateArray();
            Assert.Equal((organization, shown), (Assert.Single(listed).GetProperty("id").GetGuid(), listed.First().GetProperty("hasAdministrator").GetBoolean()));
            return shown;
        }

        Assert.False(await HasAdministratorAsync());
        // What is missing is the panel, not the role they already have.
        Assert.Equal("PANEL_ACCESS_WITHDRAWN", await ErrorCodeAsync(await AppointAsync(host, console, organization, withdrawn.Email)));

        await GivePanelThroughGroupAsync(factory, withdrawn);
        Assert.True(await HasAdministratorAsync());
        await InDatabaseAsync(factory, async db =>
        {
            db.UserGroupMemberships.RemoveRange(await db.UserGroupMemberships.Where(item => item.UserId == withdrawn.Id).ToListAsync());
            return await db.SaveChangesAsync();
        });
        Assert.False(await HasAdministratorAsync());

        Assert.Equal("Administrator", RoleOf(await DataAsync(await AppointAsync(host, console, organization, newcomer.Email)), newcomer));
        Assert.True(await HasAdministratorAsync());
    }

    private static async Task WithoutAdministratorAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        var reader = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person, (reader, Reader));
        var staffed = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory), (reader, Reader));
        await CreateApplicationAsync(factory, organization);
        var name = await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Name).SingleAsync());
        using var console = await ConsoleAsync(host);
        async Task<Guid[]> FindAsync(string query) => (await DataAsync(await console.GetAsync($"{Api}?{query}")))
            .GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Order().ToArray();
        Guid[] both = [.. new[] { organization, staffed }.Order()];

        // By the name, or by the email of any member.
        var item = Assert.Single((await DataAsync(await console.GetAsync($"{Api}?search={Uri.EscapeDataString(name[5..])}"))).GetProperty("items").EnumerateArray());
        Assert.Equal((organization, name, "Active", true, 2, 1), (
            item.GetProperty("id").GetGuid(), item.GetProperty("name").GetString(), item.GetProperty("status").GetString(),
            item.GetProperty("hasAdministrator").GetBoolean(), item.GetProperty("memberCount").GetInt32(), item.GetProperty("applicationCount").GetInt32()));
        Assert.Equal(both, await FindAsync($"search={reader.Email}"));
        Assert.Empty(await FindAsync($"search={reader.Email}&withoutAdministrator=true"));

        Assert.Equal(HttpStatusCode.OK, (await console.PatchAsync($"/api/users/{person.Id}/deactivate", null)).StatusCode);

        Assert.Equal([organization], await FindAsync($"search={reader.Email}&withoutAdministrator=true"));
        Assert.Equal([staffed], await FindAsync($"search={reader.Email}&withoutAdministrator=false"));
        var detail = await DataAsync(await console.GetAsync($"{Api}/{organization}"));
        Assert.False(detail.GetProperty("hasAdministrator").GetBoolean());
        Assert.Equal("2026-12", detail.GetProperty("acceptedTermsVersion").GetString());
        Assert.False(MemberOf(detail, person).GetProperty("isActive").GetBoolean());

        await DataAsync(await ChangeAsync(host, console, staffed, "suspend"));
        Assert.Equal([staffed], await FindAsync($"search={reader.Email}&status=Suspended"));
        Assert.Equal([organization], await FindAsync($"search={reader.Email}&status=active"));
        Assert.Empty(await FindAsync($"search={reader.Email}&status=Unknown"));
        var page = await DataAsync(await console.GetAsync($"{Api}?search={reader.Email}&page=2&pageSize=1"));
        Assert.Equal((1, 2, 2, 1), (page.GetProperty("items").GetArrayLength(), page.GetProperty("totalCount").GetInt32(), page.GetProperty("page").GetInt32(), page.GetProperty("pageSize").GetInt32()));
        Assert.Equal(HttpStatusCode.NotFound, (await console.GetAsync($"{Api}/{Guid.NewGuid()}")).StatusCode);
    }

    private static async Task FilterListsAsync(Host host)
    {
        var factory = host.Factory;
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        var name = await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Name).SingleAsync());
        var application = await CreateApplicationAsync(factory, organization);
        await CreateApplicationAsync(factory, await CreateOrganizationAsync(factory, await CreatePersonAsync(factory)));
        var ours = await CreateApplicationAsync(factory, organizationId: null);
        using var console = await ConsoleAsync(host);

        var listed = await OnlyAsync($"/api/applications?organizationId={organization}");
        Assert.Equal((application.Id, organization, name), (listed.GetProperty("id").GetGuid(), listed.GetProperty("organizationId").GetGuid(), listed.GetProperty("organizationName").GetString()));
        var client = await OnlyAsync($"/api/oauth/clients?organizationId={organization}");
        Assert.Equal((application.ClientId, organization, name), (client.GetProperty("clientId").GetString(), client.GetProperty("organizationId").GetGuid(), client.GetProperty("organizationName").GetString()));

        // Each on its own says the same, and an internal one belongs to nobody.
        foreach (var (path, expectedId, expectedName) in new (string, Guid?, string?)[]
        {
            ($"/api/applications/{application.Id}", organization, name), ($"/api/oauth/clients/{application.ClientId}", organization, name),
            ($"/api/applications/{ours.Id}", null, null), ($"/api/oauth/clients/{ours.ClientId}", null, null)
        })
        {
            var shown = await DataAsync(await console.GetAsync(path));
            Assert.Equal((expectedId?.ToString(), expectedName), (shown.GetProperty("organizationId").GetString(), shown.GetProperty("organizationName").GetString()));
        }

        async Task<JsonElement> OnlyAsync(string path)
        {
            var page = await DataAsync(await console.GetAsync(path));
            Assert.Equal(1, page.GetProperty("totalCount").GetInt32());
            return Assert.Single(page.GetProperty("items").EnumerateArray());
        }
    }

    private static async Task DomainsAndProductionAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person);
        var stranger = await CreateOrganizationAsync(factory, person);
        var (promoted, testing) = (await CreateApplicationAsync(factory, organization), await CreateApplicationAsync(factory, organization));
        var now = DateTime.UtcNow;
        var (proven, lost, missedAt, production) = (now.AddDays(-30), now.AddDays(-2), now.AddDays(-1), now.AddDays(-20));
        await InDatabaseAsync(factory, async db =>
        {
            db.OrganizationDomains.AddRange(
                Domain(organization, "waiting.example", null, null),
                Domain(organization, "lost.example", proven, lost),
                Domain(organization, "proven.example", proven, null),
                Domain(organization, "missed.example", proven, null, missedAt),
                Domain(stranger, "stranger.example", proven, null));
            (await db.ApplicationSystems.SingleAsync(item => item.Id == promoted.Id)).ProductionAt = production;
            return await db.SaveChangesAsync();
        });
        using var console = await ConsoleAsync(host);

        var detail = await DataAsync(await console.GetAsync($"{Api}/{organization}"));

        Assert.Equal(
            [("lost.example", "Lost", proven, lost, null), ("missed.example", "Verified", proven, null, missedAt.AddDays(14)), ("proven.example", "Verified", proven, null, null), ("waiting.example", "Pending", null, null, null)],
            detail.GetProperty("domains").EnumerateArray().Select(domain =>
                (domain.GetProperty("name").GetString()!, domain.GetProperty("state").GetString()!, DateOf(domain, "verifiedAt"), DateOf(domain, "lostAt"), DateOf(domain, "losesOn"))));
        Assert.Equal(
            new[] { (promoted.Id, (DateTime?)production), (testing.Id, null) }.OrderBy(item => item.Item1),
            detail.GetProperty("applications").EnumerateArray().Select(application => (application.GetProperty("id").GetGuid(), DateOf(application, "productionAt"))).OrderBy(item => item.Item1));

        static OrganizationDomain Domain(Guid organization, string name, DateTime? verifiedAt, DateTime? lostAt, DateTime? missedAt = null) => new()
        {
            Id = Guid.NewGuid(), OrganizationId = organization, Name = name, Token = Guid.NewGuid().ToString("N"), CreatedAt = DateTime.UtcNow, VerifiedAt = verifiedAt, LostAt = lostAt,
            FailedChecks = missedAt is null ? 0 : 1, AnsweredAt = missedAt, NextCheckAt = missedAt?.AddDays(7)
        };

        // Without the "Z", browsers would take it for local time.
        static DateTime? DateOf(JsonElement item, string property)
        {
            if (item.GetProperty(property).GetString() is not { } text)
                return null;
            Assert.EndsWith("Z", text);
            return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture).UtcDateTime;
        }
    }

    // --- What every change needs and leaves -------------------------------------------------------

    private static async Task RequirementsAsync(Host host)
    {
        var factory = host.Factory;
        var candidate = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        var auditor = await CreatePersonAsync(factory);
        await GiveAdminRoleAsync(factory, auditor);
        using var console = await ConsoleAsync(host);
        using var limited = await PanelClientAsync(factory, auditor, DomainConstants.SystemCodes.AuthCenter);

        foreach (var action in new[] { "suspend", "reactivate", "reopen", "administrators" })
        {
            var path = $"{Api}/{organization}/{action}";
            foreach (var body in new object[]
            {
                new { email = candidate.Email }, new { email = candidate.Email, reason = "" }, new { email = candidate.Email, reason = "   " },
                new { email = candidate.Email, reason = new string('x', 501) }
            })
            {
                var invalid = await console.PostAsJsonAsync(path, body);
                Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION_FAILED"), (invalid.StatusCode, await ErrorCodeAsync(invalid)));
            }
            var unproved = await console.PostAsJsonAsync(path, new { email = candidate.Email, reason = Reason });
            Assert.Equal((HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED"), (unproved.StatusCode, await ErrorCodeAsync(unproved)));

            // AuthCenter's Admin role does not include organizations, whatever it proves.
            await limited.AddReauthenticationProofAsync(auditor.Password, ChangePurpose);
            Assert.Equal(HttpStatusCode.Forbidden, (await limited.PostAsJsonAsync(path, new { email = candidate.Email, reason = Reason })).StatusCode);

            await console.AddReauthenticationProofAsync(host.AdminPassword, ChangePurpose);
            var unknown = await console.PostAsJsonAsync($"{Api}/{Guid.NewGuid()}/{action}", new { email = candidate.Email, reason = Reason });
            Assert.Equal((HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND"), (unknown.StatusCode, await ErrorCodeAsync(unknown)));
        }
        foreach (var email in new[] { "", "not an address" })
        {
            var invalid = await console.PostAsJsonAsync($"{Api}/{organization}/administrators", new { email, reason = Reason });
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION_FAILED"), (invalid.StatusCode, await ErrorCodeAsync(invalid)));
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await limited.GetAsync(Api)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await limited.GetAsync($"{Api}/{organization}")).StatusCode);
        Assert.Equal(OrganizationStatus.Active, await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Status).SingleAsync()));
        Assert.Empty(await AuditsAsync(factory, organization));

        await DataAsync(await ChangeAsync(host, console, organization, "suspend", new string('x', 500)));
    }

    private static async Task AuditAsync(Host host)
    {
        var factory = host.Factory;
        var person = await CreatePersonAsync(factory);
        var candidate = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person);
        var application = await CreateApplicationAsync(factory, organization);
        var admin = await InDatabaseAsync(factory, db => db.Users.Where(user => user.Email == host.AdminEmail).Select(user => user.Id).SingleAsync());
        using var panel = await PanelClientAsync(factory, person);
        using var console = await ConsoleAsync(host);

        await DataAsync(await ChangeAsync(host, console, organization, "suspend", "First reason"));
        await DataAsync(await ChangeAsync(host, console, organization, "reactivate", "Second reason"));
        Assert.Equal(HttpStatusCode.OK, (await CloseAsync(panel, person, organization)).StatusCode);
        await DataAsync(await ChangeAsync(host, console, organization, "reopen", "Third reason"));
        await DataAsync(await AppointAsync(host, console, organization, candidate.Email, "Fourth reason"));

        var audits = await AuditsAsync(factory, organization);
        Assert.Equal(
            [
                ("ORGANIZATION_SUSPENDED", admin, "First reason"), ("ORGANIZATION_REACTIVATED", admin, "Second reason"), ("ORGANIZATION_CLOSED", person.Id, null),
                ("ORGANIZATION_REOPENED", admin, "Third reason"), ("ORGANIZATION_ADMINISTRATOR_APPOINTED", admin, "Fourth reason")
            ],
            audits.Select(audit => (audit.Action, audit.UserId!.Value, Metadata(audit).GetProperty("reason").GetString())));
        Assert.All(audits.Take(4), audit =>
        {
            Assert.Equal((nameof(Organization), organization.ToString()), (audit.EntityName, audit.EntityId));
            Assert.Equal(application.Code, Assert.Single(Metadata(audit).GetProperty("applications").EnumerateArray()).GetString());
        });
        Assert.Equal(candidate.Id, Metadata(audits[4]).GetProperty("userId").GetGuid());

        static JsonElement Metadata(AuditLog audit) => JsonDocument.Parse(audit.MetadataJson!).RootElement;
    }

    // --- At the same time, on SQL Server ----------------------------------------------------------

    [RelationalFact]
    public async Task SuspendingAndClosingAtOnce_EndsSuspended_AndLosesNoApplication()
    {
        var factory = SqlServer.Factory;
        using var console = await ConsoleAsync(SqlServer);
        for (var round = 0; round < 5; round++)
        {
            var person = await CreatePersonAsync(factory);
            var organization = await CreateOrganizationAsync(factory, person);
            var application = await CreateApplicationAsync(factory, organization);
            using var panel = await PanelClientAsync(factory, person);
            await panel.AddReauthenticationProofAsync(person.Password, ClosePurpose);
            await console.AddReauthenticationProofAsync(SqlServer.AdminPassword, ChangePurpose);

            var close = panel.PostAsync($"/api/organizations/{organization}/close", null);
            var suspend = console.PostAsJsonAsync($"{Api}/{organization}/suspend", new { reason = Reason });
            await Task.WhenAll(close, suspend);

            Assert.Equal("Suspended", (await DataAsync(await suspend)).GetProperty("status").GetString());
            Assert.True((await close).StatusCode == HttpStatusCode.OK || await ErrorCodeAsync(await close) == "ORGANIZATION_SUSPENDED");
            Assert.Equal((false, true), await StateAsync(factory, application));
            await DataAsync(await ChangeAsync(SqlServer, console, organization, "reactivate"));
            Assert.Equal((true, false), await StateAsync(factory, application));
        }
    }

    [RelationalFact]
    public async Task Suspending_ChangesNothing_IfItCannotEndTheGrants()
    {
        var factory = SqlServer.Factory;
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        var application = await CreateApplicationAsync(factory, organization);
        await using var scope = factory.Services.CreateAsyncScope();
        var changes = ActivatorUtilities.CreateInstance<OrganizationStatusChanges>(scope.ServiceProvider, DispatchProxy.Create<IRefreshTokenService, Unavailable>());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            changes.ApplyAsync(organization, OrganizationStatusChange.Suspension, actorId: null, Reason, authorizeAsync: null, CancellationToken.None));

        Assert.Equal((true, false), await StateAsync(factory, application));
        Assert.Equal(OrganizationStatus.Active, await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Status).SingleAsync()));
        Assert.Empty(await AuditsAsync(factory, organization));
    }

    /// <summary>
    /// Revoking reads the tokens in the order of their ids. While it waits for the one being rotated,
    /// the replacement appears behind it.
    /// </summary>
    [RelationalFact]
    public async Task EndingTheGrants_AlsoEndsAReplacementThatAppearsBehindIt()
    {
        var factory = SqlServer.Factory;
        var person = await CreatePersonAsync(factory);
        var application = await CreateApplicationAsync(factory, await CreateOrganizationAsync(factory, person));
        var family = Guid.NewGuid();
        // SQL Server orders them by the last group first.
        RefreshToken Token(string lastGroup, bool revoked = false) => new()
        {
            Id = Guid.Parse($"{Guid.NewGuid().ToString()[..24]}{lastGroup}"), UserId = person.Id, ApplicationCode = application.Code, TokenHash = Guid.NewGuid().ToString("N"),
            OAuthClientId = application.ClientId, TokenFamilyId = family, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1),
            RevokedAt = revoked ? DateTime.UtcNow : null
        };
        await using var strategy = factory.Services.CreateAsyncScope();

        // Tried again from the start after a transient fault: with contexts of its own, and without what the attempt before left.
        await strategy.ServiceProvider.GetRequiredService<AuthCenterDbContext>().Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var revoking = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            await db.RefreshTokens.Where(token => token.OAuthClientId == application.ClientId).ExecuteDeleteAsync();
            var rotated = Token("ffffffffffff");
            // Older ones between both, which it has already passed when it waits.
            db.RefreshTokens.AddRange([rotated, .. Enumerable.Range(0, 5).Select(index => Token($"88888888888{index}", revoked: true))]);
            await db.SaveChangesAsync();

            Task? revocation = null;
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await db.RefreshTokens.Where(token => token.Id == rotated.Id).ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAt, DateTime.UtcNow));
                revocation = revoking.ServiceProvider.GetRequiredService<IRefreshTokenService>().RevokeApplicationGrantsAsync(application.Id);
                Assert.NotSame(revocation, await Task.WhenAny(revocation, Task.Delay(TimeSpan.FromSeconds(3))));
                db.RefreshTokens.Add(Token("000000000000"));
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            finally
            {
                // Once the transaction is over, which it waits for.
                if (revocation is not null)
                    await revocation;
            }
        });

        Assert.Equal((7, 0), await InDatabaseAsync(factory, async stored => (
            await stored.RefreshTokens.CountAsync(token => token.OAuthClientId == application.ClientId),
            await stored.RefreshTokens.CountAsync(token => token.OAuthClientId == application.ClientId && token.RevokedAt == null))));
    }

    /// <summary>Deleting an account takes the person's lock and then the organization's; the other order would deadlock with it.</summary>
    [RelationalFact]
    public async Task Appointing_WaitsForThePerson_BeforeItLocksTheOrganization()
    {
        var factory = SqlServer.Factory;
        var person = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, await CreatePersonAsync(factory));
        using var console = await ConsoleAsync(SqlServer);
        await console.AddReauthenticationProofAsync(SqlServer.AdminPassword, ChangePurpose);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();

        var response = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await OrganizationLock.AcquireForPersonAsync(db, person.Id);
            var appointment = console.PostAsJsonAsync($"{Api}/{organization}/administrators", new { email = person.Email, reason = Reason });
            Assert.NotSame(appointment, await Task.WhenAny(appointment, Task.Delay(TimeSpan.FromSeconds(3))));
            await OrganizationLock.AcquireAsync(db, organization).WaitAsync(TimeSpan.FromSeconds(10));
            // What it knew about the person before it waited no longer holds.
            await db.Users.Where(user => user.Id == person.Id).ExecuteUpdateAsync(setters => setters.SetProperty(user => user.IsActive, false));
            await transaction.CommitAsync();
            return await appointment;
        });

        Assert.Equal("USER_NOT_ELIGIBLE", await ErrorCodeAsync(response));
    }

    // --- Requests ---------------------------------------------------------------------------------

    private static async Task<HttpClient> ConsoleAsync(Host host)
    {
        var admin = await InDatabaseAsync(host.Factory, db => db.Users.AsNoTracking().SingleAsync(user => user.Email == host.AdminEmail));
        return await PanelClientAsync(host.Factory, new OrganizationPerson(admin.Id, admin.FullName, host.AdminEmail, host.AdminPassword), DomainConstants.SystemCodes.AuthCenter);
    }

    private static async Task<HttpResponseMessage> ChangeAsync(Host host, HttpClient console, Guid organization, string action, string reason = Reason)
    {
        await console.AddReauthenticationProofAsync(host.AdminPassword, ChangePurpose);
        return await console.PostAsJsonAsync($"{Api}/{organization}/{action}", new { reason });
    }

    private static async Task<HttpResponseMessage> AppointAsync(Host host, HttpClient console, Guid organization, string email, string reason = Reason)
    {
        await console.AddReauthenticationProofAsync(host.AdminPassword, ChangePurpose);
        return await console.PostAsJsonAsync($"{Api}/{organization}/administrators", new { email, reason });
    }

    private static async Task<HttpResponseMessage> CloseAsync(HttpClient panel, OrganizationPerson person, Guid organization)
    {
        await panel.AddReauthenticationProofAsync(person.Password, ClosePurpose);
        return await panel.PostAsync($"/api/organizations/{organization}/close", null);
    }

    private static async Task AssertInvalidAsync(Host host, HttpClient console, Guid organization, params string[] actions)
    {
        foreach (var action in actions)
        {
            var response = await ChangeAsync(host, console, organization, action);
            Assert.Equal((HttpStatusCode.Conflict, "ORGANIZATION_STATE_INVALID"), (response.StatusCode, await ErrorCodeAsync(response)));
        }
    }

    private static JsonElement MemberOf(JsonElement detail, OrganizationPerson person) =>
        detail.GetProperty("members").EnumerateArray().Single(member => member.GetProperty("userId").GetGuid() == person.Id);

    private static string? RoleOf(JsonElement detail, OrganizationPerson person) => MemberOf(detail, person).GetProperty("role").GetString();

    // --- Applications, sessions and grants --------------------------------------------------------

    private sealed record TestApplication(Guid Id, string Code, string Name, Guid ClientRowId, string ClientId);
    private sealed record TestSession(Guid Id, string AccessToken);
    private sealed record TestGrant(string RefreshToken, Guid RefreshTokenId, Guid CodeId);

    private static async Task<TestApplication> CreateApplicationAsync(WebApplicationFactory<Program> factory, Guid? organizationId, bool active = true)
    {
        var unique = Guid.NewGuid().ToString("N");
        var application = new TestApplication(Guid.NewGuid(), $"X{unique[..12]}".ToUpperInvariant(), $"App {unique}", Guid.NewGuid(), $"client-{unique}");
        await InDatabaseAsync(factory, db =>
        {
            var now = DateTime.UtcNow;
            db.AddRange(
                new ApplicationSystem { Id = application.Id, Code = application.Code, Name = application.Name, OrganizationId = organizationId, IsActive = active, CreatedAt = now },
                new ApplicationRegistrationSettings { Id = Guid.NewGuid(), ApplicationSystemId = application.Id, AllowPasswordLogin = true, CreatedAt = now },
                new OAuthClient
                {
                    Id = application.ClientRowId, ApplicationSystemId = application.Id, ClientId = application.ClientId, DisplayName = "Client", ClientType = OAuthClientType.Public,
                    RedirectUrisJson = "[\"https://app.example.test/callback\"]", AllowedScopesJson = "[\"openid\",\"offline_access\"]", GrantTypesJson = "[\"authorization_code\",\"refresh_token\"]",
                    LoginUrl = "https://app.example.test/login", BackchannelLogoutUri = "https://app.example.test/logout", CreatedAt = now
                });
            return db.SaveChangesAsync();
        });
        return application;
    }

    private static async Task<TestSession> OpenSessionAsync(WebApplicationFactory<Program> factory, OrganizationPerson person, TestApplication application)
    {
        var issued = await IssueSessionAsync(factory, person, application.Code);
        var hash = Hash(factory, issued.RefreshToken);
        return new TestSession(await InDatabaseAsync(factory, db => db.RefreshTokens.Where(token => token.TokenHash == hash).Select(token => token.Id).SingleAsync()), issued.AccessToken);
    }

    /// <summary>Replaces the token of the session twice, as refreshing it does; when ended, the last one is revoked too.</summary>
    private static Task RotateAsync(WebApplicationFactory<Program> factory, TestSession session, bool family, bool ended) => InDatabaseAsync(factory, async db =>
    {
        var now = DateTime.UtcNow;
        var first = await db.RefreshTokens.SingleAsync(token => token.Id == session.Id);
        var hashes = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
        (first.RevokedAt, first.ReplacedByTokenHash) = (now, hashes[0]);
        for (var i = 0; i < hashes.Length; i++)
        {
            var last = i == hashes.Length - 1;
            db.Add(new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = first.UserId, ApplicationCode = first.ApplicationCode, TokenHash = hashes[i], TokenFamilyId = family ? first.Id : null, SessionId = first.SessionId,
                CreatedAt = now, ExpiresAt = now.AddDays(1), AbsoluteExpiresAt = now.AddDays(1), RevokedAt = !last || ended ? now : null, ReplacedByTokenHash = last ? null : hashes[i + 1]
            });
        }
        return await db.SaveChangesAsync();
    });

    /// <summary>What a client holds after signing the person in through the session, and a code it has not redeemed yet.</summary>
    private static async Task<TestGrant> GrantAsync(WebApplicationFactory<Program> factory, TestApplication application, OrganizationPerson person, Guid sessionId)
    {
        var grant = new TestGrant(Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)), Guid.NewGuid(), Guid.NewGuid());
        var hash = Hash(factory, grant.RefreshToken);
        await InDatabaseAsync(factory, async db =>
        {
            var now = DateTime.UtcNow;
            if (!await db.UserApplicationAccesses.AnyAsync(access => access.UserId == person.Id && access.ApplicationSystemId == application.Id))
                db.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = application.Id, IsActive = true, CreatedAt = now });
            db.AddRange(
                new SingleSignOnSessionClient { SessionId = sessionId, OAuthClientId = application.ClientRowId, UserId = person.Id, CreatedAt = now, LastIssuedAt = now },
                new RefreshToken
                {
                    Id = grant.RefreshTokenId, UserId = person.Id, ApplicationCode = application.Code, TokenHash = hash, OAuthClientId = application.ClientId, GrantedScopes = "openid offline_access",
                    TokenFamilyId = Guid.NewGuid(), SessionId = sessionId, CreatedAt = now, ExpiresAt = now.AddDays(1), AbsoluteExpiresAt = now.AddDays(1)
                },
                new OAuthAuthorizationCode
                {
                    Id = grant.CodeId, CodeHash = Guid.NewGuid().ToString("N"), OAuthClientId = application.ClientRowId, UserId = person.Id, RedirectUri = "https://app.example.test/callback",
                    ScopesJson = "[\"openid\"]", SessionId = sessionId, CreatedAt = now, ExpiresAt = now.AddMinutes(5)
                });
            return await db.SaveChangesAsync();
        });
        return grant;
    }

    private static string Hash(WebApplicationFactory<Program> factory, string token)
    {
        using var scope = factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ITokenService>().HashToken(token);
    }

    private static async Task<HttpResponseMessage> RefreshAsync(WebApplicationFactory<Program> factory, TestApplication application, TestGrant grant)
    {
        using var client = factory.CreateClient();
        return await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = application.ClientId,
            ["refresh_token"] = grant.RefreshToken
        }));
    }

    /// <summary>Whether the refresh token was revoked, and whether the code can no longer be redeemed.</summary>
    private static Task<(bool Token, bool Code)> EndedAsync(WebApplicationFactory<Program> factory, TestGrant grant) => InDatabaseAsync(factory, async db => (
        await db.RefreshTokens.AnyAsync(token => token.Id == grant.RefreshTokenId && token.RevokedAt != null),
        await db.OAuthAuthorizationCodes.AnyAsync(code => code.Id == grant.CodeId && code.IsUsed)));

    private static async Task<(bool IsActive, bool WithOrganization)> StateAsync(WebApplicationFactory<Program> factory, TestApplication application)
    {
        var stored = await InDatabaseAsync(factory, db => db.ApplicationSystems.AsNoTracking().SingleAsync(item => item.Id == application.Id));
        return (stored.IsActive, stored.DeactivatedWithOrganization);
    }

    /// <summary>What signing in to the application reads, which is kept in memory for some minutes.</summary>
    private static async Task<bool> CachedAsActiveAsync(WebApplicationFactory<Program> factory, TestApplication application)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IApplicationService>().GetByCodeWithSettingsAsync(application.Code))!.IsActive;
    }

    /// <summary>Without a session, the notice is of the person.</summary>
    private static async Task<List<(string ClientId, Guid UserId, Guid? SessionId)>> LogoutNoticesAsync(WebApplicationFactory<Program> factory, params TestApplication[] applications)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var queue = scope.ServiceProvider.GetRequiredService<BackchannelLogoutQueue>();
        var messages = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().OutboxMessages.AsNoTracking()
            .Where(message => message.Type.StartsWith(BackchannelLogoutQueue.OrganizationMessageTypePrefix)).ToListAsync();
        return messages.Select(queue.Read).Where(notice => applications.Any(application => application.ClientId == notice.ClientId))
            .Select(notice => (notice.ClientId, notice.UserId, notice.EndedSessionId)).ToList();
    }

    // --- People, emails and audit -----------------------------------------------------------------

    private static Task SetActiveAsync(WebApplicationFactory<Program> factory, OrganizationPerson person, bool active) => InDatabaseAsync(factory, async db =>
    {
        (await db.Users.SingleAsync(item => item.Id == person.Id)).IsActive = active;
        return await db.SaveChangesAsync();
    });

    private static Task GiveAdminRoleAsync(WebApplicationFactory<Program> factory, OrganizationPerson person) => InDatabaseAsync(factory, async db =>
    {
        var role = await db.Roles.SingleAsync(item => item.Name == $"{DomainConstants.SystemCodes.AuthCenter}:{DomainConstants.Roles.Admin}");
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = person.Id, RoleId = role.Id });
        return await db.SaveChangesAsync();
    });

    /// <summary>The emails about this organization, in the order they were queued.</summary>
    private static async Task<List<OutboxMail>> MailAsync(WebApplicationFactory<Program> factory, string organizationName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.Kind == "notification" && mail.Secret.Contains(organizationName)).ToList();
    }

    private static void AssertAppointment(IEnumerable<OutboxMail> mails, OrganizationPerson appointed, string organizationName, params OrganizationPerson[] team)
    {
        var sent = mails.ToList();
        Assert.Equal(team.Select(person => person.Email).Order(), sent.Select(mail => mail.ToEmail).Order());
        Assert.All(sent, mail =>
        {
            Assert.Contains(appointed.FullName, mail.Secret);
            Assert.Contains(organizationName, mail.Secret);
            Assert.Contains("El administrador de AuthCenter", mail.Secret);
            Assert.EndsWith("/empresas/", mail.ActionUrl);
            Assert.Equal(EmailLanguage.Spanish, mail.Language);
        });
    }

    private static Task<List<AuditLog>> AuditsAsync(WebApplicationFactory<Program> factory, Guid organization) => InDatabaseAsync(factory, db =>
        db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == organization).OrderBy(item => item.CreatedAt).ToListAsync());
}
