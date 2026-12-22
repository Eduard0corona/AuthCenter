using System.Net;
using System.Net.Http.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An account created from a social provider carries email_verified only when the provider vouches
/// for the address. A Microsoft work account's email is whatever its tenant's administrators set.
/// </summary>
public class ExternalAccountEmailVerificationTests
{
    private const string ApplicationCode = "SOCIALOPEN";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MicrosoftLogin_CreatesTheAccount_VerifiedOnlyWhenMicrosoftVouchesForTheEmail(bool emailVerified)
    {
        var email = $"microsoft-{Guid.NewGuid():N}@example.com";
        using var factory = new MicrosoftStubWebApplicationFactory(new ExternalTokenPayload
        {
            Subject = $"tenant:{Guid.NewGuid():N}",
            Email = email,
            Name = "Tenant User",
            EmailVerified = emailVerified
        });
        using var client = factory.CreateClient();
        await CreateOpenApplicationAsync(factory);

        var response = await client.PostAsJsonAsync("/api/auth/microsoft", new MicrosoftLoginRequest
        {
            IdToken = "stubbed-id-token",
            ApplicationCode = ApplicationCode
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(email);
        Assert.NotNull(user);
        Assert.Equal(emailVerified, user.EmailConfirmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestrictedEmailDomains_OnlyAcceptAnEmailTheProviderVouchesFor(bool emailVerified)
    {
        // Any Microsoft tenant can give its users an address of a domain it does not own.
        using var factory = new MicrosoftStubWebApplicationFactory(Payload(emailVerified));
        using var client = factory.CreateClient();
        await CreateOpenApplicationAsync(factory, settings => settings.AllowedEmailDomains = "example.com");

        var response = await LoginAsync(client);

        if (emailVerified)
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        else
            Assert.Equal("EMAIL_DOMAIN_NOT_ALLOWED", await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task ApplicationRequiringAConfirmedEmail_DoesNotSignInAnUnverifiedOne()
    {
        using var factory = new MicrosoftStubWebApplicationFactory(Payload(emailVerified: false));
        using var client = factory.CreateClient();
        await CreateOpenApplicationAsync(factory, settings => settings.RequireEmailConfirmation = true);

        Assert.Equal("EMAIL_NOT_CONFIRMED", await ErrorCodeAsync(await LoginAsync(client)));
        using (var scope = factory.Services.CreateScope())
            Assert.Single(await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().OutboxMessages.ToListAsync());
        // Nor on a later attempt, when the account already exists.
        Assert.Equal("EMAIL_NOT_CONFIRMED", await ErrorCodeAsync(await LoginAsync(client)));
    }

    [Fact]
    public async Task UnlinkedProvider_NoLongerSignsIn()
    {
        using var factory = new MicrosoftStubWebApplicationFactory(Payload(emailVerified: true));
        using var client = factory.CreateClient();
        await CreateOpenApplicationAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client)).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            (await db.ExternalIdentityProviders.SingleAsync()).IsActive = false;
            await db.SaveChangesAsync();
        }

        Assert.Equal("EXTERNAL_ACCOUNT_LINK_REQUIRED", await ErrorCodeAsync(await LoginAsync(client)));
    }

    private static ExternalTokenPayload Payload(bool emailVerified) => new()
    {
        Subject = $"tenant:{Guid.NewGuid():N}",
        Email = $"microsoft-{Guid.NewGuid():N}@example.com",
        Name = "Tenant User",
        EmailVerified = emailVerified
    };

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client) => client.PostAsJsonAsync("/api/auth/microsoft", new MicrosoftLoginRequest
    {
        IdToken = "stubbed-id-token",
        ApplicationCode = ApplicationCode
    });

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ApiResponse<object>>())?.ErrorCode;

    private static async Task CreateOpenApplicationAsync(AuthCenterWebApplicationFactory factory, Action<ApplicationRegistrationSettings>? configure = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var now = DateTime.UtcNow;
        var settings = new ApplicationRegistrationSettings
        {
            Id = Guid.NewGuid(),
            RegistrationMode = ApplicationRegistrationMode.Open,
            AllowMicrosoftLogin = true,
            AllowPasswordLogin = true,
            CreatedAt = now
        };
        configure?.Invoke(settings);
        db.ApplicationSystems.Add(new ApplicationSystem
        {
            Id = Guid.NewGuid(),
            Code = ApplicationCode,
            Name = ApplicationCode,
            IsActive = true,
            CreatedAt = now,
            RegistrationSettings = settings
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Replaces the Microsoft token validation, which needs Microsoft's signing keys.</summary>
    private sealed class MicrosoftStubWebApplicationFactory(ExternalTokenPayload payload) : AuthCenterWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.AddSingleton<IMicrosoftAuthService>(new StubMicrosoftAuthService(payload)));
        }
    }

    private sealed class StubMicrosoftAuthService(ExternalTokenPayload payload) : IMicrosoftAuthService
    {
        public Task<ExternalTokenPayload?> ValidateIdTokenAsync(string idToken, CancellationToken ct = default)
            => Task.FromResult<ExternalTokenPayload?>(payload);
    }
}
