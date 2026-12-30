using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.AddressProofSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Somebody registered first with the address of another person, and waits for its owner to prove the address
/// for them. The owner does what the emails that arrive ask for.
/// </summary>
public sealed class SquattedAddressTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- An application without passwords ------------------------------------------------------

    [Theory]
    [InlineData("Open", false)]
    [InlineData("Open", true)]
    [InlineData("InviteOnly", false)]
    [InlineData("InviteOnly", true)]
    public Task AskingForTheLink_GivesTheStrangerNothing(string entry, bool isInvited) => CheckAsync(On, entry, isInvited);

    [RelationalFact] public Task AskingForTheLink_GivesTheStrangerNothing_OnSqlServer() => CheckAsync(hosts.SqlServer, "InviteOnly", isInvited: true);

    private static async Task CheckAsync(WebApplicationFactory<Program> host, string entry, bool isInvited)
    {
        using var company = await CompanyAsync(host);
        await DataAsync(await company.Client.PutAsJsonAsync($"/api/organizations/{company.Organization}/applications/{company.App.Id}/access", new { entry, allowEmailLink = true }));
        var elsewhere = await InternalAsync(host);
        var stranger = Newcomer(NewEmail());
        var owner = stranger with { FullName = "Ana Prueba", Password = TestSecretGenerator.CreatePassword() };
        using var strangers = BrowserOf(host);
        UsingCsrf(strangers, await DataAsync(await RegisterElsewhereAsync(strangers, stranger, elsewhere)));
        if (isInvited)
            await InviteAsync(company, stranger.Email);
        using var browser = BrowserOf(host);

        // The owner does what each email asks for, until one signs them in or none comes.
        await AskUntilTheyEnterAsync(host, browser, owner, company.App.Code);

        Assert.True((await UserAsync(host, stranger.Email)).EmailConfirmed);
        // Neither their password nor the session that they had serve in any application.
        using var again = BrowserOf(host);
        var signedIn = await again.PostAsJsonAsync("/ui-api/session/login", Login(stranger, elsewhere));
        Assert.False(signedIn.IsSuccessStatusCode, await WhatTheyGetAsync(again, signedIn, company.App));
        Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(signedIn));
        Assert.Equal(HttpStatusCode.Unauthorized, (await strangers.GetAsync("/ui-api/session")).StatusCode);

        // The owner is in, or is not, as anybody else.
        if (entry == "InviteOnly" && !isInvited)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
            return;
        }
        UsingCsrf(browser, await DataAsync(await browser.GetAsync("/ui-api/session")));
        AssertIsOf(owner, await EnterAndExchangeAsync(browser, company.App));
        await AssertInAsync(company, (await UserAsync(host, owner.Email)).Id);
    }

    /// <summary>The panel takes passwords and links, and registering in it lets the stranger into it: its link must not confirm what they chose either.</summary>
    [Fact]
    public async Task AskingForTheLinkOfThePanel_GivesTheStrangerNothing()
    {
        var app = PanelOf(On);
        var stranger = Newcomer(NewEmail());
        var owner = stranger with { Password = TestSecretGenerator.CreatePassword() };
        using var strangers = BrowserOf(On);
        await DataAsync(await RegisterElsewhereAsync(strangers, stranger, app));
        using var browser = BrowserOf(On);
        var before = (await MailsAsync(On, owner.Email)).Count;

        await AskForTheLinkAsync(browser, owner.Email, app.Code);

        var mail = Assert.Single((await MailsAsync(On, owner.Email)).Skip(before));
        Assert.Equal(("password-reset", PasswordEmailReason.SignInLinkRequested), (mail.Kind, mail.PasswordReason));
        Assert.True((await ResetAsync(browser, owner.Email, mail.Secret, owner.Password)).IsSuccessStatusCode);
        Assert.True((await UserAsync(On, owner.Email)).EmailConfirmed);
        using var again = BrowserOf(On);
        Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(await again.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app))));
        // From now on it is the link.
        await AskForTheLinkAsync(browser, owner.Email, app.Code);
        Assert.Equal("magic-link", (await MailsAsync(On, owner.Email)).Last().Kind);
    }

    /// <summary>What an account that has nothing to steal is asked for: only that the address is theirs.</summary>
    [Fact]
    public async Task WithoutAPassword_ItIsTheConfirmation()
    {
        using var company = await PasswordlessAsync();
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        await ChangeAccountAsync(person, user => (user.HasLocalPassword, user.PasswordHash) = (false, null));
        using var browser = BrowserOf(On);

        await AskForTheLinkAsync(browser, person.Email, company.App.Code);

        Assert.Equal("email-confirmation", Assert.Single(await MailsAsync(On, person.Email)).Kind);
    }

    /// <summary>Nobody is told whether there is an account, nor what is missing in it: neither what they read nor how often they may ask.</summary>
    [Fact]
    public async Task ThePage_AnswersTheSameToEverybody()
    {
        using var company = await PasswordlessAsync();
        var (squatted, confirmed) = (await CreatePersonAsync(On, emailConfirmed: false), await CreatePersonAsync(On));
        var answers = new HashSet<string>();
        foreach (var email in new[] { squatted.Email, confirmed.Email, NewEmail() })
        {
            using var browser = BrowserOf(On);
            var answer = await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = email, ApplicationCode = company.App.Code });
            var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync()).RootElement.EnumerateObject().Where(field => field.Name is not ("traceId" or "timestamp"));
            answers.Add($"{(int)answer.StatusCode} {string.Join(", ", body)}");
        }
        Assert.Single(answers);
        Assert.StartsWith("200 ", answers.Single());
    }

    /// <summary>The email that anybody can ask for with the address of another serves nobody but its owner, and says why it came.</summary>
    [Fact]
    public async Task TheEmail_SaysWhyItCame_AndRepeatsNothingOfTheStranger()
    {
        using var company = await PasswordlessAsync();
        var stranger = await CreatePersonAsync(On, emailConfirmed: false);
        using var browser = BrowserOf(On);

        await AskForTheLinkAsync(browser, stranger.Email, company.App.Code);

        var mail = Assert.Single(await MailsAsync(On, stranger.Email));
        Assert.Equal(("password-reset", null, (await NamesAsync(company)).Application, EmailLanguage.Spanish, PasswordEmailReason.SignInLinkRequested),
            (mail.Kind, mail.ToName, mail.ApplicationName, mail.Language, mail.PasswordReason));
        Assert.Contains($"/reset-password?application={company.App.Code}", mail.ActionUrl);
    }

    // --- Every door ----------------------------------------------------------------------------

    public static TheoryData<string, bool> Doors
    {
        get
        {
            var doors = new TheoryData<string, bool>();
            foreach (var door in new[] { "registering", "the confirmation again", "the confirmation again, from an organization's", "the link", "the link of an organization's" })
            {
                doors.Add(door, true);
                doors.Add(door, false);
            }
            return doors;
        }
    }

    /// <summary>With a password or without one, and with everything that a session can add.</summary>
    [Theory]
    [MemberData(nameof(Doors))]
    public async Task FollowingTheEmails_LeavesTheStrangerNoWayIn(string door, bool hasPassword)
    {
        await using var host = Stranger.WithGoogle(On);
        await CheckDoorAsync(host, door, hasPassword, withPasskey: false);
    }

    [RelationalFact]
    public async Task FollowingTheEmails_LeavesTheStrangerNoWayIn_NorTheirPasskey_OnSqlServer()
    {
        await using var host = Stranger.WithGoogle(hosts.SqlServer);
        foreach (var row in Doors)
            await CheckDoorAsync(host, (string)row[0], (bool)row[1], withPasskey: true);
    }

    private static async Task CheckDoorAsync(WebApplicationFactory<Program> host, string door, bool hasPassword, bool withPasskey)
    {
        var app = await InternalAsync(host);
        await ConfigureAsync(app, settings => settings.AllowMagicLink = true);
        using var stranger = await Stranger.RegisterAsync(app, Newcomer(NewEmail()), hasPassword, withPasskey);
        var owner = stranger.Person with { FullName = "Ana Prueba", Password = TestSecretGenerator.CreatePassword() };
        using var browser = BrowserOf(host);
        using var company = door.Contains("organization") ? await PasswordlessAsync(host) : null;
        var code = company?.App.Code ?? app.Code;

        if (door == "registering")
            await DataAsync(await RegisterElsewhereAsync(browser, owner, app));
        else if (door.Contains("link"))
            await AskForTheLinkAsync(browser, owner.Email, code);
        else
            await AskForTheConfirmationAsync(browser, owner.Email, code);
        // The one that came for it first, and then those that were already there: the last ones serve no more.
        var followed = new List<string>();
        foreach (var mail in (await MailsAsync(host, owner.Email)).Where(mail => mail.Kind != "security-notice").Reverse())
            followed.Add($"{mail.Kind}: {await ErrorCodeAsync(await FollowAsync(browser, mail, owner)) ?? "done"}");

        Assert.True((await UserAsync(host, owner.Email)).EmailConfirmed, string.Join(", ", followed));
        Assert.True(await stranger.WaysInAsync() is { Count: 0 }, $"The stranger still enters with {string.Join(", ", await stranger.WaysInAsync())}. The owner followed {string.Join(", ", followed)}.");
        Assert.EndsWith(": done", followed[0]);
        Assert.All(followed.Skip(1), item => Assert.EndsWith(": INVALID_TOKEN", item));
        using var signedIn = await SignedInAsync(owner, app);
    }

    /// <summary>
    /// The word of the provider of a company about an address links the account that has it, but not one that
    /// nobody confirmed: its session would then confirm the address with what the stranger left inside.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnteringWithTheProviderOfTheCompany_GivesTheStrangerNothing(bool hasPassword)
    {
        await using var host = Stranger.WithGoogle(On);
        var app = await InternalAsync(host);
        using var stranger = await Stranger.RegisterAsync(app, Newcomer(NewEmail()), hasPassword, withPasskey: false);
        var owner = stranger.Person with { Password = TestSecretGenerator.CreatePassword() };
        var idp = hosts.IdentityProviders.CreateOidc();
        var provider = await CreateProviderAsync(host, app, idp);
        var identity = new FakeUpstreamUser($"{Guid.NewGuid():N}", owner.Email);
        using var browser = BrowserOf(host);

        await AssertRefusedAsync(await EnterWithAsync(browser, app, idp, provider, identity), HttpStatusCode.Unauthorized, "ACCOUNT_LINKING_REQUIRED");

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
        Assert.Equal(["Google"], await LinkedAsync());
        // What the page then says: they recover it, and that makes it theirs.
        var before = (await MailsAsync(host, owner.Email)).Count;
        Assert.True((await browser.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = owner.Email, ApplicationCode = app.Code })).IsSuccessStatusCode);
        var mail = Assert.Single((await MailsAsync(host, owner.Email)).Skip(before));
        Assert.Equal(hasPassword ? "password-reset" : "email-confirmation", mail.Kind);
        var followed = await FollowAsync(browser, mail, owner);
        Assert.True(followed.IsSuccessStatusCode, await followed.Content.ReadAsStringAsync());

        var signedIn = await DataAsync(await EnterWithAsync(browser, app, idp, provider, identity));
        Assert.Equal(owner.Email, signedIn.GetProperty("user").GetProperty("email").GetString());
        Assert.Equal([$"Federation:{provider:N}"], await LinkedAsync());
        Assert.True((await UserAsync(host, owner.Email)).EmailConfirmed);
        Assert.Empty(await stranger.WaysInAsync());

        Task<List<string>> LinkedAsync() => InDatabaseAsync(host, db => db.ExternalIdentityProviders.Where(link => link.UserId == stranger.Person.Id && link.IsActive).Select(link => link.Provider).ToListAsync());
    }

    private static async Task<HttpResponseMessage> EnterWithAsync(HttpClient browser, ExternalApp app, FakeOidcProvider idp, Guid provider, FakeUpstreamUser identity)
    {
        var start = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/start", new { providerId = provider, applicationCode = app.Code }));
        var callback = await browser.GetAsync(new Uri(idp.SignIn(start.GetProperty("redirectUrl").GetString()!, identity)).PathAndQuery);
        var location = callback.Headers.Location!.OriginalString;
        return await browser.PostAsJsonAsync("/ui-api/session/federation/complete", new { handle = QueryHelpers.ParseQuery(location[location.IndexOf('?')..])["federation_result"].ToString() });
    }

    /// <summary>The account is of the stranger, who asks for the address of another person to be the one of it. Its owner has only to follow the link.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AskingForItInAChangeOfAddress_GivesTheStrangerNothing(bool hasPassword)
    {
        await using var host = Stranger.WithGoogle(On);
        var app = await InternalAsync(host);
        using var stranger = await Stranger.RegisterAsync(app, Newcomer(NewEmail()), hasPassword, withPasskey: false);
        var owner = Newcomer(NewEmail());
        var token = await ChangeOfAsync(host, stranger.Person, owner.Email);
        using var browser = BrowserOf(host);

        await AssertRefusedAsync(await ConfirmChangeAsync(browser, stranger.Person.Id, owner.Email, token), HttpStatusCode.Conflict, "ACCOUNT_PROOF_REQUIRED");
        await AssertRefusedAsync(await ConfirmChangeAsync(browser, stranger.Person.Id, owner.Email, token, owner.Password),
            hasPassword ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict, hasPassword ? "INVALID_PASSWORD" : "ACCOUNT_PROOF_REQUIRED");

        Assert.Equal(stranger.Person.Email, (await UserAsync(host, stranger.Person.Email)).Email);
        // The address is still free for its owner.
        await DataAsync(await RegisterElsewhereAsync(browser, owner, app));
        Assert.NotEqual(stranger.Person.Id, (await UserAsync(host, owner.Email)).Id);
    }

    /// <summary>One that was sent before links stopped confirming: following it would do what its email no longer does.</summary>
    [Fact]
    public async Task ALinkSentBefore_NeitherConfirmsNorEnters()
    {
        var app = await InternalAsync(On);
        await ConfigureAsync(app, settings => settings.AllowMagicLink = true);
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        await GiveAccessAsync(person, app);
        await using var scope = On.Services.CreateAsyncScope();
        var token = scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateMagicLinkToken(person.Id, app.Code);
        using var browser = BrowserOf(On);

        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { token }), HttpStatusCode.Unauthorized, "INVALID_MAGIC_LINK_TOKEN");

        Assert.False((await UserAsync(On, person.Email)).EmailConfirmed);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
    }

    /// <summary>Nobody gets more than before: only where the link would have been sent.</summary>
    [Fact]
    public async Task WhoeverHasNoAccessToAnInternalApplication_IsSentNothing()
    {
        var app = await InternalAsync(On);
        await ConfigureAsync(app, settings => settings.AllowMagicLink = true);
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        using var browser = BrowserOf(On);

        await AskForTheLinkAsync(browser, person.Email, app.Code);

        Assert.Empty(await MailsAsync(On, person.Email));
    }

    // --- The confirmation, sent again -----------------------------------------------------------

    /// <summary>
    /// Whoever registers with an address that has an account is told the same as anybody else, and the page
    /// offers to send the email again: it must not be the one that confirms what the stranger chose.
    /// </summary>
    [Theory]
    [InlineData("an application with passwords")]
    [InlineData("an application without them")]
    [InlineData("the panel")]
    public async Task AskingForTheConfirmationAgain_GivesTheStrangerNothing(string where)
    {
        using var company = where.Contains("without") ? await PasswordlessAsync() : await CompanyAsync(On, "Open");
        var app = where == "the panel" ? PanelOf(On) : company.App;
        var elsewhere = await InternalAsync(On);
        var stranger = Newcomer(NewEmail());
        var owner = stranger with { Password = TestSecretGenerator.CreatePassword() };
        using var strangers = BrowserOf(On);
        await DataAsync(await RegisterElsewhereAsync(strangers, stranger, elsewhere));
        using var browser = BrowserOf(On);
        if (!where.Contains("without"))
            Assert.True((await DataAsync(await RegisterElsewhereAsync(browser, owner, app))).GetProperty("confirmationRequired").GetBoolean());
        var before = (await MailsAsync(On, owner.Email)).Count;

        Assert.True((await browser.PostAsJsonAsync("/api/auth/resend-email-confirmation", new ResendEmailConfirmationRequest { Email = owner.Email, ApplicationCode = app.Code })).IsSuccessStatusCode);

        var mail = Assert.Single((await MailsAsync(On, owner.Email)).Skip(before));
        Assert.Equal(("password-reset", PasswordEmailReason.ConfirmationRequested), (mail.Kind, mail.PasswordReason));
        Assert.True((await ResetAsync(browser, owner.Email, mail.Secret, owner.Password)).IsSuccessStatusCode);
        Assert.True((await UserAsync(On, owner.Email)).EmailConfirmed);
        using var again = BrowserOf(On);
        Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(await again.PostAsJsonAsync("/ui-api/session/login", Login(stranger, elsewhere))));
        await DataAsync(await again.PostAsJsonAsync("/ui-api/session/login", Login(owner, elsewhere)));
    }

    /// <summary>It is safe now: whoever follows it has to prove that the account is theirs, or takes it.</summary>
    [Fact]
    public async Task FromAnInternalApplication_ItIsStillTheConfirmation()
    {
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        using var browser = BrowserOf(On);

        await browser.PostAsJsonAsync("/api/auth/resend-email-confirmation", new ResendEmailConfirmationRequest { Email = person.Email, ApplicationCode = (await InternalAsync(On)).Code });

        Assert.Equal("email-confirmation", Assert.Single(await MailsAsync(On, person.Email)).Kind);
    }

    // --- At the same time ----------------------------------------------------------------------

    /// <summary>The stranger signs in while the owner chooses the password: whatever comes first, nobody keeps a session but the owner.</summary>
    [RelationalFact]
    public async Task TheStrangerSigningInMeanwhile_KeepsNothing()
    {
        var host = hosts.SqlServer;
        using var company = await CompanyAsync(host, "Open");
        await DataAsync(await company.Client.PutAsJsonAsync($"/api/organizations/{company.Organization}/applications/{company.App.Id}/access", new { entry = "Open", allowEmailLink = true }));
        var elsewhere = await InternalAsync(host);
        for (var round = 0; round < 5; round++)
        {
            var stranger = await CreatePersonAsync(host, emailConfirmed: false);
            await GiveAccessAsync(stranger, elsewhere);
            using var browser = BrowserOf(host);
            // Two requests at once are two emails, and both serve only their owner.
            await Task.WhenAll(AskForTheLinkAsync(browser, stranger.Email, company.App.Code), AskForTheLinkAsync(browser, stranger.Email, company.App.Code));
            var mails = await MailsAsync(host, stranger.Email);
            Assert.Equal(["password-reset", "password-reset"], mails.Select(mail => mail.Kind));
            var strangers = Enumerable.Range(0, 4).Select(_ => BrowserOf(host)).ToList();

            var signingIn = strangers.Select(item => item.PostAsJsonAsync("/ui-api/session/login", Login(stranger, elsewhere))).ToList();
            var reset = await ResetAsync(browser, stranger.Email, mails[0].Secret, TestSecretGenerator.CreatePassword());
            await Task.WhenAll(signingIn);

            Assert.True(reset.IsSuccessStatusCode, await reset.Content.ReadAsStringAsync());
            foreach (var item in strangers)
                Assert.Equal(HttpStatusCode.Unauthorized, (await item.GetAsync("/ui-api/session")).StatusCode);
            // Once the password is chosen, the other link does not choose another.
            Assert.Equal("INVALID_TOKEN", await ErrorCodeAsync(await ResetAsync(browser, stranger.Email, mails[1].Secret, TestSecretGenerator.CreatePassword())));
            strangers.ForEach(item => item.Dispose());
        }
    }

    // --- Steps ---------------------------------------------------------------------------------

    private Task<Company> PasswordlessAsync() => PasswordlessAsync(On);

    private static async Task<Company> PasswordlessAsync(WebApplicationFactory<Program> host)
    {
        var company = await CompanyAsync(host);
        await DataAsync(await company.Client.PutAsJsonAsync($"/api/organizations/{company.Organization}/applications/{company.App.Id}/access", new { entry = "Open", allowEmailLink = true }));
        return company;
    }

    private static Task<HttpResponseMessage> RegisterElsewhereAsync(HttpClient browser, OrganizationPerson person, ExternalApp app) =>
        browser.PostAsJsonAsync("/ui-api/session/register", new RegisterRequest { FullName = person.FullName, Email = person.Email, Password = person.Password, ApplicationCode = app.Code });

    /// <summary>Asks for the link and does what the email that arrives says, until it is the link or there is none.</summary>
    private static async Task AskUntilTheyEnterAsync(WebApplicationFactory<Program> host, HttpClient browser, OrganizationPerson owner, string code)
    {
        for (var asked = 0; asked < 3; asked++)
        {
            var before = (await MailsAsync(host, owner.Email)).Count;
            await AskForTheLinkAsync(browser, owner.Email, code);
            if ((await MailsAsync(host, owner.Email)).Skip(before).SingleOrDefault() is not { } mail)
                return;
            var followed = await FollowAsync(browser, mail, owner);
            Assert.True(followed.IsSuccessStatusCode, await followed.Content.ReadAsStringAsync());
            if (mail.Kind == "magic-link")
                return;
        }
        Assert.Fail("No link arrived.");
    }

    /// <summary>For whoever reads the failure: how far the stranger gets.</summary>
    private static async Task<string> WhatTheyGetAsync(HttpClient browser, HttpResponseMessage signedIn, ExternalApp app)
    {
        if (!signedIn.IsSuccessStatusCode)
            return "";
        UsingCsrf(browser, await DataAsync(signedIn));
        try
        {
            var token = new JwtSecurityTokenHandler().ReadJwtToken((await EnterAndExchangeAsync(browser, app)).GetProperty("id_token").GetString());
            return $"The stranger entered the application with an id_token that says {string.Join(", ", token.Claims.Where(claim => claim.Type is "email" or "email_verified"))}.";
        }
        catch (Xunit.Sdk.XunitException)
        {
            return "The stranger signed in to the confirmed account.";
        }
    }

    private static void AssertIsOf(OrganizationPerson person, JsonElement tokens)
    {
        var claims = new JwtSecurityTokenHandler().ReadJwtToken(tokens.GetProperty("id_token").GetString()).Claims.ToLookup(claim => claim.Type, claim => claim.Value);
        Assert.Equal((person.Email, "true"), (claims["email"].Single(), claims["email_verified"].Single().ToLowerInvariant()));
    }

    private Task ChangeAccountAsync(OrganizationPerson person, Action<ApplicationUser> change) => InDatabaseAsync(On, async db =>
    {
        change((await db.Users.FindAsync(person.Id))!);
        return await db.SaveChangesAsync();
    });
}
