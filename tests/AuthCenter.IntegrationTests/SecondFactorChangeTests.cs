using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>What a change of the second factor answers when it was already made, by itself or in another tab.</summary>
public sealed class SecondFactorChangeTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    /// <summary>The change was made and only its answer was lost: it is tried again, and finds itself made.</summary>
    [RelationalFact]
    public async Task CommitThatGetsNoAnswer_IsTheSuccessThatItWas()
    {
        var lost = new LostCommit();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(lost))));
        var person = await CreatePersonAsync(host);

        var setup = await LoseAsync(factors => factors.SetupTotpAsync(person.Id));
        Assert.True(setup.IsSuccess, setup.ErrorCode);
        var enabled = await LoseAsync(factors => factors.EnableTotpAsync(person.Id, new EnableMfaRequest { TotpCode = TestTotp.Code(setup.Data!.SecretBase32) }));
        Assert.True(enabled.IsSuccess, enabled.ErrorCode);
        // The codes that are answered are the ones that were stored.
        Assert.True(await InServiceAsync(host, factors => factors.UseBackupCodeAsync(person.Id, enabled.Data!.Codes[0])));
        await ForgetUsedCodesAsync(host);
        var regenerated = await LoseAsync(factors => factors.RegenerateBackupCodesAsync(person.Id, TestTotp.Code(setup.Data!.SecretBase32)));
        Assert.True(regenerated.IsSuccess, regenerated.ErrorCode);
        Assert.True(await InServiceAsync(host, factors => factors.UseBackupCodeAsync(person.Id, regenerated.Data!.Codes[0])));

        var other = await CreatePersonAsync(host);
        var code = await EmailCodeAsync(host, other);
        var byEmail = await LoseAsync(factors => factors.EnableEmailOtpAsync(other.Id, new EnableEmailMfaRequest { Code = code }));
        Assert.True(byEmail.IsSuccess, byEmail.ErrorCode);

        async Task<T> LoseAsync<T>(Func<IMfaService, Task<T>> change)
        {
            lost.Next = db => db.ChangeTracker.Entries<UserMfaCredential>().Any();
            var result = await InServiceAsync(host, change);
            Assert.Null(lost.Next);
            return result;
        }
    }

    /// <summary>Signing in again would not help whoever already has the factor: they are told so.</summary>
    [RelationalFact]
    public async Task FactorEnabledMeanwhileInAnotherTab_IsSaidToBeEnabled()
    {
        var before = new BeforeCommit { When = db => db.ChangeTracker.Entries<UserMfaCredential>().Any(entry => entry.Entity.IsEnabled) };
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(before))));
        foreach (var what in new[] { "new authenticator", "authenticator", "email" })
        {
            var person = await CreatePersonAsync(host);
            var secret = (await InServiceAsync(host, factors => factors.SetupTotpAsync(person.Id))).Data!.SecretBase32;
            var code = await EmailCodeAsync(host, person);
            Func<IMfaService, Task<string?>> authenticator = async factors => (await factors.EnableTotpAsync(person.Id, new EnableMfaRequest { TotpCode = TestTotp.Code(secret) })).ErrorCode;
            Func<IMfaService, Task<string?>> email = async factors => (await factors.EnableEmailOtpAsync(person.Id, new EnableEmailMfaRequest { Code = code })).ErrorCode;
            Func<IMfaService, Task<string?>> late = what switch
            {
                "new authenticator" => async factors => (await factors.SetupTotpAsync(person.Id)).ErrorCode,
                "authenticator" => authenticator,
                _ => email
            };
            Task<string?>? meanwhile = null;
            before.Next = session => BeforeCommit.UntilItWaitsAsync(host, session, meanwhile = InServiceAsync(host, late));

            var first = await InServiceAsync(host, what == "email" ? authenticator : email);

            Assert.Null(before.Next);
            Assert.True(string.IsNullOrEmpty(first), first);
            Assert.Equal((what, "MFA_ALREADY_ENABLED"), (what, await meanwhile!));
            // And it stays as the first tab left it.
            var kept = await InDatabaseAsync(host, db => db.UserMfaCredentials.SingleAsync(factor => factor.UserId == person.Id));
            Assert.Equal((true, what == "email" ? MfaMethod.Totp : MfaMethod.EmailOtp), (kept.IsEnabled, kept.Method));
        }
    }

    private static async Task<T> InServiceAsync<T>(WebApplicationFactory<Program> host, Func<IMfaService, Task<T>> work)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<IMfaService>());
    }

    private static async Task<string> EmailCodeAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await InServiceAsync(host, factors => factors.SetupEmailOtpAsync(person.Id));
        await using var scope = host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ITransientStateStore>().GetAsync(MfaStatePurposes.EmailOtpSetup, person.Id.ToString()))!;
    }

    /// <summary>Each code works once, and enabling the factor used the one of now.</summary>
    private static Task ForgetUsedCodesAsync(WebApplicationFactory<Program> host) => InDatabaseAsync(host, async db =>
    {
        db.TransientStates.RemoveRange(await db.TransientStates.Where(state => state.Purpose == MfaStatePurposes.TotpStepUsed).ToListAsync());
        return await db.SaveChangesAsync();
    });
}
