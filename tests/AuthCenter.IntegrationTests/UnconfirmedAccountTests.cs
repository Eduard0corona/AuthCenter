using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// The invited address has an account that nobody confirmed: perhaps of whoever has the address, perhaps
/// of somebody who took it before. What the link of an invitation does with it.
/// </summary>
public sealed class UnconfirmedAccountTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Panel = DomainConstants.SystemCodes.Organizations;

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- What the stranger loses ---------------------------------------------------------------

    [Fact] public Task ItIsTakenBack() => CheckTakenBackAsync(On, passkey: null);

    [RelationalFact]
    public async Task ItIsTakenBack_WithItsPasskeys_OnSqlServer()
    {
        using var passkey = new TestPasskey();
        await CheckTakenBackAsync(hosts.SqlServer, passkey);
    }

    /// <summary>Somebody created it with the address of another person, set up everything that they could, and waits.</summary>
    private static async Task CheckTakenBackAsync(WebApplicationFactory<Program> host, TestPasskey? passkey)
    {
        using var company = await CompanyAsync(host);
        var stranger = await CreatePersonAsync(host, emailConfirmed: false);
        var app = await InternalAsync(host);
        var strict = await InternalAsync(host);
        await ConfigureAsync(strict, settings => settings.RequireMfa = true);
        foreach (var given in new[] { app, strict })
            await GiveAccessAsync(stranger, given);
        // What registering there gives to anybody.
        var role = await AddRoleAsync(app);
        await ConfigureAsync(app, settings => settings.DefaultRoleId = role);
        await InDatabaseAsync(host, db =>
        {
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = stranger.Id, RoleId = role });
            return db.SaveChangesAsync();
        });
        using var strangers = BrowserOf(host);
        using var api = BrowserOf(host);
        // A sign-in left where it would set up a second factor, and another one that finished.
        var halfway = await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/login", Login(stranger, strict)));
        var enrollmentToken = Text(halfway, "enrollmentToken");
        var secret = await EnableTotpAsync(host, stranger);
        var pending = await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app)));
        UsingCsrf(strangers, await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = Text(pending, "mfaPendingToken"), TotpCode = TestTotp.Code(secret) })));
        await AnswerAsync(await CompleteAsync(strangers, InteractionId(await AuthorizeAsync(strangers, app))));
        var backupCodes = await InDatabaseAsync(host, db => db.UserMfaCredentials.Where(factor => factor.UserId == stranger.Id).Select(factor => factor.HashedBackupCodes).SingleAsync());
        Assert.NotNull(backupCodes);
        var (reset, change, elsewhere) = await LinksAsync(host, stranger);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            db.UserTrustedDevices.Add(new UserTrustedDevice { Id = Guid.NewGuid(), UserId = stranger.Id, TokenHash = $"{Guid.NewGuid():N}", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(30) });
            foreach (var provider in new[] { DomainConstants.Providers.Google, $"Federation:{Guid.NewGuid()}" })
                db.ExternalIdentityProviders.Add(new ExternalIdentityProvider { Id = Guid.NewGuid(), UserId = stranger.Id, Provider = provider, ProviderUserId = $"{Guid.NewGuid():N}", Email = elsewhere, LinkedAt = DateTime.UtcNow });
            var user = await db.Users.SingleAsync(item => item.Id == stranger.Id);
            (user.PictureUrl, user.AccessFailedCount, user.LockoutEnd) = ("https://elsewhere.example/picture.png", 3, DateTimeOffset.UtcNow.AddMinutes(10));
            await db.SaveChangesAsync();
            if (passkey is not null)
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                Assert.True((await users.AddOrUpdatePasskeyAsync(user, passkey.ToStoredCredential())).Succeeded);
            }
        }
        Assert.All(await LeftAsync(host, stranger.Id, passkey is not null), left => Assert.True(left.Count > (left.What == "known places" ? 1 : 0), left.What));

        var invitation = await InviteAsync(company, stranger.Email);
        var owner = Newcomer(stranger.Email);
        using var browser = BrowserOf(host);
        // Looking at it is not taking it back.
        Assert.Equal(("Unconfirmed", true), (Text(await OfferAsync(browser, invitation), "account"), Is(await OfferAsync(browser, invitation), "asksPassword")));
        Assert.Equal(HttpStatusCode.OK, (await strangers.GetAsync("/ui-api/session")).StatusCode);

        UsingCsrf(browser, await DataAsync(await RegisterAsync(browser, invitation, owner)));

        var taken = await UserAsync(host, stranger.Email);
        Assert.Equal((stranger.Id, owner.FullName, true, true, null, 0, null), (taken.Id, taken.FullName, taken.EmailConfirmed, taken.HasLocalPassword, taken.PictureUrl, taken.AccessFailedCount, taken.LockoutEnd));
        Assert.Equal(1, await InDatabaseAsync(host, db => db.AuditLogs.CountAsync(audit => audit.Action == "ACCOUNT_TAKEN_BACK" && audit.UserId == stranger.Id)));
        // Nothing of the stranger's works any more.
        Assert.Equal(HttpStatusCode.Unauthorized, (await strangers.GetAsync("/ui-api/session")).StatusCode);
        Assert.StartsWith("/login?interaction_id=", await AuthorizeAsync(strangers, app));
        await AssertRefusedAsync(await api.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app)), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        await AssertRefusedAsync(await api.PostAsJsonAsync("/ui-api/session/mfa/enrollment/start", new TotpEnrollmentRequest { EnrollmentToken = enrollmentToken }), HttpStatusCode.BadRequest, "INVALID_ENROLLMENT");
        await AssertRefusedAsync(await api.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = stranger.Email, Token = reset, NewPassword = TestSecretGenerator.CreatePassword() }), HttpStatusCode.BadRequest, "INVALID_TOKEN");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var changed = await scope.ServiceProvider.GetRequiredService<IAccountManagementService>().ConfirmEmailChangeAsync(new ConfirmEmailChangeRequest { UserId = stranger.Id, NewEmail = elsewhere, Token = change });
            Assert.Equal("EMAIL_CHANGE_FAILED", changed.ErrorCode);
        }
        if (passkey is not null)
        {
            var options = await DataAsync(await api.PostAsJsonAsync("/ui-api/session/passkey/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = stranger.Email }));
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.PostAsJsonAsync("/ui-api/session/passkey/complete", new CompletePasskeyLoginRequest
            {
                InteractionId = Text(options, "interactionId"), CredentialJson = passkey.Assert(options.GetProperty("publicKey"), stranger.Id)
            })).StatusCode);
        }
        Assert.All(await LeftAsync(host, stranger.Id, passkey is not null), left => Assert.Equal((left.What, left.What is "sessions" or "known places" ? 1 : 0), left));

        // The owner enters with the new password and nothing else, also where the address had been given access.
        using var again = await SignedInAsync(owner, app);
        Assert.Equal(["Seller"], await InDatabaseAsync(host, db => db.UserRoles.Where(held => held.UserId == stranger.Id).Join(db.Roles, held => held.RoleId, item => item.Id, (_, item) => item.DisplayName).ToListAsync()));
        await DataAsync(await AcceptAsync(browser, invitation));
        await AssertInAsync(company, stranger.Id);
    }

    private static Task<(string What, int Count)[]> LeftAsync(WebApplicationFactory<Program> host, Guid userId, bool withPasskeys) => InDatabaseAsync(host, async db => new (string, int)[]
    {
        ("sessions", await db.RefreshTokens.CountAsync(item => item.UserId == userId && item.RevokedAt == null)),
        ("codes", await db.OAuthAuthorizationCodes.CountAsync(item => item.UserId == userId && !item.IsUsed)),
        ("second factor", await db.UserMfaCredentials.CountAsync(item => item.UserId == userId)),
        ("devices", await db.UserTrustedDevices.CountAsync(item => item.UserId == userId)),
        ("providers", await db.ExternalIdentityProviders.CountAsync(item => item.UserId == userId)),
        ("consents", await db.OAuthConsentGrants.CountAsync(item => item.UserId == userId)),
        // The owner's sign-in leaves its own.
        ("known places", await db.AuthenticationObservations.CountAsync(item => item.UserId == userId)),
        ("sign-ins halfway", await db.TransientStates.CountAsync(item => item.Purpose == "sign_in_enrollment" && item.Value!.Contains(userId.ToString()))),
        ("passkeys", withPasskeys ? await db.UserPasskeys.CountAsync(item => item.UserId == userId) : 0)
    }.Where(left => withPasskeys || left.Item1 != "passkeys").ToArray());

    /// <summary>What was emailed before: the stranger may have asked for the address to be another one, theirs.</summary>
    private static async Task<(string Reset, string Change, string NewEmail)> LinksAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(person.Id.ToString()))!;
        var email = NewEmail();
        return (await users.GeneratePasswordResetTokenAsync(user), await users.GenerateChangeEmailTokenAsync(user, email), email);
    }

    /// <summary>Whoever had begun to replace a temporary password does not choose the next one.</summary>
    [Fact]
    public async Task APendingPasswordChange_EndsToo()
    {
        using var company = await CompanyAsync(On);
        var stranger = await CreatePersonAsync(On, emailConfirmed: false);
        var app = await InternalAsync(On);
        await GiveAccessAsync(stranger, app);
        await InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == stranger.Id)).MustChangePassword = true;
            return await db.SaveChangesAsync();
        });
        using var strangers = BrowserOf(On);
        var change = await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app)));
        var invitation = await InviteAsync(company, stranger.Email);
        var owner = Newcomer(stranger.Email);
        using var browser = BrowserOf(On);
        await DataAsync(await RegisterAsync(browser, invitation, owner));

        await AssertRefusedAsync(await strangers.PostAsJsonAsync("/ui-api/session/forced-change",
            new ForcedChangePasswordRequest { ForcedChangePendingToken = Text(change, "passwordChangeToken"), NewPassword = TestSecretGenerator.CreatePassword() }), HttpStatusCode.Unauthorized, "INVALID_FORCED_CHANGE_TOKEN");

        using var again = await SignedInAsync(owner, app);
    }

    /// <summary>They may use it in other applications, which the organization knows nothing of.</summary>
    [Fact]
    public async Task ItAlwaysGetsAPassword_AlsoFromAnApplicationWithoutThem()
    {
        using var company = await CompanyAsync(On);
        await ConfigureAsync(company.App, settings => (settings.AllowPasswordLogin, settings.AllowMagicLink) = (false, true));
        var stranger = await CreatePersonAsync(On, emailConfirmed: false);
        var app = await InternalAsync(On);
        await GiveAccessAsync(stranger, app);
        var invitation = await InviteAsync(company, stranger.Email);
        var owner = Newcomer(stranger.Email);
        using var browser = BrowserOf(On);

        Assert.True(Is(await OfferAsync(browser, invitation), "asksPassword"));
        await AssertRefusedAsync(await RegisterAsync(browser, invitation, owner with { Password = "" }), HttpStatusCode.BadRequest, "WEAK_PASSWORD");
        await DataAsync(await RegisterAsync(browser, invitation, owner));

        // That application takes the link for what proved who they are.
        Assert.Equal("otp", (await InDatabaseAsync(On, db => db.RefreshTokens.SingleAsync(token => token.UserId == stranger.Id && token.RevokedAt == null))).AuthenticationMethods);
        using var elsewhere = await SignedInAsync(owner, app);
    }

    // --- At the same time ----------------------------------------------------------------------

    /// <summary>The password was good when they began, and no longer is when their session is written.</summary>
    [RelationalFact]
    public async Task ASignInUnderWay_GetsNoSession()
    {
        using var company = await CompanyAsync(hosts.SqlServer);
        var app = await InternalAsync(company.Host);
        for (var round = 0; round < 10; round++)
        {
            var stranger = await CreatePersonAsync(company.Host, emailConfirmed: false);
            await GiveAccessAsync(stranger, app);
            var invitation = await InviteAsync(company, stranger.Email);
            using var browser = BrowserOf(company.Host);
            var strangers = Enumerable.Range(0, 4).Select(_ => BrowserOf(company.Host)).ToList();

            var signingIn = strangers.Select(item => item.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app))).ToList();
            var registered = await RegisterAsync(browser, invitation, Newcomer(stranger.Email));
            var answers = await Task.WhenAll(signingIn);

            await DataAsync(registered);
            Assert.All(answers, answer => Assert.Contains(answer.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized }));
            foreach (var item in strangers)
                Assert.Equal(HttpStatusCode.Unauthorized, (await item.GetAsync("/ui-api/session")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/ui-api/session")).StatusCode);
            strangers.ForEach(item => item.Dispose());
        }
    }

    /// <summary>Renewing holds the token and then needs the account. Taking it back needs both too, and must not wait with the account in its hand.</summary>
    [RelationalFact]
    public async Task ARenewalUnderWay_IsNotInTheWay_NorSurvives()
    {
        using var company = await CompanyAsync(hosts.SqlServer);
        var app = await InternalAsync(company.Host);
        using var api = company.Host.CreateClient();
        // Where among the others each replacement falls is chance.
        for (var round = 0; round < 3; round++)
        {
            var stranger = await CreatePersonAsync(company.Host, emailConfirmed: false);
            await GiveAccessAsync(stranger, app);
            await DataAsync(await api.PostAsJsonAsync("/api/auth/login", Login(stranger, app)));
            var invitation = await InviteAsync(company, stranger.Email);
            using var browser = BrowserOf(company.Host);
            await using var renewal = new AuthCenterDbContext(SqlServerHardeningTests.CreateOptions(company.Host.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!));

            await using var transaction = await renewal.Database.BeginTransactionAsync();
            // If each waited for the other, this one would fail, and not be repeated.
            await renewal.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW");
            var session = (await renewal.Database.SqlQueryRaw<short>("SELECT @@SPID AS Value").ToListAsync()).Single();
            await renewal.RefreshTokens.Where(token => token.UserId == stranger.Id).ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAt, DateTime.UtcNow));
            var registering = RegisterAsync(browser, invitation, Newcomer(stranger.Email));
            await WaitUntilItWaitsForAsync(session, registering);
            renewal.RefreshTokens.AddRange(Enumerable.Range(0, 12).Select(_ => new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = stranger.Id, ApplicationCode = app.Code, TokenHash = $"{Guid.NewGuid():N}", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1)
            }));
            await renewal.SaveChangesAsync();
            await transaction.CommitAsync();

            await DataAsync(await registering);
            // That of the owner.
            Assert.Equal(1, await InDatabaseAsync(company.Host, db => db.RefreshTokens.CountAsync(token => token.UserId == stranger.Id && token.RevokedAt == null)));
        }

        async Task WaitUntilItWaitsForAsync(short session, Task registering)
        {
            while (await InDatabaseAsync(company.Host, async db =>
                (await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}").ToListAsync()).Single()) == 0)
            {
                Assert.False(registering.IsCompleted, "It did not wait.");
                await Task.Yield();
            }
        }
    }

    // --- When it is not taken back -------------------------------------------------------------

    /// <summary>With the mailbox alone nobody enters an account that others trusted: its second factor is still asked for.</summary>
    [Theory]
    [InlineData("role")]
    [InlineData("group")]
    [InlineData("team")]
    [InlineData("access")]
    [InlineData("owner")]
    public async Task AnAccountThatWasGivenSomething_IsRecoveredInstead(string given)
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        var app = await InternalAsync(On);
        await GiveAccessAsync(person, app);
        await GiveAsync(person, app, given);
        var secret = await EnableTotpAsync(On, person);
        var invitation = await InviteAsync(company, person.Email);
        using var browser = BrowserOf(On);
        var before = await StateAsync();

        var offer = await OfferAsync(browser, invitation);
        Assert.Equal(("NeedsRecovery", false, false), (Text(offer, "account"), Is(offer, "asksPassword"), Is(offer, "isSignedIn")));
        await AssertRefusedAsync(await RegisterAsync(browser, invitation, Newcomer(person.Email)), HttpStatusCode.Conflict, "ACCOUNT_NEEDS_RECOVERY");
        Assert.Equal(before, await StateAsync());

        // «Olvidé mi contraseña», as for any other account.
        await browser.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = person.Email, ApplicationCode = app.Code });
        var recovered = person with { Password = TestSecretGenerator.CreatePassword() };
        var reset = (await MailsAsync(On, person.Email)).Single(mail => mail.Kind == "password-reset").Secret;
        Assert.True((await browser.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = person.Email, Token = reset, NewPassword = recovered.Password })).IsSuccessStatusCode);
        Assert.Equal("Ready", Text(await OfferAsync(browser, invitation), "account"));
        var pending = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(recovered, company.App)));
        Assert.True(Is(pending, "requiresMfa"));
        UsingCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa",
            new VerifyMfaRequest { MfaPendingToken = Text(pending, "mfaPendingToken"), TotpCode = await NextCodeAsync() })));
        await DataAsync(await AcceptAsync(browser, invitation));
        await AssertInAsync(company, person.Id);

        Task<string> StateAsync() => InDatabaseAsync(On, async db =>
        {
            var user = await db.Users.AsNoTracking().SingleAsync(item => item.Id == person.Id);
            return Json(new { user.FullName, user.EmailConfirmed, user.SecurityStamp, user.ConcurrencyStamp, user.UpdatedAt, factors = await db.UserMfaCredentials.CountAsync(item => item.UserId == person.Id && item.IsEnabled) });
        });

        // Each code works once, and enabling the factor used the one of now.
        async Task<string> NextCodeAsync()
        {
            await InDatabaseAsync(On, async db =>
            {
                db.TransientStates.RemoveRange(await db.TransientStates.Where(state => state.Purpose == "totp_step_used").ToListAsync());
                return await db.SaveChangesAsync();
            });
            return TestTotp.Code(secret);
        }
    }

    private static async Task GiveAsync(OrganizationPerson person, ExternalApp app, string given)
    {
        var role = await AddRoleAsync(app);
        if (given == "access")
            await ConfigureAsync(app, settings => settings.RegistrationMode = ApplicationRegistrationMode.InviteOnly);
        if (given == "team")
            await CreateOrganizationAsync(app.Host, await CreatePersonAsync(app.Host), (person, OrganizationMemberRole.Reader));
        if (given == "group")
            await GivePanelThroughGroupAsync(app.Host, person);
        await InDatabaseAsync(app.Host, db =>
        {
            if (given == "role")
                db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = person.Id, RoleId = role });
            if (given == "owner")
                db.ApplicationOwners.Add(new ApplicationOwner { Id = Guid.NewGuid(), ApplicationSystemId = app.Id, UserId = person.Id, CreatedAt = DateTime.UtcNow });
            return db.SaveChangesAsync();
        });
    }

    /// <summary>The session proves the account and the link its address: there is nobody to take it from.</summary>
    [Fact] public Task WhoeverIsSignedInToIt_ConfirmsItByAccepting() => CheckConfirmedByAcceptingAsync(On);
    [RelationalFact] public Task WhoeverIsSignedInToIt_ConfirmsItByAccepting_OnSqlServer() => CheckConfirmedByAcceptingAsync(hosts.SqlServer);

    private static async Task CheckConfirmedByAcceptingAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        foreach (var (toTeam, given) in new[] { (false, false), (true, false), (false, true) })
        {
            var person = await CreatePersonAsync(host, emailConfirmed: false);
            var app = await InternalAsync(host);
            await GiveAccessAsync(person, app);
            if (given)
                await GiveAsync(person, app, "role");
            using var browser = await SignedInAsync(person, app);
            await EnableTotpAsync(host, person);
            var invitation = toTeam ? await InviteToTeamAsync(company, person.Email) : await InviteAsync(company, person.Email);
            var before = await UserAsync(host, person.Email);

            var offer = await OfferAsync(browser, invitation);
            Assert.Equal((given ? "NeedsRecovery" : "Unconfirmed", true), (Text(offer, "account"), Is(offer, "isSignedIn")));
            await DataAsync(await AcceptAsync(browser, invitation));

            var after = await UserAsync(host, person.Email);
            Assert.Equal((true, before.PasswordHash, before.SecurityStamp, before.FullName), (after.EmailConfirmed, after.PasswordHash, after.SecurityStamp, after.FullName));
            UsingCsrf(browser, await DataAsync(await browser.GetAsync("/ui-api/session")));
            Assert.True(await InDatabaseAsync(host, db => db.UserMfaCredentials.AnyAsync(factor => factor.UserId == person.Id && factor.IsEnabled)));
            Assert.Equal(1, await InDatabaseAsync(host, db => db.AuditLogs.CountAsync(audit => audit.Action == "EMAIL_CONFIRMED" && audit.UserId == person.Id)));
            Assert.Equal(("Ready", true), (Text(await OfferAsync(browser, invitation), "account"), Is(await OfferAsync(browser, invitation), "isAccepted")));
        }
    }
}
