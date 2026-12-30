using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuthCenter.IntegrationTests.AddressProofSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An address is confirmed for whoever has the link of its email and proves that the account is theirs, or
/// takes it for themselves by choosing a password.
/// </summary>
public sealed class AddressProofTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- Whoever created the account -----------------------------------------------------------

    [Fact] public Task ThePassword_ConfirmsIt() => CheckConfirmedAsync(On, isSignedIn: false);
    [Fact] public Task TheOpenSession_ConfirmsIt() => CheckConfirmedAsync(On, isSignedIn: true);
    [RelationalFact] public Task ThePassword_ConfirmsIt_OnSqlServer() => CheckConfirmedAsync(hosts.SqlServer, isSignedIn: false);
    [RelationalFact] public Task TheOpenSession_ConfirmsIt_OnSqlServer() => CheckConfirmedAsync(hosts.SqlServer, isSignedIn: true);

    private static async Task CheckConfirmedAsync(WebApplicationFactory<Program> host, bool isSignedIn)
    {
        var (person, app, token) = await UnconfirmedAsync(host);
        using var signedIn = await SignedInAsync(person, app);
        await EnableTotpAsync(host, person);
        using var another = BrowserOf(host);
        var before = await UserAsync(host, person.Email);

        var confirmed = await ConfirmAsync(isSignedIn ? signedIn : another, person.Email, token, isSignedIn ? null : person.Password);

        Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
        var after = await UserAsync(host, person.Email);
        // They lose nothing of what they had.
        Assert.Equal((true, before.PasswordHash, before.SecurityStamp, before.FullName), (after.EmailConfirmed, after.PasswordHash, after.SecurityStamp, after.FullName));
        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/ui-api/session")).StatusCode);
        Assert.True(await InDatabaseAsync(host, db => db.UserMfaCredentials.AnyAsync(factor => factor.UserId == person.Id && factor.IsEnabled)));
        Assert.Equal(["EMAIL_CONFIRMED"], await AuditedAsync(host, person));
    }

    /// <summary>The same as before for whoever opens the link twice, but it no longer changes anything.</summary>
    [Fact]
    public async Task OnceConfirmed_TheLinkChangesNothing()
    {
        var (person, _, token) = await UnconfirmedAsync(On);
        using var browser = BrowserOf(On);
        Assert.True((await ConfirmAsync(browser, person.Email, token, person.Password)).IsSuccessStatusCode);
        var before = await StateAsync(person);

        await AssertRefusedAsync(await ConfirmAsync(browser, person.Email, token, newPassword: TestSecretGenerator.CreatePassword()), HttpStatusCode.BadRequest, "INVALID_TOKEN");
        Assert.True((await ConfirmAsync(browser, person.Email, token, person.Password)).IsSuccessStatusCode);

        Assert.Equal(before, await StateAsync(person));
    }

    /// <summary>Whoever has the link has the inbox: making them wait would only shut the owner out.</summary>
    [Fact]
    public async Task AWrongPassword_ChangesNothing_AndNeverLocks()
    {
        var (person, app, token) = await UnconfirmedAsync(On);
        using var browser = BrowserOf(On);
        var before = await StateAsync(person);

        for (var attempt = 0; attempt < 12; attempt++)
            await AssertRefusedAsync(await ConfirmAsync(browser, person.Email, token, TestSecretGenerator.CreatePassword()), HttpStatusCode.BadRequest, "INVALID_PASSWORD");

        Assert.Equal(before, await StateAsync(person));
        Assert.True((await ConfirmAsync(browser, person.Email, token, person.Password)).IsSuccessStatusCode);
        using var signedIn = await SignedInAsync(person, app);
    }

    [Fact]
    public async Task WithoutAProof_NothingChanges()
    {
        var (person, app, token) = await UnconfirmedAsync(On);
        var other = await CreatePersonAsync(On);
        await GiveAccessAsync(other, app);
        using var browser = BrowserOf(On);
        using var others = await SignedInAsync(other, app);
        var before = await StateAsync(person);

        await AssertRefusedAsync(await ConfirmAsync(browser, person.Email, token), HttpStatusCode.Conflict, "ACCOUNT_PROOF_REQUIRED");
        // The session of somebody else says nothing of this account.
        await AssertRefusedAsync(await ConfirmAsync(others, person.Email, token), HttpStatusCode.Conflict, "ACCOUNT_PROOF_REQUIRED");

        Assert.Equal(before, await StateAsync(person));
        Assert.True((await ConfirmAsync(browser, person.Email, token, person.Password)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task WithoutALocalPassword_ItIsTheSessionOrANewOne()
    {
        var (signedInPerson, app, token) = await UnconfirmedAsync(On);
        using var signedIn = await SignedInAsync(signedInPerson, app);
        await WithoutPasswordAsync(signedInPerson);
        using var browser = BrowserOf(On);

        await AssertRefusedAsync(await ConfirmAsync(browser, signedInPerson.Email, token, signedInPerson.Password), HttpStatusCode.Conflict, "ACCOUNT_PROOF_REQUIRED");
        Assert.True((await ConfirmAsync(signedIn, signedInPerson.Email, token)).IsSuccessStatusCode);
        Assert.False((await UserAsync(On, signedInPerson.Email)).HasLocalPassword);

        var (another, _, itsToken) = await UnconfirmedAsync(On);
        await WithoutPasswordAsync(another);
        var owner = another with { Password = TestSecretGenerator.CreatePassword() };
        Assert.True((await ConfirmAsync(browser, another.Email, itsToken, newPassword: owner.Password)).IsSuccessStatusCode);
        var taken = await UserAsync(On, another.Email);
        // It is recovered from now on as any other.
        Assert.Equal((true, true, false), (taken.EmailConfirmed, taken.HasLocalPassword, taken.IsExternalUser));
    }

    // --- Whoever takes it ----------------------------------------------------------------------

    [Fact]
    public async Task AWeakPassword_ChangesNothing_AndTheLinkStillServes()
    {
        var (person, app, token) = await UnconfirmedAsync(On);
        using var strangers = await SignedInAsync(person, app);
        using var browser = BrowserOf(On);
        var before = await StateAsync(person);

        foreach (var weak in new[] { "", "corta", person.Password.ToLowerInvariant() })
            await AssertRefusedAsync(await ConfirmAsync(browser, person.Email, token, newPassword: weak), HttpStatusCode.BadRequest, "WEAK_PASSWORD");
        Assert.Equal(before, await StateAsync(person));
        Assert.Equal(HttpStatusCode.OK, (await strangers.GetAsync("/ui-api/session")).StatusCode);

        var owner = person with { Password = TestSecretGenerator.CreatePassword() };
        Assert.True((await ConfirmAsync(browser, person.Email, token, newPassword: owner.Password)).IsSuccessStatusCode);
        using var signedIn = await SignedInAsync(owner, app);
        Assert.Equal(HttpStatusCode.Unauthorized, (await strangers.GetAsync("/ui-api/session")).StatusCode);
    }

    /// <summary>
    /// With nothing that others gave it, the second factor goes too, or a stranger's would shut the owner out.
    /// With something, it stays: whoever stole the mailbox must not skip it. Recovering does the same.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task TakingIt_EndsTheOtherWaysIn(bool wasGivenSomething, bool byRecovering) => CheckTakenAsync(On, wasGivenSomething, byRecovering, passkey: null);

    [RelationalFact]
    public async Task TakingIt_EndsTheOtherWaysIn_OnSqlServer()
    {
        foreach (var (given, recovering) in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            using var passkey = new TestPasskey();
            await CheckTakenAsync(hosts.SqlServer, given, recovering, passkey);
        }
    }

    private static async Task CheckTakenAsync(WebApplicationFactory<Program> host, bool wasGivenSomething, bool byRecovering, TestPasskey? passkey)
    {
        var (person, app, token) = await UnconfirmedAsync(host);
        using var strangers = await SignedInAsync(person, app);
        await SetUpAsync(host, person, passkey);
        if (wasGivenSomething)
            await GiveARoleAsync(person, app);
        var before = await UserAsync(host, person.Email);
        var owner = person with { Password = TestSecretGenerator.CreatePassword() };
        using var browser = BrowserOf(host);

        HttpResponseMessage taken;
        if (byRecovering)
        {
            await browser.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = person.Email, ApplicationCode = app.Code });
            taken = await ResetAsync(browser, person.Email, (await MailsAsync(host, person.Email)).Single(mail => mail.Kind == "password-reset").Secret, owner.Password);
        }
        else
            taken = await ConfirmAsync(browser, person.Email, token, newPassword: owner.Password);

        Assert.True(taken.IsSuccessStatusCode, await taken.Content.ReadAsStringAsync());
        var after = await UserAsync(host, person.Email);
        Assert.Equal((person.Id, person.FullName, true, true, 0, null), (after.Id, after.FullName, after.EmailConfirmed, after.HasLocalPassword, after.AccessFailedCount, after.LockoutEnd));
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.Equal(new Ways(0, 0, 0, 0, wasGivenSomething ? 1 : 0), await WaysAsync(host, person, passkey is not null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await strangers.GetAsync("/ui-api/session")).StatusCode);
        Assert.Equal(["ACCOUNT_TAKEN_BACK", byRecovering ? "PASSWORD_RESET" : "EMAIL_CONFIRMED"], await AuditedAsync(host, person));
        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app)), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        var entering = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(owner, app)));
        Assert.Equal(wasGivenSomething, entering.TryGetProperty("requiresMfa", out _));
    }

    /// <summary>Its owner proved the address already: the passkeys and the providers are theirs.</summary>
    [Fact]
    public async Task RecoveringAConfirmedAccount_IsAsItWas()
    {
        var person = await CreatePersonAsync(On);
        var app = await InternalAsync(On);
        await GiveAccessAsync(person, app);
        await SetUpAsync(On, person, passkey: null);
        using var browser = BrowserOf(On);
        await browser.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = person.Email, ApplicationCode = app.Code });

        Assert.True((await ResetAsync(browser, person.Email, (await MailsAsync(On, person.Email)).Single(mail => mail.Kind == "password-reset").Secret, TestSecretGenerator.CreatePassword())).IsSuccessStatusCode);

        Assert.Equal(new Ways(0, 0, 1, 0, 1), await WaysAsync(On, person, withPasskeys: false));
        Assert.Equal(["PASSWORD_RESET"], await AuditedAsync(On, person));
    }

    // --- Whoever has no link -------------------------------------------------------------------

    /// <summary>The link is looked at before anything else: without a good one, nothing tells whether there is an account, nor what it has.</summary>
    [Fact]
    public async Task WithoutAGoodLink_TheAnswerIsAlwaysTheSame()
    {
        var (unconfirmed, app, _) = await UnconfirmedAsync(On);
        var (passwordless, _, _) = await UnconfirmedAsync(On);
        await WithoutPasswordAsync(passwordless);
        var (confirmed, strangers) = (await CreatePersonAsync(On), await CreatePersonAsync(On, emailConfirmed: false));
        using var signedIn = await SignedInAsync(unconfirmed, app);
        using var browser = BrowserOf(On);
        var ofAnother = await ConfirmationOfAsync(On, strangers);
        var (confirmations, changes) = (new HashSet<string>(), new HashSet<string>());

        foreach (var person in new[] { unconfirmed, passwordless, confirmed, Newcomer(NewEmail()) with { Id = Guid.NewGuid() } })
        {
            foreach (var token in new[] { "nothing", ofAnother })
            {
                foreach (var (password, chosen) in new (string?, string?)[] { (null, null), (person.Password, null), ("wrong", null), (null, "weak"), (null, TestSecretGenerator.CreatePassword()) })
                {
                    confirmations.Add(await AnswerOfAsync(await ConfirmAsync(browser, person.Email, token, password, chosen)));
                    changes.Add(await AnswerOfAsync(await ConfirmChangeAsync(browser, person.Id, NewEmail(), token, password)));
                }
            }
        }
        confirmations.Add(await AnswerOfAsync(await ConfirmAsync(signedIn, unconfirmed.Email, "nothing")));
        changes.Add(await AnswerOfAsync(await ConfirmChangeAsync(signedIn, unconfirmed.Id, NewEmail(), "nothing")));

        Assert.StartsWith("400 INVALID_TOKEN", Assert.Single(confirmations));
        Assert.StartsWith("400 EMAIL_CHANGE_FAILED", Assert.Single(changes));
    }

    /// <summary>Nor does how long it takes: each account costs the database the same, and none a transaction.</summary>
    [RelationalFact]
    public async Task WithoutAGoodLink_TheDatabaseWorksTheSame()
    {
        var work = new DatabaseWork();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenter.Infrastructure.Persistence.AuthCenterDbContext>(options => options.AddInterceptors(work.Commands, work.Transactions))));
        var people = new Dictionary<string, OrganizationPerson>
        {
            ["unknown"] = Newcomer(NewEmail()) with { Id = Guid.NewGuid() },
            ["confirmed"] = await CreatePersonAsync(host),
            ["unconfirmed"] = await CreatePersonAsync(host, emailConfirmed: false)
        };
        using var browser = BrowserOf(host);
        var chosen = TestSecretGenerator.CreatePassword();
        var requests = new Dictionary<string, Func<OrganizationPerson, Task<HttpResponseMessage>>>
        {
            ["recovering"] = person => ResetAsync(browser, person.Email, "nothing", chosen),
            ["confirming with a password"] = person => ConfirmAsync(browser, person.Email, "nothing", chosen),
            ["confirming with a new one"] = person => ConfirmAsync(browser, person.Email, "nothing", newPassword: chosen),
            ["changing the address"] = person => ConfirmChangeAsync(browser, person.Id, NewEmail(), "nothing", chosen)
        };
        foreach (var (what, send) in requests)
        {
            var costs = new List<string>();
            foreach (var (who, person) in people)
            {
                work.Restart();
                Assert.Equal(HttpStatusCode.BadRequest, (await send(person)).StatusCode);
                costs.Add($"{who}: {work}");
            }
            Assert.True(costs.All(cost => cost.EndsWith(": 1 commands, 0 transactions")), $"{what}: {string.Join("; ", costs)}");
        }
    }

    /// <summary>What the requests ask of the database, without what works behind them.</summary>
    private sealed class DatabaseWork
    {
        private static readonly HttpContextAccessor Request = new();
        private int _commands, _transactions;

        public DatabaseWork() => (Commands, Transactions) = (new CommandCounter(this), new TransactionCounter(this));

        public DbCommandInterceptor Commands { get; }
        public DbTransactionInterceptor Transactions { get; }
        public void Restart() => (_commands, _transactions) = (0, 0);
        public override string ToString() => $"{_commands} commands, {_transactions} transactions";

        private sealed class CommandCounter(DatabaseWork work) : DbCommandInterceptor
        {
            public override InterceptionResult<System.Data.Common.DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<System.Data.Common.DbCommand> result)
            {
                if (Request.HttpContext is not null)
                    Interlocked.Increment(ref work._commands);
                return result;
            }
        }

        private sealed class TransactionCounter(DatabaseWork work) : DbTransactionInterceptor
        {
            public override ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
                System.Data.Common.DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
            {
                if (Request.HttpContext is not null)
                    Interlocked.Increment(ref work._transactions);
                return ValueTask.FromResult(result);
            }
        }
    }

    private static async Task<string> AnswerOfAsync(HttpResponseMessage response)
    {
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateObject().Where(field => field.Name is not ("traceId" or "timestamp"));
        return $"{(int)response.StatusCode} {await ErrorCodeAsync(response)} {string.Join(", ", body)}";
    }

    // --- A change of address -------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeOfAddress_AsksForTheSame(bool isSignedIn)
    {
        var (person, app, _) = await UnconfirmedAsync(On);
        var other = await CreatePersonAsync(On);
        await GiveAccessAsync(other, app);
        using var signedIn = await SignedInAsync(person, app);
        using var others = await SignedInAsync(other, app);
        using var browser = BrowserOf(On);
        var email = NewEmail();
        var token = await ChangeOfAsync(On, person, email);

        await AssertRefusedAsync(await ConfirmChangeAsync(browser, person.Id, email, token), HttpStatusCode.Conflict, "ACCOUNT_PROOF_REQUIRED");
        await AssertRefusedAsync(await ConfirmChangeAsync(others, person.Id, email, token), HttpStatusCode.Conflict, "ACCOUNT_PROOF_REQUIRED");
        await AssertRefusedAsync(await ConfirmChangeAsync(browser, person.Id, email, token, "wrong"), HttpStatusCode.BadRequest, "INVALID_PASSWORD");
        Assert.Equal(person.Id, (await UserAsync(On, person.Email)).Id);

        var changed = await ConfirmChangeAsync(isSignedIn ? signedIn : browser, person.Id, email, token, isSignedIn ? null : person.Password);

        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        var after = await UserAsync(On, email);
        Assert.Equal((person.Id, email, true), (after.Id, after.UserName, after.EmailConfirmed));
        using var again = await SignedInAsync(person with { Email = email }, app);
    }

    [Fact]
    public async Task AChangeOfAddress_WithoutALocalPassword_NeedsTheSession()
    {
        var (person, app, _) = await UnconfirmedAsync(On);
        using var signedIn = await SignedInAsync(person, app);
        await WithoutPasswordAsync(person);
        using var browser = BrowserOf(On);
        var email = NewEmail();
        var token = await ChangeOfAsync(On, person, email);

        await AssertRefusedAsync(await ConfirmChangeAsync(browser, person.Id, email, token, person.Password), HttpStatusCode.Conflict, "ACCOUNT_PROOF_REQUIRED");
        Assert.True((await ConfirmChangeAsync(signedIn, person.Id, email, token)).IsSuccessStatusCode);
    }

    /// <summary>Here the link proves the inbox of the new address and not that of the account: guessing its password is as at sign-in.</summary>
    [Fact]
    public async Task AChangeOfAddress_IsNoPlaceToGuessThePassword()
    {
        var (person, app, _) = await UnconfirmedAsync(On);
        var email = NewEmail();
        var token = await ChangeOfAsync(On, person, email);
        using var browser = BrowserOf(On);
        string? answer = null;
        for (var attempt = 0; attempt < 20 && answer is null or "INVALID_PASSWORD"; attempt++)
            answer = await ErrorCodeAsync(await ConfirmChangeAsync(browser, person.Id, email, token, "wrong"));

        Assert.Equal("ACCOUNT_LOCKED", answer);
        await AssertRefusedAsync(await ConfirmChangeAsync(browser, person.Id, email, token, person.Password), HttpStatusCode.BadRequest, "ACCOUNT_LOCKED");
        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app)), HttpStatusCode.Unauthorized, "ACCOUNT_LOCKED");
    }

    // --- At the same time ----------------------------------------------------------------------

    /// <summary>What the stranger had under way when the owner took the account: it waits, and must find that it is another one's.</summary>
    [RelationalFact]
    public async Task WhatTheStrangerDoesMeanwhile_IsNotKept()
    {
        var before = new BeforeCommit { When = db => db.ChangeTracker.Entries<AuditLog>().Any(entry => entry.Entity.Action == "ACCOUNT_TAKEN_BACK") };
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenter.Infrastructure.Persistence.AuthCenterDbContext>(options => options.AddInterceptors(before))));
        var app = await InternalAsync(host);
        var kept = new List<string>();
        foreach (var recovering in new[] { false, true })
        foreach (var given in new[] { false, true })
        foreach (var what in new[] { "signs in", "renews", "adds a passkey", "confirms with the old password", "changes the address" })
        {
            var (person, token) = await UnconfirmedInAsync(host, app);
            if (given)
                await GiveARoleAsync(person, app);
            using var strangers = BrowserOf(host);
            var session = await DataAsync(await strangers.PostAsJsonAsync("/api/auth/login", Login(person, app)));
            using var passkey = new TestPasskey();
            var elsewhere = NewEmail();
            var change = await ChangeOfAsync(host, person, elsewhere);
            Func<Task<HttpResponseMessage?>> work = what switch
            {
                "signs in" => async () => await strangers.PostAsJsonAsync("/ui-api/session/login", Login(person, app)),
                "renews" => async () => await strangers.PostAsJsonAsync("/api/auth/refresh-token", new RefreshTokenRequest { RefreshToken = Text(session, "refreshToken"), ApplicationCode = app.Code }),
                "adds a passkey" => () => AddPasskeyAsync(host, person, passkey),
                "confirms with the old password" => async () => await ConfirmAsync(strangers, person.Email, token, person.Password),
                _ => async () => await ConfirmChangeAsync(strangers, person.Id, elsewhere, change, person.Password)
            };
            using var browser = BrowserOf(host);
            var owner = person with { Password = TestSecretGenerator.CreatePassword() };
            var reset = await ResetOfAsync(host, person);
            Task<HttpResponseMessage?>? meanwhile = null;
            before.Next = number => BeforeCommit.UntilItWaitsAsync(host, number, meanwhile = work());

            var taken = recovering ? await ResetAsync(browser, person.Email, reset, owner.Password) : await ConfirmAsync(browser, person.Email, token, newPassword: owner.Password);

            var name = $"{what}{(given ? ", given something" : "")}{(recovering ? ", recovering" : "")}";
            Assert.True(taken.IsSuccessStatusCode, $"{name}: {await taken.Content.ReadAsStringAsync()}");
            Assert.NotNull(meanwhile);
            if (await meanwhile is { IsSuccessStatusCode: true } answer)
                kept.Add($"{name}: {await answer.Content.ReadAsStringAsync()}");
            if (await WaysAsync(host, person, withPasskeys: true) is var ways && ways != new Ways(0, 0, 0, 0, 0))
                kept.Add($"{name}: {ways}");
            var after = await UserAsync(host, person.Email);
            if (!after.EmailConfirmed || after.Id != person.Id)
                kept.Add($"{name}: {after.Email}, confirmed {after.EmailConfirmed}");
            using var signedIn = await SignedInAsync(owner, app);
        }
        Assert.True(kept.Count == 0, string.Join("; ", kept));
    }

    /// <summary>Whoever renews holds their token and then needs the account: taking it back must not hold the account while it waits for the token.</summary>
    [RelationalFact]
    public async Task ARenewalThatBeganBefore_IsNotInTheWay()
    {
        var host = hosts.SqlServer;
        var app = await InternalAsync(host);
        using var api = BrowserOf(host);
        for (var round = 0; round < 8; round++)
        {
            var (person, token) = await UnconfirmedInAsync(host, app);
            var session = await DataAsync(await api.PostAsJsonAsync("/api/auth/login", Login(person, app)));
            using var browser = BrowserOf(host);

            var renewing = api.PostAsJsonAsync("/api/auth/refresh-token", new RefreshTokenRequest { RefreshToken = Text(session, "refreshToken"), ApplicationCode = app.Code });
            var signingIn = api.PostAsJsonAsync("/ui-api/session/login", Login(person, app));
            var taken = await ConfirmAsync(browser, person.Email, token, newPassword: TestSecretGenerator.CreatePassword());
            await Task.WhenAll(renewing, signingIn);

            Assert.True(taken.IsSuccessStatusCode, await taken.Content.ReadAsStringAsync());
            Assert.Equal(new Ways(0, 0, 0, 0, 0), await WaysAsync(host, person, withPasskeys: true));
        }
    }

    /// <summary>The old password was right when it was looked at, and the account was taken before the address was confirmed with it.</summary>
    [Fact]
    public async Task APasswordThatWasReplacedMeanwhile_ConfirmsNothing()
    {
        var hasher = new AfterLooking();
        await using var host = On.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<IPasswordHasher<ApplicationUser>>(hasher))));
        var (person, app, token) = await UnconfirmedAsync(host);
        using var browser = BrowserOf(host);
        using var owners = BrowserOf(host);
        hasher.Next = () => InDatabaseAsync(host, async db =>
        {
            // As when its owner chose another, with the address still to confirm.
            var user = await db.Users.SingleAsync(item => item.Id == person.Id);
            (user.PasswordHash, user.SecurityStamp) = ("another", Guid.NewGuid().ToString("N"));
            return await db.SaveChangesAsync();
        });

        await AssertRefusedAsync(await ConfirmAsync(browser, person.Email, token, person.Password), HttpStatusCode.BadRequest, "INVALID_TOKEN");

        Assert.Null(hasher.Next);
        Assert.False((await UserAsync(host, person.Email)).EmailConfirmed);
    }

    private sealed class AfterLooking : PasswordHasher<ApplicationUser>
    {
        public Func<Task>? Next { get; set; }

        public override PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
        {
            var result = base.VerifyHashedPassword(user, hashedPassword, providedPassword);
            if (Next is { } next)
            {
                Next = null;
                Task.Run(next).GetAwaiter().GetResult();
            }
            return result;
        }
    }

    /// <summary>The session was let in with the credentials that the account had before.</summary>
    [Fact]
    public async Task ASessionOfBefore_ConfirmsNothing()
    {
        var (person, _, token) = await UnconfirmedAsync(On);
        var email = NewEmail();
        var change = await ChangeOfAsync(On, person, email);
        await using var scope = On.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<OpenSession>().Set(person.Id, "the one of before");

        var confirmed = await scope.ServiceProvider.GetRequiredService<IAuthService>().ConfirmEmailAsync(new ConfirmEmailRequest { Email = person.Email, Token = token }, null);
        var changed = await scope.ServiceProvider.GetRequiredService<IAccountManagementService>().ConfirmEmailChangeAsync(new ConfirmEmailChangeRequest { UserId = person.Id, NewEmail = email, Token = change });

        Assert.Equal(("INVALID_TOKEN", "EMAIL_CHANGE_FAILED"), (confirmed.ErrorCode, changed.ErrorCode));
        Assert.False((await UserAsync(On, person.Email)).EmailConfirmed);
    }

    // --- Steps ---------------------------------------------------------------------------------

    /// <summary>An account that nobody confirmed, in an internal application, and the link of its email.</summary>
    private static async Task<(OrganizationPerson Person, ExternalApp App, string Token)> UnconfirmedAsync(WebApplicationFactory<Program> host)
    {
        var app = await InternalAsync(host);
        var (person, token) = await UnconfirmedInAsync(host, app);
        return (person, app, token);
    }

    private static async Task<(OrganizationPerson Person, string Token)> UnconfirmedInAsync(WebApplicationFactory<Program> host, ExternalApp app)
    {
        var person = await CreatePersonAsync(host, emailConfirmed: false);
        await GiveAccessAsync(person, app);
        return (person, await ConfirmationOfAsync(host, person));
    }

    private Task WithoutPasswordAsync(OrganizationPerson person) => InDatabaseAsync(On, async db =>
    {
        var user = await db.Users.SingleAsync(item => item.Id == person.Id);
        (user.HasLocalPassword, user.PasswordHash, user.IsExternalUser) = (false, null, true);
        return await db.SaveChangesAsync();
    });

    private static async Task<string> ResetOfAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.GeneratePasswordResetTokenAsync((await users.FindByIdAsync(person.Id.ToString()))!);
    }

    private static async Task<HttpResponseMessage?> AddPasskeyAsync(WebApplicationFactory<Program> host, OrganizationPerson person, TestPasskey passkey)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(person.Id.ToString());
        return await scope.ServiceProvider.GetRequiredService<LastingCredentials>().TrySavePasskeyAsync(user!, passkey.ToStoredCredential(), isNew: true, CancellationToken.None)
            ? new HttpResponseMessage { Content = new StringContent("A passkey was added.") } : null;
    }

    /// <summary>A second factor, a trusted device, a linked provider and a code; and, where it can be, a passkey. And failed attempts.</summary>
    private static async Task SetUpAsync(WebApplicationFactory<Program> host, OrganizationPerson person, TestPasskey? passkey)
    {
        await EnableTotpAsync(host, person);
        await InDatabaseAsync(host, async db =>
        {
            db.UserTrustedDevices.Add(new UserTrustedDevice { Id = Guid.NewGuid(), UserId = person.Id, TokenHash = $"{Guid.NewGuid():N}", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(30) });
            db.ExternalIdentityProviders.Add(new ExternalIdentityProvider { Id = Guid.NewGuid(), UserId = person.Id, Provider = "Google", ProviderUserId = $"{Guid.NewGuid():N}", Email = person.Email, LinkedAt = DateTime.UtcNow });
            (await db.Users.SingleAsync(user => user.Id == person.Id)).AccessFailedCount = 3;
            return await db.SaveChangesAsync();
        });
        if (passkey is null)
            return;
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True((await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(person.Id.ToString()))!, passkey.ToStoredCredential())).Succeeded);
    }

    private sealed record Ways(int Sessions, int Devices, int Providers, int Passkeys, int SecondFactors);

    private static Task<Ways> WaysAsync(WebApplicationFactory<Program> host, OrganizationPerson person, bool withPasskeys) => InDatabaseAsync(host, async db => new Ways(
        await db.RefreshTokens.CountAsync(item => item.UserId == person.Id && item.RevokedAt == null),
        await db.UserTrustedDevices.CountAsync(item => item.UserId == person.Id),
        await db.ExternalIdentityProviders.CountAsync(item => item.UserId == person.Id),
        withPasskeys ? await db.UserPasskeys.CountAsync(item => item.UserId == person.Id) : 0,
        await db.UserMfaCredentials.CountAsync(item => item.UserId == person.Id && item.IsEnabled)));

    private Task<string> StateAsync(OrganizationPerson person) => InDatabaseAsync(On, async db =>
    {
        var user = await db.Users.AsNoTracking().SingleAsync(item => item.Id == person.Id);
        return Json(new { user.FullName, user.EmailConfirmed, user.PasswordHash, user.SecurityStamp, user.AccessFailedCount, user.LockoutEnd, sessions = await db.RefreshTokens.CountAsync(item => item.UserId == person.Id && item.RevokedAt == null) });
    });

    private static Task<List<string>> AuditedAsync(WebApplicationFactory<Program> host, OrganizationPerson person) => InDatabaseAsync(host, db => db.AuditLogs
        .Where(audit => audit.UserId == person.Id && new[] { "ACCOUNT_TAKEN_BACK", "EMAIL_CONFIRMED", "PASSWORD_RESET" }.Contains(audit.Action)).OrderBy(audit => audit.CreatedAt).Select(audit => audit.Action).ToListAsync());
}
