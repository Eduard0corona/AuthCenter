using System.Net;
using System.Text.Json;
using AuthCenter.Client;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An organization's application on the shipped .NET SDK, against the real server and with the notices
/// that its outbox delivers: whoever signs out of it and stays in AuthCenter can enter again.
/// </summary>
[Trait("Category", "Conformance")]
public sealed class ExternalApplicationSdkTests(ExternalApplicationSdkTests.SdkHost host) : IClassFixture<ExternalApplicationSdkTests.SdkHost>
{
    private const string Origin = "https://app.example.test";

    /// <summary>AuthCenter on SQL Server, which the outbox needs, with the application at the other end of the notices.</summary>
    public sealed class SdkHost : IDisposable
    {
        private readonly SqlServerWebApplicationFactory _root = new(new Dictionary<string, string>(ApplicationJoinHosts.SelfService.ToDictionary(item => item.Key, item => item.Value!))
        {
            ["Jwt:Issuer"] = HttpsAuthCenterFactory.Authority, ["Oidc:PublicOrigin"] = HttpsAuthCenterFactory.Authority
        });
        private readonly Lazy<WebApplicationFactory<Program>> _authCenter;

        public SdkHost() => _authCenter = new(() => _root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services
            .AddHttpClient(BackchannelLogoutQueue.OrganizationHttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ToTheApplication(this)))));

        public WebApplicationFactory<Program> AuthCenter => _authCenter.Value;
        public TestServer? Application { get; set; }

        public void Dispose()
        {
            if (_authCenter.IsValueCreated)
                _root.Dispose();
        }

        private sealed class ToTheApplication(SdkHost host) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                using var application = new HttpMessageInvoker(host.Application!.CreateHandler());
                return await application.SendAsync(request, ct);
            }
        }
    }

    [RelationalFact]
    public Task AnsweringThePage_EndsTheSessionOpenBefore_AndNotTheNextOne() => EndsOnlyTheSessionBeforeAsync(async shop =>
    {
        var page = (await shop.Browser.GetAsync($"/oauth/logout?client_id={shop.App.ClientId}")).Headers.Location!.OriginalString;
        Assert.StartsWith("/logout?logout_id=", page);
        await DataAsync(await shop.Browser.PostAsync($"/oauth/logout/{page[(page.IndexOf('=') + 1)..]}/keep", null));
    });

    [RelationalFact]
    public Task LeavingFromThePortal_EndsTheSessionOpenBefore_AndNotTheNextOne() => EndsOnlyTheSessionBeforeAsync(async shop =>
    {
        var grant = Assert.Single((await DataAsync(await shop.Browser.GetAsync("/oauth/consents"))).EnumerateArray());
        Assert.True((await shop.Browser.DeleteAsync($"/oauth/consents/{grant.GetProperty("id").GetGuid()}")).IsSuccessStatusCode);
    });

    [RelationalFact]
    public async Task SigningOutFromTheApplication_LetsThePersonBackIn()
    {
        await using var shop = await OpenAsync();
        Assert.Equal(HttpStatusCode.OK, await shop.EnterAsync());
        using var session = JsonDocument.Parse(await shop.InTheApplication.GetStringAsync("/auth/session"));

        var toAuthCenter = await shop.InTheApplication.GetAsync(session.RootElement.GetProperty("logoutUrl").GetString());
        var page = (await shop.Browser.GetAsync(toAuthCenter.Headers.Location)).Headers.Location!.OriginalString;
        Assert.StartsWith("/logout?logout_id=", page);
        var back = (await DataAsync(await shop.Browser.PostAsync($"/oauth/logout/{page[(page.IndexOf('=') + 1)..]}/keep", null))).GetProperty("redirectUrl").GetString()!;
        Assert.StartsWith($"{Origin}/signout-callback-authcenter?state=", back);
        Assert.Equal("/", (await shop.InTheApplication.GetAsync(back)).Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await shop.InTheApplication.GetAsync("/auth/session")).StatusCode);
        await DeliveredAsync();

        Assert.Equal(HttpStatusCode.OK, await shop.EnterAsync());
        Assert.Equal(1, await shop.AuthCenterSessionsAsync());
    }

    // --- Steps -----------------------------------------------------------------------------------

    private async Task EndsOnlyTheSessionBeforeAsync(Func<Shop, Task> signOutAsync)
    {
        await using var shop = await OpenAsync();
        Assert.Equal(HttpStatusCode.OK, await shop.EnterAsync());
        // The SDK compares whole seconds.
        await Task.Delay(TimeSpan.FromSeconds(1.1));

        await signOutAsync(shop);
        await DeliveredAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await shop.InTheApplication.GetAsync("/auth/session")).StatusCode);
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        Assert.Equal(HttpStatusCode.OK, await shop.EnterAsync());
        Assert.Equal(1, await shop.AuthCenterSessionsAsync());
    }

    /// <summary>A person with a browser, signed in to AuthCenter, and the application they enter.</summary>
    private sealed record Shop(ExternalApp App, OrganizationPerson Person, WebApplication Sdk, HttpClient Browser, HttpClient InTheApplication) : IAsyncDisposable
    {
        /// <summary>Signs in from the application, accepting if asked, and answers what its session does.</summary>
        public async Task<HttpStatusCode> EnterAsync()
        {
            var login = await InTheApplication.GetAsync("/auth/login");
            var answer = await Browser.GetAsync(login.Headers.Location);
            if (answer.Headers.Location?.OriginalString is { } asked && asked.StartsWith("/login?interaction_id=", StringComparison.Ordinal))
                answer = await Browser.GetAsync((await DataAsync(await CompleteAsync(Browser, InteractionId(asked)))).GetProperty("redirectUrl").GetString());
            Assert.Equal("/", (await SdkContractTests.DeliverAuthorizationResponseAsync(InTheApplication, answer)).Headers.Location?.OriginalString);
            return (await InTheApplication.GetAsync("/auth/session")).StatusCode;
        }

        /// <summary>Those the person ever opened: entering again did not need another.</summary>
        public Task<int> AuthCenterSessionsAsync() =>
            InDatabaseAsync(App.Host, db => db.RefreshTokens.CountAsync(token => token.UserId == Person.Id && token.OAuthClientId == null && token.RevokedAt == null));

        public async ValueTask DisposeAsync()
        {
            Browser.Dispose();
            InTheApplication.Dispose();
            await Sdk.DisposeAsync();
        }
    }

    private async Task<Shop> OpenAsync()
    {
        var app = await RegisterExternalAsync(host.AuthCenter);
        var person = await CreatePersonAsync(host.AuthCenter);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer(options => options.BaseAddress = new Uri(Origin));
        builder.Logging.ClearProviders();
        builder.Services.AddAuthCenterBff(new AuthCenterBffOptions
        {
            Authority = new Uri(HttpsAuthCenterFactory.Authority), ClientId = app.ClientId, ClientSecret = app.Secret!, Scopes = ["openid", "profile", "email", "offline_access"]
        });
        builder.Services.Configure<OpenIdConnectOptions>(
            AuthCenterBffDefaults.OpenIdConnectScheme, options => options.BackchannelHttpHandler = app.Host.Server.CreateHandler());
        builder.Services.AddHttpClient<AuthCenterClient>().ConfigurePrimaryHttpMessageHandler(() => app.Host.Server.CreateHandler());
        var sdk = builder.Build();
        sdk.UseAuthentication();
        sdk.UseAuthorization();
        sdk.MapAuthCenterBff();
        await sdk.StartAsync();
        host.Application = sdk.GetTestServer();

        var inTheApplication = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = sdk.GetTestServer().CreateHandler() }) { BaseAddress = new Uri(Origin) };
        return new Shop(app, person, sdk, await SignedInAsync(person, app), inTheApplication);
    }

    /// <summary>Waits for AuthCenter to deliver what it has to tell.</summary>
    private async Task DeliveredAsync()
    {
        for (var attempt = 0; attempt < 150 && await PendingAsync() > 0; attempt++)
            await Task.Delay(100);
        Assert.Equal(0, await PendingAsync());

        Task<int> PendingAsync() => InDatabaseAsync(host.AuthCenter, db => db.OutboxMessages.CountAsync(message => message.Type.StartsWith(BackchannelLogoutQueue.OrganizationMessageTypePrefix) && message.ProcessedAt == null));
    }
}
