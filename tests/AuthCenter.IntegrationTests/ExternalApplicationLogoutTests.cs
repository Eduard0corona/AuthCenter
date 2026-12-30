using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Signing out from an organization's application takes from it what it holds of the person in this
/// browser, and only asks about AuthCenter. An internal application still ends everything at once.
/// </summary>
public sealed class ExternalApplicationLogoutTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string SignedOut = "https://app.example.test/signout-callback-authcenter";
    private const string Confirm = "confirm";
    private const string Keep = "keep";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- With the ID token of the session --------------------------------------------------------

    [Fact]
    public async Task ExternalLogout_WithItsIdToken_EndsItsTokens_AndAsksAboutTheRest()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var (unredeemed, verifier) = await AuthorizeWithVerifierAsync(browser, app);

        var logoutId = await AskedAsync(browser, app, tokens);

        Assert.True(await IsSignedInAsync(browser));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
        Assert.Equal("code_already_used", await TokenErrorAsync(await RedeemAsync(app, Answer(unredeemed)["code"], verifier)));
        // It asked for it, so it already knows.
        Assert.Empty(await NoticesAsync(person, app));
        var asked = await PendingAsync(browser, logoutId);
        Assert.Equal(await InDatabaseAsync(On, db => db.ApplicationSystems.Where(item => item.Id == app.Id).Select(item => item.Name).SingleAsync()), asked.GetProperty("applicationName").GetString());
        Assert.Equal(await OrganizationOfAsync(app, organization => organization.Name), asked.GetProperty("organizationName").GetString());
        Assert.True(asked.GetProperty("signedOutOfApplication").GetBoolean());
        var record = Assert.Single(await SignOutRecordsAsync(person));
        Assert.Equal((await OrganizationOfAsync(app, organization => organization.Id), app.Code, SessionOf(tokens).ToString()), (record.OrganizationId!.Value, record.ApplicationCode, record.EntityId));
    }

    [Fact]
    public async Task KeepingTheSession_GoesBackToTheApplication()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await SignedInAsync(await CreatePersonAsync(On), app);
        var tokens = await EnterAndExchangeAsync(browser, app);

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, await AskedAsync(browser, app, tokens), Keep));

        Assert.True(await IsSignedInAsync(browser));
        // Without an address to go back to, they stay in AuthCenter, where they are still signed in.
        tokens = await ExchangeNextAsync(browser, app);
        Assert.Equal("/portal", await AnswerAsync(browser, await AskedAsync(browser, app, tokens, returns: false), Keep));
    }

    [Fact]
    public async Task EndingTheSession_GoesBackToo_AndEndsEverything()
    {
        var (app, other, own) = (await RegisterExternalAsync(On), await RegisterExternalAsync(On), await CreateNotifiedInternalAsync());
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, own);
        using var browser = await SignedInAsync(person, own);
        await AuthorizeAsync(browser, own);
        var (tokens, ofTheOther) = (await EnterAndExchangeAsync(browser, app), await EnterAndExchangeAsync(browser, other));

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, await AskedAsync(browser, app, tokens), Confirm));

        Assert.False(await IsSignedInAsync(browser));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(other, ofTheOther)));
        // The application they left first is not told of what it did itself.
        Assert.Empty(await NoticesAsync(person, app));
        foreach (var client in new[] { other, own })
            Assert.Equal([SessionOf(tokens)], await NoticesAsync(person, client));
        Assert.Single(await SignOutRecordsAsync(person));
    }

    /// <summary>A person uses two applications and leaves one: the other goes on, and so does the way back to the first.</summary>
    [Fact]
    public async Task OtherExternalApplication_StaysSignedIn()
    {
        var (app, other) = (await RegisterExternalAsync(On), await RegisterExternalAsync(On));
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        var (tokens, ofTheOther) = (await EnterAndExchangeAsync(browser, app), await EnterAndExchangeAsync(browser, other));

        await AnswerAsync(browser, await AskedAsync(browser, app, tokens), Keep);

        Assert.Empty(await NoticesAsync(person, other));
        using (var refreshed = await RefreshAsync(other, ofTheOther))
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        // No password and no question: AuthCenter answers at once.
        await ExchangeNextAsync(browser, app);
        await SignOutOfAuthCenterAsync(browser);
        Assert.Single(await NoticesAsync(person, other));
        // They were in it twice, and it is told of the time that it did not end itself.
        Assert.Single(await NoticesAsync(person, app));
    }

    [Fact]
    public async Task ClosedPage_LeavesTheApplicationSignedOut_AndAuthCenterOpen()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);

        var first = await AskedAsync(browser, app, tokens);
        // Whoever closed the page may press the application's button again: there is nothing left to end.
        var second = await AskedAsync(browser, app, tokens);

        Assert.NotEqual(first, second);
        Assert.True((await PendingAsync(browser, second)).GetProperty("signedOutOfApplication").GetBoolean());
        Assert.True(await IsSignedInAsync(browser));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
        Assert.Empty(await NoticesAsync(person, app));
        Assert.Single(await SignOutRecordsAsync(person));
    }

    [Fact]
    public async Task AnswerToAnOldPage_DoesNotEndTheNewEntry()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await SignedInAsync(await CreatePersonAsync(On), app);
        var logoutId = await AskedAsync(browser, app, await EnterAndExchangeAsync(browser, app));
        var again = await ExchangeNextAsync(browser, app);

        await AnswerAsync(browser, logoutId, Keep);

        using var refreshed = await RefreshAsync(app, again);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
    }

    [Fact]
    public async Task AnotherBrowserOfThePerson_StaysSignedIn()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        using var phone = await SignedInAsync(person, app);
        var (tokens, onThePhone) = (await EnterAndExchangeAsync(browser, app), await ExchangeNextAsync(phone, app));

        await AnswerAsync(browser, await AskedAsync(browser, app, tokens), Confirm);

        Assert.True(await IsSignedInAsync(phone));
        Assert.Empty(await NoticesAsync(person, app));
        using var refreshed = await RefreshAsync(app, onThePhone);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
    }

    // --- Without it ------------------------------------------------------------------------------

    /// <summary>Anybody can send a browser here with a link: nothing changes until the person answers.</summary>
    [Theory]
    [InlineData(Confirm)]
    [InlineData(Keep)]
    public async Task ExternalLogout_WithoutIdToken_ChangesNothingUntilAnswered(string answer)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);

        var logoutId = await AskedAsync(browser, app);

        Assert.False((await PendingAsync(browser, logoutId)).GetProperty("signedOutOfApplication").GetBoolean());
        Assert.Empty(await NoticesAsync(person, app));
        Assert.Empty(await SignOutRecordsAsync(person));
        var refreshed = await JsonAsync(await RefreshAsync(app, tokens));

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, answer));

        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, refreshed)));
        // Of the session, if it ended. If it goes on, of the person: they may enter again with it.
        Assert.Equal([answer == Keep ? null : SessionOf(tokens)], await NoticesAsync(person, app));
        Assert.Single(await SignOutRecordsAsync(person));
        Assert.Equal(answer == Keep, await IsSignedInAsync(browser));
    }

    /// <summary>The application may be signed in longer than the browser: its tokens are then of the person's earlier session.</summary>
    [Theory]
    [InlineData(Confirm)]
    [InlineData(Keep)]
    public async Task IdTokenOfAnEarlierSession_AsksFirst_AndThenEndsThatOneToo(string answer)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var yesterday = await SignedInAsync(person, app);
        using var today = await SignedInAsync(person, app);
        var earlier = await EnterAndExchangeAsync(yesterday, app);
        var current = await ExchangeNextAsync(today, app);

        var logoutId = await AskedAsync(today, app, earlier);

        Assert.False((await PendingAsync(today, logoutId)).GetProperty("signedOutOfApplication").GetBoolean());
        var session = SessionOf(current);
        earlier = await JsonAsync(await RefreshAsync(app, earlier));
        current = await JsonAsync(await RefreshAsync(app, current));

        await AnswerAsync(today, logoutId, answer);

        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, earlier)));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, current)));
        // One notice for both, unless one of them ended and has its own.
        Assert.Equal(answer == Keep ? [null] : [null, session], (await NoticesAsync(person, app)).Order());
        Assert.Equal(2, (await SignOutRecordsAsync(person)).Count);
        Assert.Equal(answer == Keep, await IsSignedInAsync(today));
        Assert.True(await IsSignedInAsync(yesterday));
    }

    [Fact]
    public async Task IdTokenOfAnotherPerson_EndsNothingOfTheirs()
    {
        var app = await RegisterExternalAsync(On);
        var (person, other) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        using var browser = await SignedInAsync(person, app);
        using var ofTheOther = await SignedInAsync(other, app);
        var (tokens, theirs) = (await EnterAndExchangeAsync(browser, app), await EnterAndExchangeAsync(ofTheOther, app));

        var logoutId = await AskedAsync(browser, app, theirs);
        tokens = await JsonAsync(await RefreshAsync(app, tokens));
        await AnswerAsync(browser, logoutId, Confirm);

        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
        using var refreshed = await RefreshAsync(app, theirs);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Empty(await NoticesAsync(other, app));
        Assert.Single(await NoticesAsync(person, app));
    }

    /// <summary>The organization reads its records: they must not tell it who has an account.</summary>
    [Theory]
    [InlineData(Confirm)]
    [InlineData(Keep)]
    public async Task SomebodyWhoNeverEntered_LeavesNoRecordInTheOrganization(string answer)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, await AskedAsync(browser, app), answer));

        Assert.False(await InDatabaseAsync(On, db => db.AuditLogs.AnyAsync(item => item.UserId == person.Id && item.OrganizationId != null)));
        Assert.Empty(await NoticesAsync(person, app));
    }

    // --- Without a session in the browser ----------------------------------------------------------

    /// <summary>The browser's session lasts less than the application's: there is nothing to ask, and its tokens still end.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutASession_TheIdTokenEndsWhatItNames(bool returns)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var before = await SignedInAsync(person, app);
        using var phone = await SignedInAsync(person, app);
        var (tokens, onThePhone) = (await EnterAndExchangeAsync(before, app), await ExchangeNextAsync(phone, app));
        var (unredeemed, verifier) = await AuthorizeWithVerifierAsync(before, app);
        using var browser = BrowserOf(On);

        // It says where it goes first, and there is nothing to ask besides.
        if (returns)
            Assert.True((await PendingAsync(browser, await AskedAsync(browser, app, tokens))).GetProperty("signedOutOfApplication").GetBoolean());
        else
            Assert.Equal("/login?signed_out=1", await LogoutAsync(browser, app, tokens, returns));

        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
        Assert.Equal("code_already_used", await TokenErrorAsync(await RedeemAsync(app, Answer(unredeemed)["code"], verifier)));
        Assert.Empty(await NoticesAsync(person, app));
        Assert.Equal(SessionOf(tokens).ToString(), Assert.Single(await SignOutRecordsAsync(person)).EntityId);
        // Neither the AuthCenter session nor what the application has from another one.
        Assert.True(await IsSignedInAsync(before));
        using var refreshed = await RefreshAsync(app, onThePhone);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
    }

    /// <summary>What the application has may outlive the record of the session, which is cleaned up with time.</summary>
    [Fact]
    public async Task WithoutASession_TheIdTokenOfOneAlreadyCleanedUp_StillEndsTheTokens()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var before = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(before, app);
        await InDatabaseAsync(On, async db =>
        {
            db.SingleSignOnSessionClients.RemoveRange(await db.SingleSignOnSessionClients.Where(item => item.UserId == person.Id).ToListAsync());
            db.RefreshTokens.Remove(await db.RefreshTokens.SingleAsync(item => item.Id == SessionOf(tokens)));
            return await db.SaveChangesAsync();
        });
        using var browser = BrowserOf(On);

        await AskedAsync(browser, app, tokens);

        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
        Assert.Single(await SignOutRecordsAsync(person));
    }

    [Fact]
    public async Task WithoutASession_AnIdTokenThatNamesNothingToEnd_ChangesNothing()
    {
        var (app, never) = (await RegisterExternalAsync(On), await RegisterExternalAsync(On));
        var person = await CreatePersonAsync(On);
        using var before = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(before, app);
        using var browser = BrowserOf(On);

        // Which session it was is not known, and the others of the person are not its business.
        await AnswerAsync(browser, await AskedAsync(browser, app, await IdTokenAsync(app, null)), Confirm);
        // An application that they never entered.
        await AnswerAsync(browser, await AskedAsync(browser, never, await IdTokenAsync(never, SessionOf(tokens))), Confirm);

        Assert.Empty(await SignOutRecordsAsync(person));
        Assert.Empty(await NoticesAsync(person, app));
        using var refreshed = await RefreshAsync(app, tokens);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);

        async Task<JsonElement> IdTokenAsync(ExternalApp of, Guid? session)
        {
            await using var scope = On.Services.CreateAsyncScope();
            var user = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().Users.SingleAsync(item => item.Id == person.Id);
            var idToken = scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateIdToken(
                user, of.ClientId, null, ["openid"], new TokenAuthentication(DateTime.UtcNow, ["pwd"], AuthenticationAssuranceLevel.Password, session));
            return JsonSerializer.SerializeToElement(new { id_token = idToken });
        }
    }

    [Fact]
    public async Task WithoutASession_AnInternalApplicationKeepsWhatItHas()
    {
        var own = await CreateNotifiedInternalAsync();
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, own);
        using var before = await SignedInAsync(person, own);
        var (location, verifier) = await AuthorizeWithVerifierAsync(before, own);
        var tokens = await ExchangeAsync(own, Answer(location)["code"], verifier);
        (location, verifier) = await AuthorizeWithVerifierAsync(before, own);
        using var browser = BrowserOf(On);

        Assert.Equal($"{SignedOut}?state=after", await LogoutAsync(browser, own, tokens));

        await ExchangeAsync(own, Answer(location)["code"], verifier);
        Assert.Empty(await NoticesAsync(person, own));
    }

    // --- The answer ------------------------------------------------------------------------------

    [Theory]
    [InlineData(Confirm)]
    [InlineData(Keep)]
    public async Task AnswerFromAnotherBrowser_OrTwice_IsRejected(string answer)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        using var another = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var logoutId = await AskedAsync(browser, app);

        await AssertRejectedAsync(another, logoutId, answer);
        Assert.Equal(HttpStatusCode.NotFound, (await another.GetAsync($"/oauth/logout/{logoutId}")).StatusCode);
        Assert.Empty(await NoticesAsync(person, app));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(app, tokens)).StatusCode);

        await AnswerAsync(browser, logoutId, answer);
        await AssertRejectedAsync(browser, logoutId, Confirm);
        await AssertRejectedAsync(browser, logoutId, Keep);
        Assert.Equal(answer == Keep, await IsSignedInAsync(browser));
    }

    [Fact]
    public async Task AnswerWithoutTheTokenOfThePage_IsRejected()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await SignedInAsync(await CreatePersonAsync(On), app);
        var logoutId = await AskedAsync(browser, app);
        browser.DefaultRequestHeaders.Remove("X-AuthCenter-CSRF");

        using var response = await browser.PostAsync($"/oauth/logout/{logoutId}/{Keep}", null);

        Assert.Equal("INVALID_CSRF_TOKEN", await ErrorCodeAsync(response));
    }

    [Theory]
    [InlineData(Confirm)]
    [InlineData(Keep)]
    public async Task SessionEndedInAnotherTab_StillGoesBack(string answer)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var logoutId = await AskedAsync(browser, app);
        await SignOutOfAuthCenterAsync(browser);

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, answer));

        Assert.Equal([SessionOf(tokens)], await NoticesAsync(person, app));
    }

    /// <summary>Another tab may have signed out of AuthCenter: the application still loses what its ID token named.</summary>
    [Theory]
    [InlineData(Confirm)]
    [InlineData(Keep)]
    public async Task SessionEndedInAnotherTab_StillEndsTheEarlierOneOfTheIdToken(string answer)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var yesterday = await SignedInAsync(person, app);
        using var today = await SignedInAsync(person, app);
        var earlier = await EnterAndExchangeAsync(yesterday, app);
        var logoutId = await AskedAsync(today, app, earlier);
        await SignOutOfAuthCenterAsync(today);

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(today, logoutId, answer));

        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, earlier)));
        Assert.Empty(await NoticesAsync(person, app));
        Assert.Equal(SessionOf(earlier).ToString(), Assert.Single(await SignOutRecordsAsync(person)).EntityId);
        Assert.True(await IsSignedInAsync(yesterday));
    }

    /// <summary>Somebody else signs in on the browser before answering: the answer is theirs, and only about them.</summary>
    [Theory]
    [InlineData(Confirm, false)]
    [InlineData(Keep, false)]
    [InlineData(Confirm, true)]
    [InlineData(Keep, true)]
    public async Task AnswerOfAnotherPerson_IsOnlyAboutThem(string answer, bool withIdToken)
    {
        var (app, other) = (await RegisterExternalAsync(On), await RegisterExternalAsync(On));
        var (first, second) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        using var phone = await SignedInAsync(first, app);
        using var browser = await SignedInAsync(first, app);
        var onThePhone = await EnterAndExchangeAsync(phone, app);
        // With it, of a session that is not the browser's: it names the one of the phone.
        var logoutId = await AskedAsync(browser, app, withIdToken ? onThePhone : null);
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login",
            new LoginRequest { Email = second.Email, Password = second.Password, ApplicationCode = app.Code })));
        var (theirs, ofTheOther) = (await EnterAndExchangeAsync(browser, app), await EnterAndExchangeAsync(browser, other));

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, answer));

        // They leave this application, and the others only if they said so.
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, theirs)));
        using (var refreshed = await RefreshAsync(other, ofTheOther))
            Assert.Equal(answer == Keep, refreshed.IsSuccessStatusCode);
        Assert.Equal(answer == Keep, await IsSignedInAsync(browser));
        Assert.Equal([answer == Keep ? null : SessionOf(theirs)], await NoticesAsync(second, app));
        // And the first person goes on everywhere else.
        using (var refreshed = await RefreshAsync(app, onThePhone))
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.True(await IsSignedInAsync(phone));
        Assert.Empty(await NoticesAsync(first, app));
        Assert.Empty(await SignOutRecordsAsync(first));
    }

    /// <summary>The application had already signed the first person out: whoever enters it afterwards stays.</summary>
    [Fact]
    public async Task AnswerOfAnotherPerson_ToAnApplicationAlreadyOut_LeavesThemInIt()
    {
        var app = await RegisterExternalAsync(On);
        var second = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(await CreatePersonAsync(On), app);
        var logoutId = await AskedAsync(browser, app, await EnterAndExchangeAsync(browser, app));
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login",
            new LoginRequest { Email = second.Email, Password = second.Password, ApplicationCode = app.Code })));
        var theirs = await EnterAndExchangeAsync(browser, app);

        await AnswerAsync(browser, logoutId, Keep);

        using var refreshed = await RefreshAsync(app, theirs);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Empty(await NoticesAsync(second, app));
    }

    // --- Internal applications, and applications that are off ------------------------------------

    [Fact]
    public async Task InternalLogout_StillEndsEverythingAtOnce()
    {
        var (own, app) = (await CreateNotifiedInternalAsync(), await RegisterExternalAsync(On));
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, own);
        using var browser = await SignedInAsync(person, own);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, own);
        var ofItsOwn = await ExchangeAsync(own, Answer(location)["code"], verifier);

        var logout = await LogoutAsync(browser, own, ofItsOwn);

        Assert.Equal($"{SignedOut}?state=after", logout);
        Assert.False(await IsSignedInAsync(browser));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
        foreach (var client in new[] { own, app })
            Assert.Equal([SessionOf(tokens)], await NoticesAsync(person, client));
        Assert.Empty(await SignOutRecordsAsync(person));
    }

    /// <summary>Nobody is sent back as if AuthCenter had closed when it could not: they are asked, and may answer until it does.</summary>
    [Fact]
    public async Task InternalLogout_ThatCannotEndTheSession_Asks()
    {
        var saving = new BeforeSaving();
        using var host = HostWith(On, saving);
        var (own, app) = (await CreateNotifiedInternalAsync(host), await RegisterExternalAsync(host));
        var person = await CreatePersonAsync(host);
        await GiveAccessAsync(person, own);
        using var browser = await SignedInAsync(person, own);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, own);
        var ofItsOwn = await ExchangeAsync(own, Answer(location)["code"], verifier);
        saving.Work = db => EndsASession(db) ? throw new DbUpdateConcurrencyException("A token was renewed.") : Task.CompletedTask;

        var logoutId = await AskedAsync(browser, own, ofItsOwn);

        Assert.True(await IsSignedInAsync(browser));
        saving.Work = null;
        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, Confirm));
        Assert.False(await IsSignedInAsync(browser));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
    }

    [Fact]
    public async Task AnInternalApplication_IsNotAskedAboutTheRest()
    {
        var own = await CreateNotifiedInternalAsync();
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, own);
        using var browser = await SignedInAsync(person, own);
        var logoutId = await AskedAsync(browser, own);

        var asked = await PendingAsync(browser, logoutId);
        Assert.Equal(JsonValueKind.Null, asked.GetProperty("organizationName").ValueKind);
        // Its page has one answer, and this one does not spend it.
        await AssertRejectedAsync(browser, logoutId, Keep);
        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, Confirm));
        Assert.False(await IsSignedInAsync(browser));
    }

    [Fact]
    public async Task SuspendedOrganizationsApplication_CanStillSignOut()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);
        await ChangeStatusAsync(app, OrganizationStatusChange.Suspension);

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, await AskedAsync(browser, app, tokens), Keep));

        Assert.True(await IsSignedInAsync(browser));
    }

    // --- What the application is told --------------------------------------------------------------

    /// <summary>When AuthCenter's administrator changes somebody's access, only the sessions that were last used for that application end.</summary>
    [Fact]
    public async Task AccessTakenAway_IsToldOfThePerson_WhereTheSessionGoesOn()
    {
        var (app, own, elsewhere) = (await RegisterExternalAsync(On), await CreateNotifiedInternalAsync(), await CreateInternalAsync(On));
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, own);
        await GiveAccessAsync(person, elsewhere);
        using var browser = await SignedInAsync(person, elsewhere);
        using var phone = await SignedInAsync(person, elsewhere);
        var tokens = await EnterAndExchangeAsync(browser, app);
        await ExchangeNextAsync(phone, app);
        await AuthorizeAsync(browser, own);

        await using var scope = On.Services.CreateAsyncScope();
        foreach (var client in new[] { app, own })
            await scope.ServiceProvider.GetRequiredService<IRefreshTokenService>().RevokeAllForUserAsync(person.Id, client.Code);

        Assert.True(await IsSignedInAsync(browser));
        Assert.Equal([null], await NoticesAsync(person, app));
        // An internal application is told as always.
        Assert.Equal([SessionOf(tokens)], await NoticesAsync(person, own));
    }

    [Fact]
    public async Task ExternalClients_AreRegisteredForNoticesWithoutASession()
    {
        var app = await RegisterExternalAsync(On);

        Assert.False(await InDatabaseAsync(On, db => db.OAuthClients.Where(item => item.ClientId == app.ClientId).Select(item => item.BackchannelLogoutSessionRequired).SingleAsync()));
    }

    /// <summary>Those queued by the version before are delivered by this one.</summary>
    [Fact]
    public async Task ANoticeAlreadyQueued_IsStillRead()
    {
        await using var scope = On.Services.CreateAsyncScope();
        var (person, session) = (Guid.NewGuid(), Guid.NewGuid());
        var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector(BackchannelLogoutQueue.ProtectionPurpose);

        var notice = scope.ServiceProvider.GetRequiredService<BackchannelLogoutQueue>().Read(new OutboxMessage
        {
            Type = BackchannelLogoutQueue.MessageType, ProtectedPayload = protector.Protect($$"""{"ClientId":"shop","UserId":"{{person}}","SessionId":"{{session}}"}""")
        });

        Assert.Equal(("shop", person, session), (notice.ClientId, notice.UserId, notice.EndedSessionId));
    }

    // --- At the same time ------------------------------------------------------------------------

    [RelationalFact]
    public async Task SigningOutAtTheSameTimeAsAnythingElse_LeavesNothingOfTheSession()
    {
        var app = await RegisterExternalAsync(hosts.SqlServer);
        var person = await CreatePersonAsync(hosts.SqlServer);
        using var browser = await SignedInAsync(person, app);
        await EnterAndExchangeAsync(browser, app);
        for (var round = 1; round <= 8; round++)
        {
            var tokens = await ExchangeNextAsync(browser, app);
            var (location, verifier) = await AuthorizeWithVerifierAsync(browser, app);

            var asked = await AskedAsync(browser, app);

            // A double click on the application's button and an answer in another tab, while it uses what it has and one more enters.
            var others = new[] { RefreshAsync(app, tokens), RedeemAsync(app, Answer(location)["code"], verifier) };
            var entering = AuthorizeWithVerifierAsync(browser, app);
            await Task.WhenAll([AskedAsync(browser, app, tokens), AskedAsync(browser, app, tokens), AnswerAsync(browser, asked, Keep), entering, .. others]);

            Assert.All(await Task.WhenAll(others), response => Assert.True((int)response.StatusCode < 500, $"{response.StatusCode}"));
            var (codes, active, recorded) = await InDatabaseAsync(app.Host, async db => (
                await db.OAuthAuthorizationCodes.CountAsync(item => item.UserId == person.Id && !item.IsUsed),
                await db.RefreshTokens.CountAsync(item => item.UserId == person.Id && item.OAuthClientId == app.ClientId && item.RevokedAt == null),
                await db.SingleSignOnSessionClients.CountAsync(item => item.UserId == person.Id)));
            Assert.Equal(0, active);
            // Whoever entered afterwards is in it, and will be told; whoever entered before, is not.
            Assert.Equal(recorded, codes);
            await AskedAsync(browser, app, tokens);
        }
        // Only the answers that came first had something to tell, and the session goes on.
        Assert.All(await NoticesAsync(person, app), Assert.Null);
        Assert.True((await NoticesAsync(person, app)).Count <= 8);
    }

    // --- When something goes wrong ---------------------------------------------------------------

    /// <summary>One of the session's tokens is renewed right when it ends: the session is read again, and ends.</summary>
    [RelationalFact]
    public async Task ATokenRenewedMeanwhile_DoesNotKeepTheSessionOpen()
    {
        var saving = new BeforeSaving();
        using var host = HostWith(hosts.SqlServer, saving);
        var app = await RegisterExternalAsync(host);
        var person = await CreatePersonAsync(host);
        using var browser = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var logoutId = await AskedAsync(browser, app);
        var renewals = 0;
        saving.Work = async db =>
        {
            if (EndsASession(db) && renewals++ == 0)
                tokens = await JsonAsync(await RefreshAsync(app, tokens));
        };

        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, Confirm));

        Assert.Equal(2, renewals);
        Assert.False(await IsSignedInAsync(browser));
        Assert.Single(await NoticesAsync(person, app), notice => notice is not null);
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
    }

    /// <summary>If it never could, nobody is told that AuthCenter closed: the application is signed out, and they may answer again.</summary>
    [RelationalFact]
    public async Task ASessionThatCannotBeEnded_IsSaid_AndCanBeAnsweredAgain()
    {
        var saving = new BeforeSaving();
        using var host = HostWith(hosts.SqlServer, saving);
        var app = await RegisterExternalAsync(host);
        var person = await CreatePersonAsync(host);
        using var browser = await SignedInAsync(person, app);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var logoutId = await AskedAsync(browser, app);
        saving.Work = async db =>
        {
            if (EndsASession(db))
                tokens = await JsonAsync(await RefreshAsync(app, tokens));
        };

        using (var refused = await browser.PostAsync($"/oauth/logout/{logoutId}/{Confirm}", null))
            Assert.Equal((HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT"), (refused.StatusCode, await ErrorCodeAsync(refused)));

        Assert.True(await IsSignedInAsync(browser));
        Assert.Equal([null], await NoticesAsync(person, app));
        Assert.Equal(0, await InDatabaseAsync(host, db => db.RefreshTokens.CountAsync(item => item.UserId == person.Id && item.OAuthClientId == app.ClientId && item.RevokedAt == null)));

        saving.Work = null;
        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, Confirm));
        Assert.False(await IsSignedInAsync(browser));
        Assert.Single(await NoticesAsync(person, app));
    }

    [Theory]
    [InlineData(Confirm)]
    [InlineData(Keep)]
    public async Task AnswerThatFails_CanBeGivenAgain_UntilTheRequestExpires(string answer)
    {
        var saving = new BeforeSaving();
        using var host = HostWith(On, saving);
        var app = await RegisterExternalAsync(host);
        using var browser = await SignedInAsync(await CreatePersonAsync(host), app);
        var tokens = await EnterAndExchangeAsync(browser, app);
        var logoutId = await AskedAsync(browser, app);
        var expires = await ExpirationAsync();
        saving.Work = db => EndsASession(db) || db.ChangeTracker.Entries<SingleSignOnSessionClient>().Any(entry => entry.State == EntityState.Deleted)
            ? throw new InvalidOperationException("The database is not there.") : Task.CompletedTask;

        using (var failed = await browser.PostAsync($"/oauth/logout/{logoutId}/{answer}", null))
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);

        saving.Work = null;
        Assert.Equal(expires, await ExpirationAsync());
        Assert.Equal($"{SignedOut}?state=after", await AnswerAsync(browser, logoutId, answer));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, tokens)));
        Assert.Equal(answer == Keep, await IsSignedInAsync(browser));
        await AssertRejectedAsync(browser, logoutId, answer);

        Task<DateTime> ExpirationAsync() => InDatabaseAsync(host, db => db.TransientStates.Where(item => item.Key == logoutId).Select(item => item.ExpiresAt).SingleAsync());
    }

    // --- Steps -----------------------------------------------------------------------------------

    /// <summary>Where the browser goes when the application signs it out, as its SDK does it: with the ID token, if it has one.</summary>
    private static async Task<string> LogoutAsync(HttpClient browser, ExternalApp app, JsonElement? tokens = null, bool returns = true)
    {
        using var response = await browser.GetAsync(QueryHelpers.AddQueryString("/oauth/logout", new Dictionary<string, string?>
        {
            ["client_id"] = app.ClientId, ["id_token_hint"] = tokens?.GetProperty("id_token").GetString(),
            ["post_logout_redirect_uri"] = returns ? SignedOut : null, ["state"] = returns ? "after" : null
        }));
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!.OriginalString;
    }

    /// <summary>The same when AuthCenter asks: the request that its page answers.</summary>
    private static async Task<string> AskedAsync(HttpClient browser, ExternalApp app, JsonElement? tokens = null, bool returns = true)
    {
        var location = await LogoutAsync(browser, app, tokens, returns);
        Assert.StartsWith("/logout?logout_id=", location);
        return location[(location.IndexOf('=') + 1)..];
    }

    private static async Task<JsonElement> PendingAsync(HttpClient browser, string logoutId) => await DataAsync(await browser.GetAsync($"/oauth/logout/{logoutId}"));

    /// <summary>Where the browser goes with the answer of the page.</summary>
    private static async Task<string?> AnswerAsync(HttpClient browser, string logoutId, string answer) =>
        (await DataAsync(await browser.PostAsync($"/oauth/logout/{logoutId}/{answer}", null))).GetProperty("redirectUrl").GetString();

    private static async Task AssertRejectedAsync(HttpClient browser, string logoutId, string answer)
    {
        using var response = await browser.PostAsync($"/oauth/logout/{logoutId}/{answer}", null);
        Assert.Equal((HttpStatusCode.BadRequest, "INVALID_LOGOUT_REQUEST"), (response.StatusCode, await ErrorCodeAsync(response)));
    }

    /// <summary>As every page does, it takes the token that the answer needs.</summary>
    private static async Task<bool> IsSignedInAsync(HttpClient browser)
    {
        using var session = await browser.GetAsync("/ui-api/session");
        if (session.IsSuccessStatusCode)
            UseCsrf(browser, await DataAsync(session));
        return session.IsSuccessStatusCode;
    }

    private static async Task SignOutOfAuthCenterAsync(HttpClient browser)
    {
        using var response = await browser.PostAsync("/ui-api/session/logout", null);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>An application of AuthCenter's own that people come back to, and that is told, as the others.</summary>
    private async Task<ExternalApp> CreateNotifiedInternalAsync(WebApplicationFactory<Program>? host = null)
    {
        var app = await CreateInternalClientAsync(host ?? On);
        await InDatabaseAsync(host ?? On, async db =>
        {
            var client = await db.OAuthClients.SingleAsync(item => item.ClientId == app.ClientId);
            (client.PostLogoutRedirectUrisJson, client.BackchannelLogoutUri) = ($"""["{SignedOut}"]""", "https://app.example.test/auth/backchannel-logout");
            return await db.SaveChangesAsync();
        });
        return app;
    }

    /// <summary>What the organizations read of the person signing out.</summary>
    private Task<List<AuditLog>> SignOutRecordsAsync(OrganizationPerson person) =>
        InDatabaseAsync(On, db => db.AuditLogs.AsNoTracking().Where(item => item.Action == "APPLICATION_SIGNED_OUT" && item.UserId == person.Id).ToListAsync());

    private static WebApplicationFactory<Program> HostWith(WebApplicationFactory<Program> host, BeforeSaving saving) =>
        host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(saving))));

    private static bool EndsASession(DbContext db) =>
        db.ChangeTracker.Entries<RefreshToken>().Any(entry => entry.Entity.OAuthClientId is null && entry.State == EntityState.Modified);

    /// <summary>Does something right before any changes are saved.</summary>
    private sealed class BeforeSaving : SaveChangesInterceptor
    {
        public Func<DbContext, Task>? Work { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Work is { } work)
                await work(eventData.Context!);
            return result;
        }
    }
}
