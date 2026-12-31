using System.Net;
using System.Net.Http.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>Deleting an account leaves nothing of what other providers said about the person, and signing in with them brings nothing back.</summary>
public sealed class DeletedAccountTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Google = DomainConstants.Providers.Google;
    private const string Picture = "https://google.test/picture.png";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ItsLinkedIdentities_AreForgotten(bool byAdministrator) => CheckForgottenAsync(hosts.SwitchedOn, byAdministrator);

    /// <summary>Only here the pair of provider and subject is unique.</summary>
    [RelationalFact]
    public async Task ItsLinkedIdentities_AreForgotten_OnSqlServer()
    {
        await CheckForgottenAsync(hosts.SqlServer, byAdministrator: false);
        await CheckForgottenAsync(hosts.SqlServer, byAdministrator: true);
    }

    private static async Task CheckForgottenAsync(WebApplicationFactory<Program> root, bool byAdministrator)
    {
        await using var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IGoogleAuthService, AnyGoogleAccount>())));
        var application = await CreateOpenApplicationAsync(host);
        var email = $"google-{Guid.NewGuid():N}@example.com";
        using var client = host.CreateClient();
        Task<HttpResponseMessage> SignInAsync() =>
            client.PostAsJsonAsync("/api/auth/google", new GoogleLoginRequest { IdToken = email, ApplicationCode = application });
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync()).StatusCode);
        var userId = await InDatabaseAsync(host, db => db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync());
        var stranger = await CreatePersonAsync(host);
        var unlinked = await AddIdentityAsync(host, userId, email, isActive: false);
        var foreign = await AddIdentityAsync(host, stranger.Id, email, isActive: true);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var deletion = byAdministrator
                ? await scope.ServiceProvider.GetRequiredService<IUserAccessService>().AdminDeleteUserAsync(userId)
                : await scope.ServiceProvider.GetRequiredService<IAccountManagementService>().DeleteAccountAsync(userId, new DeleteAccountRequest { ConfirmDeletion = true });
            Assert.True(deletion.IsSuccess, deletion.Message);
        }
        await AssertForgottenAsync();

        Assert.Equal("USER_INACTIVE", await ErrorCodeAsync(await SignInAsync()));
        await AssertForgottenAsync();
        Assert.False(await InDatabaseAsync(host, db => db.Users.AnyAsync(user => user.Email == email)));

        async Task AssertForgottenAsync()
        {
            var user = await InDatabaseAsync(host, db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(item => item.Id == userId));
            Assert.Null(user.PictureUrl);
            var identities = await InDatabaseAsync(host, db => db.ExternalIdentityProviders.AsNoTracking().Where(item => item.UserId == userId).ToListAsync());
            // Also the one that the person had unlinked.
            Assert.Equal(new[] { Subject(email), unlinked }.Order(), identities.Select(identity => identity.ProviderUserId).Order());
            Assert.All(identities, identity => Assert.Equal((user.Email, null, null), (identity.Email, identity.DisplayName, identity.PictureUrl)));
            var other = await InDatabaseAsync(host, db => db.ExternalIdentityProviders.AsNoTracking().SingleAsync(item => item.ProviderUserId == foreign));
            Assert.Equal((email, "Google Person", Picture), (other.Email, other.DisplayName, other.PictureUrl));
        }
    }

    private static async Task<string> AddIdentityAsync(WebApplicationFactory<Program> host, Guid userId, string email, bool isActive)
    {
        var subject = Guid.NewGuid().ToString("N");
        await InDatabaseAsync(host, db =>
        {
            db.ExternalIdentityProviders.Add(new ExternalIdentityProvider
            {
                Id = Guid.NewGuid(), UserId = userId, Provider = Google, ProviderUserId = subject, Email = email,
                DisplayName = "Google Person", PictureUrl = Picture, LinkedAt = DateTime.UtcNow, IsActive = isActive
            });
            return db.SaveChangesAsync();
        });
        return subject;
    }

    private static async Task<string> CreateOpenApplicationAsync(WebApplicationFactory<Program> host)
    {
        var code = $"OPEN{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        await InDatabaseAsync(host, db =>
        {
            db.ApplicationSystems.Add(new ApplicationSystem
            {
                Id = Guid.NewGuid(), Code = code, Name = code, IsActive = true, CreatedAt = DateTime.UtcNow,
                RegistrationSettings = new ApplicationRegistrationSettings
                {
                    Id = Guid.NewGuid(), RegistrationMode = ApplicationRegistrationMode.Open, AllowGoogleLogin = true, CreatedAt = DateTime.UtcNow
                }
            });
            return db.SaveChangesAsync();
        });
        return code;
    }

    private static string Subject(string email) => $"google-{email}";

    private sealed class AnyGoogleAccount : IGoogleAuthService
    {
        public Task<GoogleTokenPayload?> ValidateIdTokenAsync(string idToken, CancellationToken ct = default) =>
            Task.FromResult<GoogleTokenPayload?>(new() { Subject = Subject(idToken), Email = idToken, EmailVerified = true, Name = "Google Person", PictureUrl = Picture });
    }
}
