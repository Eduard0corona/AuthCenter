using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An application of AuthCenter's own that does not admit passwords is not entered with one that was
/// written in the panel of organizations or in an application of theirs: it asks to sign in again.
/// </summary>
public sealed class OutsidePasswordSessionTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    internal const string NoPassive = "urn:oasis:names:tc:SAML:2.0:status:NoPassive";
    private const string MultiFactor = DomainConstants.AuthenticationContextClasses.MultiFactor;

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    /// <summary>In the panel the password comes with a second factor, which does not make it serve either.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasswordFromOutside_AsksAgain(bool panel)
    {
        var app = await PasswordlessAsync();
        var person = await InsideAsync(app);
        using var browser = await SignedInOutsideAsync(person, panel);

        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, app, prompt: "none"))["error"]);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));

        Assert.True((await DetailsAsync(browser, interaction)).GetProperty("requiresReauthentication").GetBoolean());
        Assert.Equal("LOGIN_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        Assert.Equal("LOGIN_REQUIRED", await ErrorCodeAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null)));

        // The link signs the same browser in, and from then on nothing is asked.
        await SignInWithLinkAsync(browser, person, app);
        Assert.False((await DetailsAsync(browser, interaction)).GetProperty("requiresReauthentication").GetBoolean());
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app, prompt: "none"))["code"].ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasswordFromOutside_AsksAgain_BySaml(bool panel)
    {
        var app = await PasswordlessAsync();
        var entityId = await RegisterSamlAsync(app);
        var person = await InsideAsync(app);
        using var browser = await SignedInOutsideAsync(person, panel);

        Assert.Equal(NoPassive, await StatusAsync(await browser.GetAsync(SignInRequest(entityId, passive: true))));
        var start = await browser.GetAsync(SignInRequest(entityId));
        Assert.StartsWith("/login?saml_interaction=", start.Headers.Location?.OriginalString);
        var interaction = Uri.UnescapeDataString(start.Headers.Location!.OriginalString["/login?saml_interaction=".Length..]);

        Assert.Equal("LOGIN_REQUIRED", await ErrorCodeAsync(await browser.PostAsync($"/saml/idp/interactions/{interaction}/complete", null)));
        Assert.Equal("LOGIN_REQUIRED", await ErrorCodeAsync(await browser.PostAsync($"/saml/idp/interactions/{interaction}/step-up", null)));

        await SignInWithLinkAsync(browser, person, app);
        var completed = await DataAsync(await browser.PostAsync($"/saml/idp/interactions/{interaction}/complete", null));
        Assert.EndsWith(":Success", await StatusAsync(await browser.GetAsync(completed.GetProperty("redirectUrl").GetString())));
        Assert.EndsWith(":Success", await StatusAsync(await browser.GetAsync(SignInRequest(entityId, passive: true))));
    }

    /// <summary>
    /// The stepped-up session would look like one whose password was written in that application, and
    /// would then open the one that admits none.
    /// </summary>
    [Fact]
    public async Task SecondFactorInAnotherInternalApplication_DoesNotHideWhereThePasswordWasWritten()
    {
        var other = await CreateInternalClientAsync(On);
        var app = await PasswordlessAsync();
        var person = await InsideAsync(app, other);
        using var browser = await SignedInOutsideAsync(person, panel: false);
        var secret = await EnableTotpAsync(On, person);
        var interaction = InteractionId(await AuthorizeAsync(browser, other));

        Assert.Equal("LOGIN_REQUIRED", await ErrorCodeAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null)));
        Assert.Equal("LOGIN_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, interaction)));

        // Its password written there, with the second factor, serves both, as always.
        await SignInWithPasswordAsync(browser, person, other.Code, secret);
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app, prompt: "none"))["code"].ToString());
    }

    [Fact]
    public async Task SecondFactorInAnOrganizationsApplication_IsStillAdded()
    {
        var external = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInOutsideAsync(person, panel: false);
        await EnableTotpAsync(On, person);
        var interaction = InteractionId(await AuthorizeAsync(browser, external, acr: MultiFactor));

        var stepUp = await DataAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null));

        Assert.True(stepUp.GetProperty("requiresMfa").GetBoolean());
    }

    [Fact]
    public async Task PasskeyInThePanel_Serves()
    {
        var app = await PasswordlessAsync();
        var person = await InsideAsync(app);
        using var browser = await SignedInOutsideAsync(person, panel: true);
        await InDatabaseAsync(On, async db =>
        {
            // As a passkey in the panel leaves it.
            var session = await db.RefreshTokens.SingleAsync(item => item.UserId == person.Id && item.RevokedAt == null);
            session.AuthenticationMethods = $"{DomainConstants.AuthenticationMethods.ProofOfPossession} {DomainConstants.AuthenticationMethods.MultiFactor}";
            return await db.SaveChangesAsync();
        });

        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app, prompt: "none"))["code"].ToString());
    }

    [Fact]
    public async Task PasswordInAnotherInternalApplication_Serves()
    {
        var other = await CreateInternalAsync(On);
        var app = await PasswordlessAsync();
        var person = await InsideAsync(app, other);
        using var browser = await SignedInAsync(person, other);

        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app, prompt: "none"))["code"].ToString());
    }

    [Fact]
    public async Task ApplicationThatAdmitsPasswords_AcceptsOneFromOutside()
    {
        var app = await CreateInternalClientAsync(On);
        var person = await InsideAsync(app);
        using var browser = await SignedInOutsideAsync(person, panel: true);

        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app, prompt: "none"))["code"].ToString());
    }

    [Fact]
    public async Task WithoutAccess_IsDeniedAsBefore()
    {
        var app = await PasswordlessAsync();
        using var browser = await SignedInOutsideAsync(await CreatePersonAsync(On), panel: true);

        Assert.Equal("access_denied", Answer(await AuthorizeAsync(browser, app))["error"]);
    }

    // --- Steps -----------------------------------------------------------------------------------

    private async Task<ExternalApp> PasswordlessAsync()
    {
        var app = await CreateInternalClientAsync(On);
        await ConfigureAsync(app, settings => (settings.AllowPasswordLogin, settings.AllowMagicLink) = (false, true));
        return app;
    }

    private async Task<OrganizationPerson> InsideAsync(params ExternalApp[] apps)
    {
        var person = await CreatePersonAsync(On);
        foreach (var app in apps)
            await GiveAccessAsync(person, app);
        return person;
    }

    private async Task<HttpClient> SignedInOutsideAsync(OrganizationPerson person, bool panel)
    {
        var code = DomainConstants.SystemCodes.Organizations;
        string? secret = null;
        if (panel)
        {
            // The panel always asks for a second factor.
            await SetPanelAccessAsync(On, person, active: true);
            secret = await EnableTotpAsync(On, person);
        }
        else
        {
            var external = await RegisterExternalAsync(On);
            await GiveAccessAsync(person, external);
            code = external.Code;
        }
        var browser = BrowserOf(On);
        await SignInWithPasswordAsync(browser, person, code, secret);
        return browser;
    }

    private static async Task SignInWithPasswordAsync(HttpClient browser, OrganizationPerson person, string code, string? secret)
    {
        var session = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", new LoginRequest { Email = person.Email, Password = person.Password, ApplicationCode = code }));
        if (secret is not null)
            session = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest
            {
                MfaPendingToken = session.GetProperty("mfaPendingToken").GetString()!, TotpCode = TestTotp.Code(secret)
            }));
        UseCsrf(browser, session);
    }

    private async Task SignInWithLinkAsync(HttpClient browser, OrganizationPerson person, ExternalApp app)
    {
        // Without the second factor of the panel, whose code works only once in its thirty seconds.
        await InDatabaseAsync(On, async db =>
        {
            db.UserMfaCredentials.RemoveRange(await db.UserMfaCredentials.Where(item => item.UserId == person.Id).ToListAsync());
            return await db.SaveChangesAsync();
        });
        await using var scope = On.Services.CreateAsyncScope();
        var token = scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateMagicLinkToken(person.Id, app.Code);
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { token })));
    }

    internal static async Task<string> RegisterSamlAsync(ExternalApp app)
    {
        var entityId = $"https://sp.example.test/{Guid.NewGuid():N}";
        using var admin = await AdministratorAsync(app.Host);
        await DataAsync(await admin.PostAsJsonAsync("/api/saml/service-providers", new
        {
            applicationSystemId = app.Id, name = "SAML " + app.Code, entityId, assertionConsumerServiceUrls = new[] { "https://sp.example.test/acs" },
            nameIdFormat = "urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress", attributes = Array.Empty<object>()
        }));
        return entityId;
    }

    internal static string SignInRequest(string entityId, bool passive = false)
    {
        var xml = $"""<samlp:AuthnRequest xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="_{Guid.NewGuid():N}" Version="2.0" IssueInstant="{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'}" Destination="{HttpsAuthCenterFactory.Authority}/saml/idp/sso" IsPassive="{(passive ? "true" : "false")}"><saml:Issuer>{entityId}</saml:Issuer></samlp:AuthnRequest>""";
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(xml));
        return "/saml/idp/sso?SAMLRequest=" + Uri.EscapeDataString(Convert.ToBase64String(output.ToArray()));
    }

    /// <summary>The last status code of the answer that the page posts to the application.</summary>
    internal static async Task<string> StatusAsync(HttpResponseMessage response)
    {
        var html = await response.Content.ReadAsStringAsync();
        var field = Regex.Match(html, "name=\"SAMLResponse\" value=\"([^\"]*)\"");
        Assert.True(response.StatusCode == HttpStatusCode.OK && field.Success, $"{(int)response.StatusCode} {response.Headers.Location}: {html}");
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(WebUtility.HtmlDecode(field.Groups[1].Value)));
        return Regex.Matches(xml, "StatusCode Value=\"([^\"]+)\"").Last().Groups[1].Value;
    }
}
