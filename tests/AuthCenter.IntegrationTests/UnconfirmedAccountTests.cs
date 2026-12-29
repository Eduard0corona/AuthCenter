using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
            await BeforeCommit.UntilItWaitsAsync(company.Host, session, registering);
            Assert.False(registering.IsCompleted, "It did not wait.");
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
    }

    /// <summary>
    /// A request of the stranger that was past every check: it does its part while the account is going
    /// back, waits, and must find that it is another one's.
    /// </summary>
    [RelationalFact]
    public async Task WhatAnOpenSessionAddsMeanwhile_IsNotKept()
    {
        var before = new BeforeCommit { When = db => db.ChangeTracker.Entries<AuditLog>().Any(entry => entry.Entity.Action == "ACCOUNT_TAKEN_BACK") };
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(before));
            services.Replace(ServiceDescriptor.Scoped<IGoogleAuthService, AnyGoogleAccount>());
        }));
        using var company = await CompanyAsync(host);
        var app = await InternalAsync(host);
        var kept = new List<string>();
        foreach (var what in new[] { "provider", "new authenticator", "authenticator", "backup codes", "email factor", "new passkey", "passkey renamed", "passkey sign-in", "trusted device" })
        {
            var stranger = await CreatePersonAsync(host, emailConfirmed: false);
            await GiveAccessAsync(stranger, app);
            var add = await PrepareAsync(host, app, stranger, what);
            var invitation = await InviteAsync(company, stranger.Email);
            using var browser = BrowserOf(host);
            Task<string?>? adding = null;
            before.Next = session => BeforeCommit.UntilItWaitsAsync(host, session, adding = add());

            await DataAsync(await RegisterAsync(browser, invitation, Newcomer(stranger.Email)));

            var answer = await adding!;
            if (answer is not ("CREDENTIALS_CHANGED" or "PASSKEY_STORAGE_FAILED" or "PASSKEY_UPDATE_FAILED" or "INVALID_CREDENTIALS"))
                kept.Add($"{what}: answered {answer}");
            // Both the owner and whoever tries leave from where they came.
            kept.AddRange((await LeftAsync(host, stranger.Id, withPasskeys: true))
                .Where(left => left.What != "known places" && left.Count != (left.What == "sessions" ? 1 : 0)).Select(left => $"{what}: {left.Count} {left.What}"));
        }
        Assert.True(kept.Count == 0, string.Join("; ", kept));
    }

    private sealed class AnyGoogleAccount : IGoogleAuthService
    {
        public Task<GoogleTokenPayload?> ValidateIdTokenAsync(string idToken, CancellationToken ct = default) =>
            Task.FromResult<GoogleTokenPayload?>(new() { Subject = $"google-{idToken}", Email = idToken, EmailVerified = true, Name = "Google" });
    }

    /// <summary>What a request still has to do after its checks. It gives its error code.</summary>
    private static async Task<Func<Task<string?>>> PrepareAsync(WebApplicationFactory<Program> host, ExternalApp app, OrganizationPerson stranger, string what)
    {
        Func<Task<string?>> With<T>(Func<T, Task<string?>> work) where T : notnull => async () =>
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await work(scope.ServiceProvider.GetRequiredService<T>());
        };
        switch (what)
        {
            case "provider":
                return With<IExternalIdentityLinkService>(async links => (await links.LinkAsync(stranger.Id, new LinkExternalProviderRequest { Provider = "google", Credential = stranger.Email })).ErrorCode);
            case "new authenticator":
                return With<IMfaService>(async factors => (await factors.SetupTotpAsync(stranger.Id)).ErrorCode);
            case "authenticator":
                var setup = "";
                await With<IMfaService>(async factors => setup = (await factors.SetupTotpAsync(stranger.Id)).Data!.SecretBase32)();
                return With<IMfaService>(async factors => (await factors.EnableTotpAsync(stranger.Id, new EnableMfaRequest { TotpCode = TestTotp.Code(setup) })).ErrorCode);
            case "backup codes":
                var enabled = await EnableTotpAsync(host, stranger);
                await ForgetUsedCodesAsync(host);
                return With<IMfaService>(async factors => (await factors.RegenerateBackupCodesAsync(stranger.Id, TestTotp.Code(enabled))).ErrorCode);
            case "email factor":
                await With<IMfaService>(async factors => (await factors.SetupEmailOtpAsync(stranger.Id)).ErrorCode)();
                var code = "";
                await With<ITransientStateStore>(async states => code = (await states.GetAsync(MfaStatePurposes.EmailOtpSetup, stranger.Id.ToString()))!)();
                return With<IMfaService>(async factors => (await factors.EnableEmailOtpAsync(stranger.Id, new EnableEmailMfaRequest { Code = code })).ErrorCode);
            case "trusted device":
                var secret = await EnableTotpAsync(host, stranger);
                await ForgetUsedCodesAsync(host);
                var api = host.CreateClient();
                var pending = Text(await DataAsync(await api.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app))), "mfaPendingToken");
                return async () => await ErrorCodeAsync(await api.PostAsJsonAsync("/api/auth/mfa/verify", new VerifyMfaRequest { MfaPendingToken = pending, TotpCode = TestTotp.Code(secret), TrustDevice = true }));
        }

        var passkey = new TestPasskey();
        // As the ceremony ends, whose answer the browser signs.
        if (what == "new passkey")
        {
            return async () =>
            {
                await using var scope = host.Services.CreateAsyncScope();
                var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(stranger.Id.ToString());
                return await scope.ServiceProvider.GetRequiredService<LastingCredentials>().TrySavePasskeyAsync(user!, passkey.ToStoredCredential(), isNew: true, CancellationToken.None) ? null : "PASSKEY_STORAGE_FAILED";
            };
        }
        await With<UserManager<ApplicationUser>>(async users =>
            (await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(stranger.Id.ToString()))!, passkey.ToStoredCredential())).ToString())();
        if (what == "passkey renamed")
        {
            return With<IPasskeyService>(async passkeys =>
                (await passkeys.RenameAsync(stranger.Id, WebEncoders.Base64UrlEncode(passkey.CredentialId), new RenamePasskeyRequest { Name = "Mine" })).ErrorCode);
        }
        var browser = BrowserOf(host);
        var options = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/passkey/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = stranger.Email }));
        return async () =>
        {
            var answer = await browser.PostAsJsonAsync("/ui-api/session/passkey/complete", new CompletePasskeyLoginRequest
            {
                InteractionId = Text(options, "interactionId"), CredentialJson = passkey.Assert(options.GetProperty("publicKey"), stranger.Id)
            });
            Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
            return await ErrorCodeAsync(answer);
        };
    }

    /// <summary>Each code works once, and enabling the factor used the one of now.</summary>
    private static Task ForgetUsedCodesAsync(WebApplicationFactory<Program> host) => InDatabaseAsync(host, async db =>
    {
        db.TransientStates.RemoveRange(await db.TransientStates.Where(state => state.Purpose == MfaStatePurposes.TotpStepUsed).ToListAsync());
        return await db.SaveChangesAsync();
    });

    /// <summary>Using one that was just taken away does not bring it back.</summary>
    [RelationalFact]
    public async Task APasskeyThatIsGone_IsNotAddedByUsingIt()
    {
        var person = await CreatePersonAsync(hosts.SqlServer);
        using var passkey = new TestPasskey();
        await using var scope = hosts.SqlServer.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(person.Id.ToString());

        Assert.False(await scope.ServiceProvider.GetRequiredService<LastingCredentials>().TrySavePasskeyAsync(user!, passkey.ToStoredCredential(), isNew: false, CancellationToken.None));

        Assert.False(await InDatabaseAsync(hosts.SqlServer, db => db.UserPasskeys.AnyAsync(item => item.UserId == person.Id)));
    }

    /// <summary>The account may have gone back after its session was checked and before it was read: what counts is what the session had.</summary>
    [Fact]
    public async Task WhatAnOpenSessionAsksFor_IsForTheAccountItHad()
    {
        var person = await CreatePersonAsync(On);
        var email = NewEmail();
        await using var scope = On.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<OpenSession>().Set(person.Id, "the one of before");

        var links = await scope.ServiceProvider.GetRequiredService<IAccountManagementService>().RequestEmailChangeAsync(person.Id, new RequestEmailChangeRequest { NewEmail = email });
        var factor = await scope.ServiceProvider.GetRequiredService<IMfaService>().SetupTotpAsync(person.Id);

        Assert.Equal(("CREDENTIALS_CHANGED", "CREDENTIALS_CHANGED"), (links.ErrorCode, factor.ErrorCode));
        Assert.Empty(await MailsAsync(On, email));
        Assert.False(await InDatabaseAsync(On, db => db.UserMfaCredentials.AnyAsync(item => item.UserId == person.Id)));
    }

    /// <summary>From the portal, with a provider of the company: the account goes back once the answer of the provider was taken.</summary>
    [Fact]
    public async Task AProviderLinkedFromTheOpenSession_IsNotKept()
    {
        var after = new AfterTakingState();
        await using var host = On.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(after))));
        using var company = await CompanyAsync(host);
        var stranger = await CreatePersonAsync(host, emailConfirmed: false);
        var app = await InternalAsync(host);
        await GiveAccessAsync(stranger, app);
        var idp = hosts.IdentityProviders.CreateOidc();
        var provider = await CreateProviderAsync(host, app, idp);
        using var browser = await SignedInAsync(stranger, app);
        await browser.AddReauthenticationProofAsync(stranger.Password, "account.link-provider");
        var start = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/start", new { providerId = provider, applicationCode = app.Code, link = true }));
        var callback = await browser.GetAsync(new Uri(idp.SignIn(Text(start, "redirectUrl"), new FakeUpstreamUser($"{Guid.NewGuid():N}", NewEmail()))).PathAndQuery);
        var location = callback.Headers.Location!.OriginalString;
        var handle = QueryHelpers.ParseQuery(location[location.IndexOf('?')..])["federation_link"].ToString();
        var invitation = await InviteAsync(company, stranger.Email);
        using var owner = BrowserOf(host);
        after.Next = async () => await DataAsync(await RegisterAsync(owner, invitation, Newcomer(stranger.Email)));

        var linked = await browser.PostAsJsonAsync("/ui-api/session/federation/link", new { handle });

        Assert.Null(after.Next);
        await AssertRefusedAsync(linked, HttpStatusCode.BadRequest, "CREDENTIALS_CHANGED");
        Assert.False(await InDatabaseAsync(host, db => db.ExternalIdentityProviders.AnyAsync(item => item.UserId == stranger.Id)));
    }

    private sealed class AfterTakingState : SaveChangesInterceptor
    {
        private bool _isTaking;
        public Func<Task>? Next { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _isTaking = Next is not null && eventData.Context!.ChangeTracker.Entries<TransientState>().Any(entry => entry.State == EntityState.Deleted && entry.Entity.Purpose == "federation_result");
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (_isTaking && Next is { } next)
            {
                Next = null;
                await next();
            }
            return result;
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
        await ForgetUsedCodesAsync(On);
        UsingCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa",
            new VerifyMfaRequest { MfaPendingToken = Text(pending, "mfaPendingToken"), TotpCode = TestTotp.Code(secret) })));
        await DataAsync(await AcceptAsync(browser, invitation));
        await AssertInAsync(company, person.Id);

        Task<string> StateAsync() => InDatabaseAsync(On, async db =>
        {
            var user = await db.Users.AsNoTracking().SingleAsync(item => item.Id == person.Id);
            return Json(new { user.FullName, user.EmailConfirmed, user.SecurityStamp, user.ConcurrencyStamp, user.UpdatedAt, factors = await db.UserMfaCredentials.CountAsync(item => item.UserId == person.Id && item.IsEnabled) });
        });
    }

    /// <summary>Recovery sends nothing to these, and the page must not send anybody there.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OneWithoutAPasswordToRecover_NeedsTheAdministrator(bool hasPassword, bool isOfAProvider)
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        await GiveAsync(person, await InternalAsync(On), "role");
        await InDatabaseAsync(On, async db =>
        {
            var user = await db.Users.SingleAsync(item => item.Id == person.Id);
            (user.HasLocalPassword, user.IsExternalUser) = (hasPassword, isOfAProvider);
            return await db.SaveChangesAsync();
        });
        var invitation = await InviteAsync(company, person.Email);
        using var browser = BrowserOf(On);

        var offer = await OfferAsync(browser, invitation);

        Assert.Equal(("NeedsAdministrator", false), (Text(offer, "account"), Is(offer, "asksPassword")));
        await AssertRefusedAsync(await RegisterAsync(browser, invitation, Newcomer(person.Email)), HttpStatusCode.Conflict, "ACCOUNT_NEEDS_RECOVERY");
        await browser.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = person.Email, ApplicationCode = company.App.Code });
        Assert.DoesNotContain(await MailsAsync(On, person.Email), mail => mail.Kind == "password-reset");
        Assert.False((await UserAsync(On, person.Email)).EmailConfirmed);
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
