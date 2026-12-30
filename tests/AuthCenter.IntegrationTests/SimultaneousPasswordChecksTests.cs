using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Every check of a password may write the count of failures of the account. When several coincide only
/// one writes first, and the others must still answer what is true: a right password is right, and a
/// wrong one counts.
/// </summary>
public sealed class SimultaneousPasswordChecksTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string WrongPassword = "Wrong-password-1";

    // --- Without choosing the moment -----------------------------------------------------------

    [RelationalFact]
    public async Task RightSignIns_AfterAFailedOne_AllEnter()
    {
        var host = hosts.SqlServer;
        var app = await AuthCenterItselfAsync(host);
        for (var round = 0; round < 5; round++)
        {
            var person = await PersonAsync(host, app, failures: 1);

            var answers = await AtOnceAsync(4, () => SignInAsync(host, person, app));

            Assert.Equal(Enumerable.Repeat(HttpStatusCode.OK, 4), answers.Select(answer => answer.StatusCode));
            Assert.Equal(0, (await StoredAsync(host, person)).AccessFailedCount);
        }
    }

    [RelationalFact]
    public async Task RightReauthentications_AfterAFailedOne_AllPass()
    {
        var host = hosts.SqlServer;
        var app = await AuthCenterItselfAsync(host);
        for (var round = 0; round < 2; round++)
        {
            var person = await PersonAsync(host, app, failures: 1);
            using var client = await PanelClientAsync(host, person, app.Code);

            var answers = await AtOnceAsync(4, () => ReauthenticateAsync(client, person.Password));

            Assert.Equal(Enumerable.Repeat(HttpStatusCode.OK, 4), answers.Select(answer => answer.StatusCode));
        }
    }

    [RelationalFact]
    public async Task WrongPasswords_AllCount_AndLockTheAccount()
    {
        var host = hosts.SqlServer;
        var app = await AuthCenterItselfAsync(host);
        for (var round = 0; round < 2; round++)
        {
            var person = await PersonAsync(host, app);

            var wrong = await AtOnceAsync(4, () => SignInAsync(host, person, app, WrongPassword));

            foreach (var answer in wrong)
                Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(answer));
            Assert.Equal(4, (await StoredAsync(host, person)).AccessFailedCount);

            Assert.Equal("ACCOUNT_LOCKED", await ErrorCodeAsync(await SignInAsync(host, person, app, WrongPassword)));
            Assert.Equal("ACCOUNT_LOCKED", await ErrorCodeAsync(await SignInAsync(host, person, app)));
        }
    }

    [RelationalFact]
    public async Task MoreWrongPasswordsThanAllowed_LockTheAccountOnce()
    {
        var host = hosts.SqlServer;
        var app = await AuthCenterItselfAsync(host);
        var person = await PersonAsync(host, app);

        var wrong = await AtOnceAsync(12, () => SignInAsync(host, person, app, WrongPassword));

        // The fifth locks it, and whoever comes behind finds it locked: nothing is left counted for later.
        var codes = await Task.WhenAll(wrong.Select(ErrorCodeAsync));
        Assert.Equal((4, 8), (codes.Count(code => code == "INVALID_CREDENTIALS"), codes.Count(code => code == "ACCOUNT_LOCKED")));
        var stored = await StoredAsync(host, person);
        Assert.Equal((0, true), (stored.AccessFailedCount, stored.LockoutEnd > DateTimeOffset.UtcNow));
        Assert.Equal("ACCOUNT_LOCKED", await ErrorCodeAsync(await SignInAsync(host, person, app)));
    }

    // --- While the right password is about to clear the count ----------------------------------

    [RelationalFact]
    public async Task WhateverTheAccountBecameMeanwhile_DecidesTheAnswer()
    {
        var before = new BeforeTheCountIsWritten();
        await using var host = WithInterceptor(before);
        var app = await AuthCenterItselfAsync(host);

        // Null: the password is still right and the account open.
        var cases = new (string Name, string? Code, int Failures, Func<OrganizationPerson, Task> Meanwhile)[]
        {
            ("another right sign-in", null, 0, async person => await DataAsync(await SignInAsync(host, person, app))),
            ("a wrong password", null, 0, person => FailAsync(host, person, app, times: 1)),
            ("the failures that lock", "ACCOUNT_LOCKED", 0, person => FailAsync(host, person, app, times: 4)),
            ("another password", "INVALID_CREDENTIALS", 2, person => ChangePasswordAsync(host, person)),
            ("deactivation", "INVALID_CREDENTIALS", 1, person => DeactivateAsync(host, person))
        };
        foreach (var (name, code, failures, meanwhile) in cases)
        {
            var person = await PersonAsync(host, app, failures: 1);
            before.Next = () => meanwhile(person);

            var answer = await SignInAsync(host, person, app);

            Assert.True(before.Next is null, name);
            Assert.Equal((name, code), (name, await ErrorCodeAsync(answer)));
            Assert.Equal((name, code is null), (name, answer.IsSuccessStatusCode));
            Assert.Equal((name, failures), (name, (await StoredAsync(host, person)).AccessFailedCount));
        }
    }

    /// <summary>The count was written, but its answer never came: the save that is tried again finds its own write.</summary>
    [RelationalFact]
    public async Task LosingTheAnswerToItsOwnWrite_CountsAFailureOnce_AndRefusesNoRightPassword()
    {
        var lost = new LostAnswer();
        await using var host = WithInterceptor(lost);
        var app = await AuthCenterItselfAsync(host);

        var cases = new (string Name, int Before, string? Password, string? Code, int After)[]
        {
            ("a wrong password", 1, WrongPassword, "INVALID_CREDENTIALS", 2),
            ("the wrong password that locks", 4, WrongPassword, "ACCOUNT_LOCKED", 0),
            ("the right password", 1, null, null, 0)
        };
        foreach (var (name, failures, password, code, after) in cases)
        {
            var person = await PersonAsync(host, app, failures);
            lost.Next = true;

            var answer = await SignInAsync(host, person, app, password);

            Assert.False(lost.Next, name);
            Assert.Equal((name, code), (name, await ErrorCodeAsync(answer)));
            Assert.Equal((name, code is null), (name, answer.IsSuccessStatusCode));
            Assert.Equal((name, after), (name, (await StoredAsync(host, person)).AccessFailedCount));
        }
    }

    [RelationalFact]
    public async Task ConfirmingTheRightPassword_WhileSigningInElsewhere_IsNotRefused()
    {
        var before = new BeforeTheCountIsWritten();
        await using var host = WithInterceptor(before);
        var app = await AuthCenterItselfAsync(host);

        var operations = new (string Name, string? Proof, Func<HttpClient, OrganizationPerson, Task<HttpResponseMessage>> Send)[]
        {
            ("reauthentication", null, (client, person) => ReauthenticateAsync(client, person.Password)),
            ("change of password", "account.change-password", (client, person) => client.PostAsJsonAsync("/api/auth/change-password",
                new ChangePasswordRequest { CurrentPassword = person.Password, NewPassword = TestSecretGenerator.CreatePassword() })),
            ("deletion of the account", "account.delete", (client, person) => client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/auth/account")
            {
                Content = JsonContent.Create(new DeleteAccountRequest { Password = person.Password, ConfirmDeletion = true })
            }))
        };
        foreach (var (name, proof, send) in operations)
        {
            var person = await PersonAsync(host, app);
            using var client = await PanelClientAsync(host, person, app.Code);
            if (proof is not null)
                await client.AddReauthenticationProofAsync(person.Password, proof);
            await FailAsync(host, person, app, times: 1);
            before.Next = async () => await DataAsync(await SignInAsync(host, person, app));

            var answer = await send(client, person);

            Assert.True(before.Next is null, name);
            Assert.True(answer.IsSuccessStatusCode, $"{name}: {await answer.Content.ReadAsStringAsync()}");
        }
    }

    // --- Steps ---------------------------------------------------------------------------------

    private WebApplicationFactory<Program> WithInterceptor(IInterceptor interceptor) =>
        hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(interceptor))));

    private static async Task<ExternalApp> AuthCenterItselfAsync(WebApplicationFactory<Program> host)
    {
        const string code = DomainConstants.SystemCodes.AuthCenter;
        var id = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Code == code).Select(item => item.Id).SingleAsync());
        return new ExternalApp(id, code, "", null, host);
    }

    private static async Task<OrganizationPerson> PersonAsync(WebApplicationFactory<Program> host, ExternalApp app, int failures = 0)
    {
        var person = await CreatePersonAsync(host);
        await GiveAccessAsync(person, app);
        await FailAsync(host, person, app, failures);
        return person;
    }

    private static async Task<HttpResponseMessage> SignInAsync(WebApplicationFactory<Program> host, OrganizationPerson person, ExternalApp app, string? password = null)
    {
        using var client = BrowserOf(host);
        return await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = person.Email, Password = password ?? person.Password, ApplicationCode = app.Code });
    }

    private static async Task FailAsync(WebApplicationFactory<Program> host, OrganizationPerson person, ExternalApp app, int times)
    {
        for (var time = 0; time < times; time++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(host, person, app, WrongPassword)).StatusCode);
    }

    private static Task<HttpResponseMessage> ReauthenticateAsync(HttpClient client, string password) =>
        client.PostAsJsonAsync("/api/auth/reauth/password", new PasswordReauthenticationRequest { Password = password, Purpose = "account.change-email" });

    private static Task<HttpResponseMessage[]> AtOnceAsync(int times, Func<Task<HttpResponseMessage>> send) =>
        Task.WhenAll(Enumerable.Range(0, times).Select(_ => Task.Run(send)));

    private static Task<ApplicationUser> StoredAsync(WebApplicationFactory<Program> host, OrganizationPerson person) =>
        InDatabaseAsync(host, db => db.Users.AsNoTracking().SingleAsync(user => user.Id == person.Id));

    private static async Task ChangePasswordAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(person.Id.ToString()))!;
        Assert.True((await users.ChangePasswordAsync(user, person.Password, TestSecretGenerator.CreatePassword())).Succeeded);
    }

    private static async Task DeactivateAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(person.Id.ToString()))!;
        user.IsActive = false;
        Assert.True((await users.UpdateAsync(user)).Succeeded);
    }

    /// <summary>Does something else first, once, when a context is about to change the count of failures of an account.</summary>
    private sealed class BeforeTheCountIsWritten : SaveChangesInterceptor
    {
        public Func<Task>? Next { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && eventData.Context!.ChangeTracker.Entries<ApplicationUser>().Any(entry =>
                entry.State == EntityState.Modified && entry.Entity.AccessFailedCount != entry.OriginalValues.GetValue<int>(nameof(ApplicationUser.AccessFailedCount))))
            {
                Next = null;
                await next();
            }
            return result;
        }
    }

    /// <summary>Loses the answer to one update of an account, after it was made.</summary>
    private sealed class LostAnswer : DbCommandInterceptor
    {
        public bool Next { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Next || !command.CommandText.Contains("UPDATE [AspNetUsers]", StringComparison.Ordinal))
                return result;
            Next = false;
            await result.DisposeAsync();
            // One of the faults after which EF Core tries again.
            throw new TimeoutException("The answer to the update was lost.");
        }
    }
}
