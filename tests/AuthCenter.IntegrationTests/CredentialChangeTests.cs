using System.Net;
using System.Net.Http.Json;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Whoever resets the password shuts out whoever knew the old one, also if they had begun to sign in:
/// what was proved before gives no session, whatever way they came and wherever they had got to.
/// </summary>
public sealed class CredentialChangeTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    /// <summary>A person about to do the last step of signing in.</summary>
    private sealed record SignIn(OrganizationPerson Person, HttpClient Browser, Func<Task<HttpResponseMessage>> LastStep) : IDisposable
    {
        public void Dispose() => Browser.Dispose();
    }

    // --- While the last step runs --------------------------------------------------------------

    [Theory]
    [InlineData("password", true)]
    [InlineData("password", false)]
    [InlineData("link", true)]
    [InlineData("link", false)]
    [InlineData("second-factor", true)]
    [InlineData("second-factor", false)]
    [InlineData("new-second-factor", true)]
    [InlineData("new-second-factor", false)]
    [InlineData("federation", true)]
    [InlineData("federation", false)]
    [InlineData("join", true)]
    [InlineData("join", false)]
    [InlineData("forced-change", false)]
    public Task ResetDuringTheLastStep_GivesNoSession(string way, bool beforeItIsRecorded) => CheckDuringAsync(hosts.SwitchedOn, way, beforeItIsRecorded);

    [RelationalFact]
    public async Task ResetDuringTheLastStep_GivesNoSession_OnSqlServer()
    {
        foreach (var beforeItIsRecorded in new[] { true, false })
        {
            await CheckDuringAsync(hosts.SqlServer, "password", beforeItIsRecorded);
            await CheckDuringAsync(hosts.SqlServer, "passkey", beforeItIsRecorded);
        }
    }

    private async Task CheckDuringAsync(WebApplicationFactory<Program> root, string way, bool beforeItIsRecorded)
    {
        var before = new BeforeSaving();
        await using var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(before))));
        using var signIn = await BeginAsync(host, way);
        // Two places: where the account notes when it last entered, and where the session is written.
        before.When = beforeItIsRecorded
            ? db => db.ChangeTracker.Entries<ApplicationUser>().Any(entry => entry.State == EntityState.Modified && entry.Entity.LastLoginAt != entry.OriginalValues.GetValue<DateTime?>(nameof(ApplicationUser.LastLoginAt)))
            : db => db.ChangeTracker.Entries<RefreshToken>().Any(entry => entry.State == EntityState.Added);
        before.Next = () => ResetAsync(host, signIn.Person);

        var answer = await signIn.LastStep();

        Assert.Null(before.Next);
        Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(answer));
        await AssertHasNoSessionAsync(host, signIn);
        Assert.True(await InDatabaseAsync(host, db => db.AuditLogs.AnyAsync(audit =>
            audit.UserId == signIn.Person.Id && audit.Action == "LOGIN_FAILED" && audit.MetadataJson!.Contains("CredentialsChanged"))));
    }

    /// <summary>The same without choosing the moment.</summary>
    [RelationalFact]
    public async Task ResetWhileSigningIn_LeavesNoSession()
    {
        var host = hosts.SqlServer;
        var app = await InternalAsync(host);
        for (var round = 0; round < 10; round++)
        {
            var person = await CreatePersonAsync(host);
            await GiveAccessAsync(person, app);
            var browsers = Enumerable.Range(0, 4).Select(_ => BrowserOf(host)).ToList();

            var signingIn = browsers.Select(browser => browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app))).ToList();
            await ResetAsync(host, person);
            var answers = await Task.WhenAll(signingIn);

            Assert.All(answers, answer => Assert.Contains(answer.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized }));
            foreach (var browser in browsers)
                Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
            browsers.ForEach(browser => browser.Dispose());
        }
    }

    // --- A password stored with less work ------------------------------------------------------

    /// <summary>Storing it again is not changing it: whoever else is signing in with it enters too.</summary>
    [RelationalFact]
    public async Task UpgradingTheHash_RefusesNobody()
    {
        var host = hosts.SqlServer;
        var app = await InternalAsync(host);
        for (var round = 0; round < 6; round++)
        {
            var person = await CreatePersonAsync(host);
            await GiveAccessAsync(person, app);
            var stamp = await StoreWithLessWorkAsync(host, person);
            var browsers = Enumerable.Range(0, 4).Select(_ => BrowserOf(host)).ToList();

            foreach (var answer in await Task.WhenAll(browsers.Select(browser => browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app)))))
                await DataAsync(answer);

            foreach (var browser in browsers)
                Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/ui-api/session")).StatusCode);
            var user = await UserAsync(host, person.Email);
            Assert.Equal((stamp, 220_000), (user.SecurityStamp, EvenCostPasswordHasher.StoredIterations(user.PasswordHash!)));
            browsers.ForEach(browser => browser.Dispose());
        }
    }

    /// <summary>But not over one that was changed meanwhile.</summary>
    [Fact] public Task UpgradingTheHash_DoesNotUndoAReset() => CheckUpgradeDuringResetAsync(hosts.SwitchedOn);
    [RelationalFact] public Task UpgradingTheHash_DoesNotUndoAReset_OnSqlServer() => CheckUpgradeDuringResetAsync(hosts.SqlServer);

    private static async Task CheckUpgradeDuringResetAsync(WebApplicationFactory<Program> root)
    {
        var before = new BeforeSaving();
        await using var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(before))));
        var person = await CreatePersonAsync(host);
        var app = await InternalAsync(host);
        await GiveAccessAsync(person, app);
        await StoreWithLessWorkAsync(host, person);
        using var browser = BrowserOf(host);
        var changed = "";
        before.When = db => db.ChangeTracker.Entries<ApplicationUser>().Any(entry => entry.State == EntityState.Modified);
        before.Next = async () => changed = await ResetAsync(host, person);

        var answer = await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app));

        Assert.Null(before.Next);
        await AssertRefusedAsync(answer, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app)), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person with { Password = changed }, app)));
    }

    /// <summary>With Identity's default, as before the work was raised. Gives the stamp of the account.</summary>
    private static Task<string?> StoreWithLessWorkAsync(WebApplicationFactory<Program> host, OrganizationPerson person) => InDatabaseAsync(host, async db =>
    {
        var user = await db.Users.SingleAsync(item => item.Id == person.Id);
        user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(user, person.Password);
        await db.SaveChangesAsync();
        return user.SecurityStamp;
    });

    // --- Between two steps ---------------------------------------------------------------------

    [Theory]
    [InlineData("second-factor", "INVALID_MFA_TOKEN")]
    [InlineData("new-second-factor", "INVALID_ENROLLMENT")]
    [InlineData("forced-change", "INVALID_FORCED_CHANGE_TOKEN")]
    [InlineData("join", "INVALID_JOIN_TOKEN")]
    [InlineData("federation", "FEDERATION_RESULT_INVALID")]
    public async Task ResetBetweenTwoSteps_EndsTheSignIn(string way, string code)
    {
        var host = hosts.SwitchedOn;
        using var signIn = await BeginAsync(host, way);

        await ResetAsync(host, signIn.Person);

        Assert.Equal(code, await ErrorCodeAsync(await signIn.LastStep()));
        await AssertHasNoSessionAsync(host, signIn);
    }

    /// <summary>Nothing changed: the same steps end in a session.</summary>
    [Theory]
    [InlineData("password")]
    [InlineData("link")]
    [InlineData("second-factor")]
    [InlineData("new-second-factor")]
    [InlineData("forced-change")]
    [InlineData("join")]
    [InlineData("federation")]
    public async Task WithoutAReset_TheyEnter(string way)
    {
        using var signIn = await BeginAsync(hosts.SwitchedOn, way);

        await DataAsync(await signIn.LastStep());

        Assert.Equal(HttpStatusCode.OK, (await signIn.Browser.GetAsync("/ui-api/session")).StatusCode);
    }

    // --- Steps ---------------------------------------------------------------------------------

    private async Task<SignIn> BeginAsync(WebApplicationFactory<Program> host, string way)
    {
        var person = await CreatePersonAsync(host);
        var browser = BrowserOf(host);
        var app = way == "join" ? await PanelWithoutSecondFactorAsync(host) : await InternalAsync(host);
        if (way != "join")
            await GiveAccessAsync(person, app);
        Task<HttpResponseMessage> LoginAsync() => browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app));

        switch (way)
        {
            case "password":
                return new SignIn(person, browser, LoginAsync);
            case "link":
                await ConfigureAsync(app, settings => settings.AllowMagicLink = true);
                await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = app.Code });
                var token = (await MailsAsync(host, person.Email)).Single(mail => mail.Kind == "magic-link").Secret;
                return new SignIn(person, browser, () => browser.PostAsJsonAsync("/ui-api/session/magic-link", new { token }));
            case "second-factor":
                var secret = await EnableTotpAsync(host, person);
                var pending = Text(await DataAsync(await LoginAsync()), "mfaPendingToken");
                return new SignIn(person, browser, () => browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = pending, TotpCode = TestTotp.Code(secret) }));
            case "new-second-factor":
                await ConfigureAsync(app, settings => settings.RequireMfa = true);
                var enrollment = Text(await DataAsync(await LoginAsync()), "enrollmentToken");
                var setup = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/start", new TotpEnrollmentRequest { EnrollmentToken = enrollment }));
                return new SignIn(person, browser, () => browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/complete",
                    new TotpEnrollmentRequest { EnrollmentToken = enrollment, TotpCode = TestTotp.Code(Text(setup, "secretBase32")) }));
            case "forced-change":
                await InDatabaseAsync(host, async db =>
                {
                    (await db.Users.SingleAsync(user => user.Id == person.Id)).MustChangePassword = true;
                    return await db.SaveChangesAsync();
                });
                var change = Text(await DataAsync(await LoginAsync()), "passwordChangeToken");
                return new SignIn(person, browser, () => browser.PostAsJsonAsync("/ui-api/session/forced-change",
                    new ForcedChangePasswordRequest { ForcedChangePendingToken = change, NewPassword = TestSecretGenerator.CreatePassword() }));
            case "join":
                var joinToken = Text(await DataAsync(await LoginAsync()), "joinToken");
                return new SignIn(person, browser, () => browser.PostAsJsonAsync("/ui-api/session/join", new { joinToken }));
            case "federation":
                var handle = await FederateAsync(host, browser, app, person);
                return new SignIn(person, browser, () => browser.PostAsJsonAsync("/ui-api/session/federation/complete", new { handle }));
            default:
                var passkey = new TestPasskey();
                await using (var scope = host.Services.CreateAsyncScope())
                {
                    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                    Assert.True((await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(person.Id.ToString()))!, passkey.ToStoredCredential())).Succeeded);
                }
                var options = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/passkey/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = person.Email }));
                return new SignIn(person, browser, () => browser.PostAsJsonAsync("/ui-api/session/passkey/complete", new CompletePasskeyLoginRequest
                {
                    InteractionId = Text(options, "interactionId"), CredentialJson = passkey.Assert(options.GetProperty("publicKey"), person.Id)
                }));
        }
    }

    /// <summary>The only application that is joined. Without its second factor, which would come after the join.</summary>
    private static async Task<ExternalApp> PanelWithoutSecondFactorAsync(WebApplicationFactory<Program> host)
    {
        var id = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync());
        var panel = new ExternalApp(id, DomainConstants.SystemCodes.Organizations, "", null, host);
        await ConfigureAsync(panel, settings => settings.RequireMfa = false);
        return panel;
    }

    /// <summary>What the provider's answer leaves for the browser, which redeems it in the last step.</summary>
    private async Task<string> FederateAsync(WebApplicationFactory<Program> host, HttpClient browser, ExternalApp app, OrganizationPerson person)
    {
        var idp = hosts.IdentityProviders.CreateOidc();
        var provider = await CreateProviderAsync(host, app, idp);
        var start = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/start", new { providerId = provider, applicationCode = app.Code }));
        var callback = await browser.GetAsync(new Uri(idp.SignIn(Text(start, "redirectUrl"), new FakeUpstreamUser(Guid.NewGuid().ToString("N"), person.Email))).PathAndQuery);
        var location = callback.Headers.Location!.OriginalString;
        return QueryHelpers.ParseQuery(location[location.IndexOf('?')..])["federation_result"].ToString();
    }

    /// <summary>Gives the new password.</summary>
    private static async Task<string> ResetAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var token = await users.GeneratePasswordResetTokenAsync((await users.FindByIdAsync(person.Id.ToString()))!);
        using var owner = host.CreateClient();
        var changed = TestSecretGenerator.CreatePassword();
        var reset = await owner.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = person.Email, Token = token, NewPassword = changed });
        Assert.True(reset.IsSuccessStatusCode, await reset.Content.ReadAsStringAsync());
        return changed;
    }

    private static async Task AssertHasNoSessionAsync(WebApplicationFactory<Program> host, SignIn signIn)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await signIn.Browser.GetAsync("/ui-api/session")).StatusCode);
        Assert.False(await InDatabaseAsync(host, db => db.RefreshTokens.AnyAsync(token => token.UserId == signIn.Person.Id && token.RevokedAt == null)));
    }
}
