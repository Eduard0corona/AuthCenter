using System.Data.Common;
using System.Data.SqlTypes;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// What an organization sees and decides of the people of its applications. Who may reach which is
/// <see cref="OrganizationIsolationTests"/>.
/// </summary>
public sealed class OrganizationPeopleTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string PersonNotFound = "PERSON_NOT_FOUND";
    private const string RoleNotFound = "ROLE_NOT_FOUND";
    private const string RoleInUse = "ROLE_IN_USE";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- Who is in -----------------------------------------------------------------------------

    [Fact] public Task List_ShowsOnlyWhoIsIn() => CheckListAsync(On);
    [RelationalFact] public Task List_ShowsOnlyWhoIsIn_OnSqlServer() => CheckListAsync(hosts.SqlServer);

    private static async Task CheckListAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        using var other = await AnotherApplicationAsync(company);
        var (seller, buyer, elsewhere) = (await CreateRoleAsync(company, "Ventas"), await CreateRoleAsync(company, "Compras"), await CreateRoleAsync(other, "Almacén"));
        var (ana, beto, invited, left, removed, deleted) = (await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host),
            await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host));
        await InviteAsync(company, invited.Email, seller);
        foreach (var person in new[] { ana, beto, removed, deleted })
            await GiveAccessAsync(person, company.App);
        await GiveAccessAsync(ana, other.App);
        await DataAsync(await SetRolesAsync(company, ana, seller, buyer));
        await DataAsync(await SetRolesAsync(other, ana, elsewhere));
        using (var browser = await SignedInAsync(left, company.App))
        {
            await EnterAndExchangeAsync(browser, company.App);
            await RevokeConsentAsync(browser);
        }
        await AssertDoneAsync(await RemoveAsync(company, removed));
        await DeleteAccountAsync(company.App, deleted);

        var list = await PeopleAsync(company);

        Assert.Equal(["page", "pageSize", "people", "total"], Names(list));
        Assert.Equal((2, 1, 50), (Number(list, "total"), Number(list, "page"), Number(list, "pageSize")));
        var people = list.GetProperty("people").EnumerateArray().ToList();
        Assert.Equal(new[] { ana, beto }.Select(person => person.FullName).Order(StringComparer.Ordinal), people.Select(person => Text(person, "fullName")).Order(StringComparer.Ordinal));
        foreach (var (person, roles) in new[] { (ana, new[] { "Compras", "Ventas" }), (beto, []) })
        {
            var shown = people.Single(item => item.GetProperty("userId").GetGuid() == person.Id);
            Assert.Equal(["email", "fullName", "joinedAt", "lastEntryAt", "roles", "userId"], Names(shown));
            Assert.Equal((person.Email, JsonValueKind.Null), (Text(shown, "email"), shown.GetProperty("lastEntryAt").ValueKind));
            AssertIsNow(shown.GetProperty("joinedAt").GetDateTime());
            Assert.Equal(roles, shown.GetProperty("roles").EnumerateArray().Select(role => Text(role, "name")));
            Assert.All(shown.GetProperty("roles").EnumerateArray(), role => Assert.Equal(["id", "name"], Names(role)));
        }
        // Each role counts the same people.
        await GiveRoleAsync(company.App, seller, removed, deleted, invited);
        var roleList = (await DataAsync(await company.Client.GetAsync(Roles(company)))).EnumerateArray().ToList();
        Assert.Equal([("Compras", 1), ("Ventas", 1)], roleList.Select(role => (Text(role, "name"), Number(role, "people"))));
        Assert.All(roleList, role => Assert.Equal(["id", "isDefault", "name", "people"], Names(role)));
    }

    [Fact] public Task Person_IsFoundByIdentifier_OnlyWhileIn() => CheckPersonAsync(On);
    [RelationalFact] public Task Person_IsFoundByIdentifier_OnlyWhileIn_OnSqlServer() => CheckPersonAsync(hosts.SqlServer);

    private static async Task CheckPersonAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        using var other = await AnotherApplicationAsync(company);
        var (ana, elsewhere, invited, removed, deleted) = (await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host));
        await InviteAsync(company, invited.Email, await CreateRoleAsync(company, "Ventas"));
        foreach (var person in new[] { ana, removed, deleted })
            await GiveAccessAsync(person, company.App);
        await GiveAccessAsync(elsewhere, other.App);
        await DataAsync(await SetRolesAsync(company, ana, await CreateRoleAsync(company, "Compras")));

        // The same as in the list, also with another address since.
        await InDatabaseAsync(host, async db =>
        {
            var user = await db.Users.SingleAsync(item => item.Id == ana.Id);
            (user.Email, user.NormalizedEmail) = ("another-" + user.Email, ("another-" + user.Email).ToUpperInvariant());
            return await db.SaveChangesAsync();
        });
        var found = await DataAsync(await company.Client.GetAsync($"{People(company)}/{ana.Id}"));
        Assert.Equal(Json(await PersonAsync(company, ana)), Json(found));
        Assert.Equal(("another-" + ana.Email, "Compras"), (Text(found, "email"), Text(Assert.Single(found.GetProperty("roles").EnumerateArray()), "name")));

        await AssertDoneAsync(await RemoveAsync(company, removed));
        await DeleteAccountAsync(company.App, deleted);
        foreach (var id in new[] { elsewhere.Id, invited.Id, removed.Id, deleted.Id, company.Administrator.Id, Guid.NewGuid() })
            await AssertRefusedAsync(await company.Client.GetAsync($"{People(company)}/{id}"), HttpStatusCode.NotFound, PersonNotFound);
    }

    [Fact] public Task Search_LooksOnlyInTheApplication() => CheckSearchAsync(On, ignoresCaseInNames: false);
    [RelationalFact] public Task Search_LooksOnlyInTheApplication_OnSqlServer() => CheckSearchAsync(hosts.SqlServer, ignoresCaseInNames: true);

    private static async Task CheckSearchAsync(WebApplicationFactory<Program> host, bool ignoresCaseInNames)
    {
        using var company = await CompanyAsync(host);
        using var other = await AnotherApplicationAsync(company);
        var (ana, outside) = (await CreatePersonAsync(host), await CreatePersonAsync(host));
        await GiveAccessAsync(ana, company.App);
        await GiveAccessAsync(outside, other.App);
        await InviteAsync(company, outside.Email);
        var strange = new[] { "100% Luz", "Luz_Marina", "Luz [Sur]", @"Luz\Norte" };
        await AddPeopleAsync(company.App, strange);

        Assert.Equal([ana.FullName], await FoundAsync(ana.Email));
        Assert.Equal([ana.FullName], await FoundAsync($"  {ana.Email.ToUpperInvariant()[..20]} "));
        Assert.Equal([ana.FullName], await FoundAsync(ana.FullName[2..]));
        if (ignoresCaseInNames)
            Assert.Equal([ana.FullName], await FoundAsync(ana.FullName.ToUpperInvariant()));
        Assert.Empty(await FoundAsync(outside.Email));
        Assert.Empty(await FoundAsync(outside.FullName));
        Assert.Empty(await FoundAsync(new string('a', 5000)));
        Assert.Equal(5, (await FoundAsync(" ")).Count);
        // Text, and not the patterns of the database.
        Assert.Equal(["100% Luz"], await FoundAsync("%"));
        Assert.Equal(["Luz_Marina"], await FoundAsync("_"));
        Assert.Equal(["Luz [Sur]"], await FoundAsync("["));
        Assert.Equal(["Luz [Sur]"], await FoundAsync("[Sur]"));
        Assert.Equal([@"Luz\Norte"], await FoundAsync(@"\"));
        Assert.Empty(await FoundAsync("L_z"));

        async Task<List<string>> FoundAsync(string search)
        {
            var list = await PeopleAsync(company, $"?search={Uri.EscapeDataString(search)}");
            var names = list.GetProperty("people").EnumerateArray().Select(person => Text(person, "fullName")).ToList();
            Assert.Equal(names.Count, Number(list, "total"));
            return names;
        }
    }

    [Fact] public Task Pages_AreStable() => CheckPagesAsync(On, ids => ids.Order());
    [RelationalFact] public Task Pages_AreStable_OnSqlServer() => CheckPagesAsync(hosts.SqlServer, ids => ids.OrderBy(id => new SqlGuid(id)));

    /// <param name="byId">How each database orders the ids, which is what tells apart people with one name.</param>
    private static async Task CheckPagesAsync(WebApplicationFactory<Program> host, Func<IEnumerable<Guid>, IEnumerable<Guid>> byId)
    {
        using var company = await CompanyAsync(host);
        var everybody = await AddPeopleAsync(company.App, Enumerable.Repeat("Ana García", 120));

        var seen = new List<Guid>();
        foreach (var (page, expected) in new[] { (1, 50), (2, 50), (3, 20), (4, 0), (int.MaxValue, 0) })
        {
            var list = await PeopleAsync(company, $"?page={page}");
            var ids = list.GetProperty("people").EnumerateArray().Select(person => person.GetProperty("userId").GetGuid()).ToList();
            Assert.Equal((expected, 120, page), (ids.Count, Number(list, "total"), Number(list, "page")));
            seen.AddRange(ids);
        }

        Assert.Equal(byId(everybody), seen);
        foreach (var before in new[] { 0, -1, int.MinValue })
            Assert.Equal((1, seen[0]), (Number(await PeopleAsync(company, $"?page={before}"), "page"), (await PeopleAsync(company, $"?page={before}")).GetProperty("people")[0].GetProperty("userId").GetGuid()));
    }

    /// <summary>However many people a page has.</summary>
    [RelationalFact]
    public async Task List_AsksTheDatabaseTheSame_ForOnePersonAndForFifty()
    {
        var reads = new ReadCounter();
        await using var host = With(reads);
        using var company = await CompanyAsync(host);
        var role = await CreateRoleAsync(company, "Ventas");
        var first = await AddPeopleAsync(company.App, ["Ana"]);
        await GiveRoleAsync(company.App, role, first);
        var one = await ReadsAsync();

        await GiveRoleAsync(company.App, role, await AddPeopleAsync(company.App, Enumerable.Repeat("Beto", 49)));

        Assert.Equal(one, await ReadsAsync());

        async Task<int> ReadsAsync()
        {
            reads.Count = 0;
            var list = await PeopleAsync(company);
            Assert.All(list.GetProperty("people").EnumerateArray(), person => Assert.Single(person.GetProperty("roles").EnumerateArray()));
            return reads.Count;
        }
    }

    /// <summary>Not of AuthCenter, nor of another application of the same organization; also when the application asks in silence.</summary>
    [Fact]
    public async Task LastEntry_IsOfThisApplication()
    {
        using var company = await CompanyAsync(On, "Open");
        using var other = await AnotherApplicationAsync(company);
        await DataAsync(await company.Client.PutAsJsonAsync(Application(other), new { name = $"App {Guid.NewGuid():N}", entry = "Open" }));
        var internalApp = await CreateInternalClientAsync(On);
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, internalApp);
        await GiveAccessAsync(person, company.App);
        using var browser = await SignedInAsync(person, company.App);

        Answer(await AuthorizeAsync(browser, internalApp));
        await EnterAndExchangeAsync(browser, other.App);
        // Signing in to AuthCenter for this one is not entering it either.
        Assert.Null(await LastEntryAsync(company, person));
        Assert.Null(await InDatabaseAsync(On, db => db.UserApplicationAccesses.Where(access => access.UserId == person.Id && access.ApplicationSystemId == internalApp.Id).Select(access => access.LastEntryAt).SingleAsync()));

        await EnterAndExchangeAsync(browser, company.App);
        AssertIsNow(await LastEntryAsync(company, person));

        var before = DateTime.UtcNow.AddDays(-10);
        await SetLastEntryAsync(before);
        var tokens = await ExchangeNextAsync(browser, other.App);
        Assert.True((await RefreshAsync(other.App, tokens)).IsSuccessStatusCode);
        Assert.Equal(before, (await LastEntryAsync(company, person))!.Value, TimeSpan.FromMilliseconds(1));
        // An answer without a code is not an entry.
        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, company.App, prompt: "none", acr: DomainConstants.AuthenticationContextClasses.MultiFactor))["error"]);
        Assert.Equal(before, (await LastEntryAsync(company, person))!.Value, TimeSpan.FromMilliseconds(1));

        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, company.App, prompt: "none"))["code"].ToString());
        AssertIsNow(await LastEntryAsync(company, person));

        Task SetLastEntryAsync(DateTime at) => InDatabaseAsync(On, async db =>
        {
            (await db.UserApplicationAccesses.SingleAsync(access => access.UserId == person.Id && access.ApplicationSystemId == company.App.Id)).LastEntryAt = at;
            return await db.SaveChangesAsync();
        });
    }

    [RelationalFact]
    public async Task EnteringFromSeveralTabsAtOnce_AlwaysEnters()
    {
        using var company = await CompanyAsync(hosts.SqlServer, "Open");
        var person = await CreatePersonAsync(company.Host);
        using var browser = await SignedInAsync(person, company.App);
        using var another = await SignedInAsync(person, company.App);
        await EnterAndExchangeAsync(browser, company.App);
        for (var round = 0; round < 6; round++)
        {
            var answers = await Task.WhenAll(new[] { browser, another, browser, another, browser, another }.Select(tab => AuthorizeAsync(tab, company.App, prompt: "none")));
            Assert.All(answers, answer => Assert.NotEmpty(Answer(answer)["code"].ToString()));
        }
        AssertIsNow(await LastEntryAsync(company, person));
    }

    // --- Withdrawing ---------------------------------------------------------------------------

    [Fact] public Task Remove_EndsOnlyThisApplication() => CheckRemoveAsync(On);
    [RelationalFact] public Task Remove_EndsOnlyThisApplication_OnSqlServer() => CheckRemoveAsync(hosts.SqlServer);

    private static async Task CheckRemoveAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        using var other = await AnotherApplicationAsync(company);
        await DataAsync(await company.Client.PutAsJsonAsync(Application(other), new { name = $"App {Guid.NewGuid():N}", entry = "Open" }));
        var (role, kept) = (await CreateRoleAsync(company, "Ventas"), await CreateRoleAsync(other, "Ventas"));
        var internalApp = await InternalAsync(host);
        var (person, colleague) = (await CreatePersonAsync(host), await CreatePersonAsync(host));
        await GiveAccessAsync(person, internalApp);
        // Their session in AuthCenter is one that they opened to enter this very application.
        using var browser = await SignedInAsync(person, company.App);
        using var another = await SignedInAsync(colleague, company.App);
        await EnterAndExchangeAsync(browser, company.App);
        await EnterAndExchangeAsync(browser, other.App);
        await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, internalApp))));
        await DataAsync(await SetRolesAsync(company, person, role));
        await DataAsync(await SetRolesAsync(other, person, kept));
        var (tokens, otherTokens, ofColleague) = (await ExchangeNextAsync(browser, company.App), await ExchangeNextAsync(browser, other.App), await EnterAndExchangeAsync(another, company.App));
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, company.App);
        Assert.Equal(HttpStatusCode.OK, await UserInfoAsync(company.App, tokens));
        Assert.True(await IsActiveAsync(company.App, tokens));
        var (notices, otherNotices) = ((await NoticesAsync(person, company.App)).Count, (await NoticesAsync(person, other.App)).Count);

        await AssertDoneAsync(await RemoveAsync(company, person));

        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(company.App, tokens)));
        Assert.Equal("code_already_used", await TokenErrorAsync(await RedeemAsync(company.App, Answer(location)["code"], verifier)));
        Assert.Equal(HttpStatusCode.Unauthorized, await UserInfoAsync(company.App, tokens));
        // Its server is told that the token is over, although it has minutes left.
        Assert.False(await IsActiveAsync(company.App, tokens));
        Assert.True(await IsActiveAsync(other.App, otherTokens));
        Assert.True(await IsActiveAsync(company.App, ofColleague));
        // Told of the person and not of a session, because theirs goes on.
        Assert.Equal([null], (await NoticesAsync(person, company.App)).Skip(notices));
        await AssertHoldsNothingAsync(company.App, person);
        var access = await AccessAsync(company.App, person);
        Assert.False(access.IsActive);
        AssertIsNow(access.RevokedAt);

        Assert.True((await browser.GetAsync("/ui-api/session")).IsSuccessStatusCode);
        Assert.Equal(otherNotices, (await NoticesAsync(person, other.App)).Count);
        Assert.True((await RefreshAsync(other.App, otherTokens)).IsSuccessStatusCode);
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, other.App, prompt: "none"))["code"].ToString());
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, internalApp))["code"].ToString());
        Assert.Equal([kept], (await PersonAsync(other, person)).GetProperty("roles").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(new[] { other.App.ClientId, internalApp.ClientId }.Order(), (await DataAsync(await browser.GetAsync("/oauth/consents"))).EnumerateArray().Select(consent => Text(consent, "clientId")).Order());
        Assert.True((await RefreshAsync(company.App, ofColleague)).IsSuccessStatusCode);

        Assert.Equal(colleague.FullName, Text(Assert.Single((await PeopleAsync(company)).GetProperty("people").EnumerateArray()), "fullName"));
        var audited = Assert.Single(await AuditAsync(company, "ORGANIZATION_PERSON_REMOVED"));
        Assert.Equal((company.Administrator.Id, company.App.Code, access.Id.ToString()), (audited.UserId, audited.ApplicationCode, audited.EntityId));
        Assert.Contains(person.Id.ToString(), audited.MetadataJson);
        Assert.DoesNotContain(person.Email, audited.MetadataJson!, StringComparison.OrdinalIgnoreCase);

        // There is nobody to withdraw twice, nor whoever was never in it.
        await AssertRefusedAsync(await RemoveAsync(company, person), HttpStatusCode.NotFound, PersonNotFound);
        await AssertRefusedAsync(await RemoveAsync(company, company.Administrator), HttpStatusCode.NotFound, PersonNotFound);
        await AssertRefusedAsync(await SetRolesAsync(company, person, role), HttpStatusCode.NotFound, PersonNotFound);
        Assert.Single(await AuditAsync(company, "ORGANIZATION_PERSON_REMOVED"));
    }

    /// <summary>Also while it is off: whoever is taken out does not come back when it is on again.</summary>
    [Fact]
    public async Task Remove_WorksWhileTheApplicationIsOff()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, company.App);
        await company.Client.AddReauthenticationProofAsync(company.Administrator.Password, "organization.application.deactivate");
        Assert.True((await company.Client.PostAsync($"{Application(company)}/deactivate", null)).IsSuccessStatusCode);

        await AssertDoneAsync(await RemoveAsync(company, person));

        await AssertNotInAsync(company, person.Id);
    }

    [Fact] public Task RemovedPerson_CannotComeBackAlone() => CheckNotBackAloneAsync(On);
    [RelationalFact] public Task RemovedPerson_CannotComeBackAlone_OnSqlServer() => CheckNotBackAloneAsync(hosts.SqlServer);

    private static async Task CheckNotBackAloneAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        using var other = await AnotherApplicationAsync(company);
        var (role, second) = (await CreateRoleAsync(company, "Ventas"), await CreateRoleAsync(company, "Compras"));
        var (person, somebody) = (await CreatePersonAsync(host), await CreatePersonAsync(host));
        await GiveAccessAsync(person, company.App);
        await DataAsync(await SetRolesAsync(company, person, role));
        // Their address was another one when they were invited to this one, where they already are.
        var address = NewEmail();
        var (pending, elsewhere, toTeam, notTheirs) =
            (await InviteAsync(company, address, role), await InviteAsync(other, address), await InviteToTeamAsync(company, address), await InviteAsync(company, somebody.Email));
        await InDatabaseAsync(host, async db =>
        {
            var user = await db.Users.SingleAsync(item => item.Id == person.Id);
            (user.Email, user.NormalizedEmail, user.UserName, user.NormalizedUserName) = (address, address.ToUpperInvariant(), address, address.ToUpperInvariant());
            return await db.SaveChangesAsync();
        });
        person = person with { Email = address };
        using var browser = await SignedInAsync(person, company.App);

        await AssertDoneAsync(await RemoveAsync(company, person));

        Assert.Equal("access_denied", Answer(await AuthorizeAsync(browser, company.App))["error"]);
        AssertIsNow((await StoredAsync(company, pending)).EndedAt);
        await AssertRefusedAsync(await AcceptAsync(browser, pending), HttpStatusCode.NotFound, "INVITATION_NOT_AVAILABLE");
        foreach (var invitation in new[] { elsewhere, toTeam, notTheirs })
            Assert.Null((await StoredAsync(company, invitation)).EndedAt);
        Assert.Equal(somebody.Email, Text(Assert.Single((await DataAsync(await company.Client.GetAsync(company.People))).EnumerateArray()), "email"));
        await AssertNotInAsync(company, person.Id);

        // Only if the organization asks them, and with nothing of what they had.
        await AgeAsync(company, toTeam, TimeSpan.FromDays(2));
        var again = await InviteAsync(company, person.Email, second);
        await DataAsync(await AcceptAsync(browser, again));
        await AssertInAsync(company, person.Id, second);
        Assert.Equal(JsonValueKind.Null, (await PersonAsync(company, person)).GetProperty("lastEntryAt").ValueKind);
    }

    /// <summary>A code that is about to be written, when every check has passed, does not survive whoever is taken out meanwhile.</summary>
    [RelationalFact]
    public async Task Remove_WaitsForTheCodeThatIsBeingGiven()
    {
        var before = new BeforeTheCode();
        await using var host = With(before);
        using var company = await CompanyAsync(host, "Open");
        var person = await CreatePersonAsync(host);
        using var browser = await SignedInAsync(person, company.App);
        await EnterAndExchangeAsync(browser, company.App);
        Task<HttpResponseMessage>? removing = null;
        before.Next = async session =>
        {
            removing = RemoveAsync(company, person);
            await BeforeCommit.UntilItWaitsAsync(host, session, removing);
        };

        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, company.App);

        Assert.Null(before.Next);
        await AssertDoneAsync(await removing!);
        Assert.Equal("code_already_used", await TokenErrorAsync(await RedeemAsync(company.App, Answer(location)["code"], verifier)));
        await AssertHoldsNothingAsync(company.App, person);
    }

    /// <summary>Tidying up a long list does not stop halfway, nor use up what setting up the applications has.</summary>
    [Fact]
    public async Task PeopleHaveALimitOfTheirOwn()
    {
        using var host = On.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var company = await CompanyAsync(host);
        var person = await CreatePersonAsync(host);

        for (var change = 0; change < 600; change++)
            await AssertRefusedAsync(await (change % 2 == 0 ? RemoveAsync(company, person) : SetRolesAsync(company, person)), HttpStatusCode.NotFound, PersonNotFound);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await RemoveAsync(company, person)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SetRolesAsync(company, person)).StatusCode);
        // Roles count with the rest of the application.
        var role = await CreateRoleAsync(company, "Ventas");
        for (var change = 1; change < 60; change++)
            await AssertRefusedAsync(await DeleteRoleAsync(company, Guid.NewGuid()), HttpStatusCode.NotFound, RoleNotFound);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DeleteRoleAsync(company, role)).StatusCode);
    }

    /// <summary>
    /// Somebody inside with everything under way: an invitation to accept, a consent to give, a code to
    /// redeem and a token to renew. Whatever came first, whoever was withdrawn is out and holds nothing.
    /// </summary>
    [RelationalFact]
    public async Task RemovingWhileTheyEnter_LeavesNothing()
    {
        using var company = await CompanyAsync(hosts.SqlServer, "Open");
        var role = await CreateRoleAsync(company, "Ventas");
        for (var round = 0; round < 20; round++)
        {
            var person = await CreatePersonAsync(company.Host);
            var isIn = round % 4 != 3;
            var invitation = await InviteAsync(company, person.Email, role);
            using var browser = await SignedInAsync(person, company.App);
            if (isIn)
                await GiveAccessAsync(person, company.App);
            var tokens = isIn ? await EnterAndExchangeAsync(browser, company.App) : default;
            var (location, verifier) = isIn ? await AuthorizeWithVerifierAsync(browser, company.App) : default;
            var asked = InteractionId(await AuthorizeAsync(browser, company.App, prompt: "consent"));

            var others = new List<Task<HttpResponseMessage>> { AcceptAsync(browser, invitation), CompleteAsync(browser, asked, personId: person.Id) };
            if (isIn)
                others.AddRange([RedeemAsync(company.App, Answer(location)["code"], verifier), RefreshAsync(company.App, tokens)]);
            var removing = RemoveAsync(company, person);
            var silent = AuthorizeAsync(browser, company.App, prompt: "none");
            await Task.WhenAll([removing, silent, .. others]);

            Assert.All(await Task.WhenAll(others), response => Assert.True((int)response.StatusCode < 500, $"Round {round}: {response.StatusCode}"));
            var removed = await removing;
            if (removed.IsSuccessStatusCode)
            {
                Assert.False((await AccessAsync(company.App, person)).IsActive, $"Round {round}");
                await AssertHoldsNothingAsync(company.App, person);
                // Nor do they come back with what they had pending.
                Assert.False((await AcceptAsync(browser, invitation)).IsSuccessStatusCode);
                Assert.Equal("access_denied", Answer(await AuthorizeAsync(browser, company.App))["error"]);
                continue;
            }
            // It came before they were in, which can only be if they were not.
            Assert.False(isIn, $"Round {round}");
            await AssertRefusedAsync(removed, HttpStatusCode.NotFound, PersonNotFound);
            Assert.True((await AccessAsync(company.App, person)).IsActive);
            await AssertDoneAsync(await RemoveAsync(company, person));
            await AssertHoldsNothingAsync(company.App, person);
        }
    }

    // --- Roles ---------------------------------------------------------------------------------

    [Fact] public Task Roles_ReachTheNextToken() => CheckRolesAsync(On);
    [RelationalFact] public Task Roles_ReachTheNextToken_OnSqlServer() => CheckRolesAsync(hosts.SqlServer);

    private static async Task CheckRolesAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        var (seller, buyer) = (await CreateRoleAsync(company, "Ventas"), await CreateRoleAsync(company, "Jefe de compras_2"));
        var person = await CreatePersonAsync(host);
        using var browser = await SignedInAsync(person, company.App);
        var tokens = await EnterAndExchangeAsync(browser, company.App);
        Assert.Empty(RolesIn(tokens));

        var changed = await DataAsync(await SetRolesAsync(company, person, seller, buyer, seller));

        Assert.Equal(["Jefe de compras_2", "Ventas"], changed.GetProperty("roles").EnumerateArray().Select(role => Text(role, "name")));
        Assert.Equal(Json(changed), Json(await PersonAsync(company, person)));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(company.App, tokens)));
        Assert.Equal([null], await NoticesAsync(person, company.App));
        Assert.True((await browser.GetAsync("/ui-api/session")).IsSuccessStatusCode);
        var audited = Assert.Single(await AuditAsync(company, "ORGANIZATION_PERSON_ROLES_CHANGED"));
        Assert.Equal((company.Administrator.Id, company.App.Code), (audited.UserId, audited.ApplicationCode));
        tokens = await ExchangeNextAsync(browser, company.App);
        Assert.Equal(["Jefe de compras_2", "Ventas"], RolesIn(tokens));

        // The same ones, in another order, change nothing.
        await DataAsync(await SetRolesAsync(company, person, buyer, seller));
        var refreshed = await RefreshAsync(company.App, tokens);
        Assert.True(refreshed.IsSuccessStatusCode);
        tokens = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync()).RootElement.Clone();
        Assert.Equal(["Jefe de compras_2", "Ventas"], RolesIn(tokens));
        Assert.Single(await NoticesAsync(person, company.App));
        Assert.Single(await AuditAsync(company, "ORGANIZATION_PERSON_ROLES_CHANGED"));

        // Nor do those that cannot be: all of them or none.
        await AssertRefusedAsync(await SetRolesAsync(company, person, seller, Guid.NewGuid()), HttpStatusCode.NotFound, RoleNotFound);
        var tooMany = Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToArray();
        Guid[] none = [];
        foreach (var body in new object[] { new { }, new { expectedRoleIds = none }, new { roleIds = none }, new { roleIds = tooMany, expectedRoleIds = none }, new { roleIds = none, expectedRoleIds = tooMany } })
            await AssertRefusedAsync(await company.Client.PutAsJsonAsync($"{People(company)}/{person.Id}/roles", body), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await AssertInAsync(company, person.Id, seller, buyer);

        await DataAsync(await SetRolesAsync(company, person));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(company.App, tokens)));
        Assert.Empty(RolesIn(await ExchangeNextAsync(browser, company.App)));
    }

    [Fact] public Task Roles_AreNotChangedOverThoseThatSomebodyElseGave() => CheckOldRolesAsync(On);
    [RelationalFact] public Task Roles_AreNotChangedOverThoseThatSomebodyElseGave_OnSqlServer() => CheckOldRolesAsync(hosts.SqlServer);

    private static async Task CheckOldRolesAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        var (seller, buyer) = (await CreateRoleAsync(company, "Ventas"), await CreateRoleAsync(company, "Compras"));
        var person = await CreatePersonAsync(host);
        await GiveAccessAsync(person, company.App);
        await DataAsync(await ReplaceRolesAsync(company, person, [], buyer));

        // The page of another administrator still shows no role: neither more nor fewer.
        foreach (var wanted in new Guid[][] { [seller], [seller, buyer], [] })
            await AssertRefusedAsync(await ReplaceRolesAsync(company, person, [seller], wanted), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");
        await AssertRefusedAsync(await ReplaceRolesAsync(company, person, [], seller), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");
        await AssertInAsync(company, person.Id, buyer);

        // What was asked is what there is, as when only the answer was lost: nothing is taken from anybody.
        await DataAsync(await ReplaceRolesAsync(company, person, [], buyer));
        Assert.Single(await AuditAsync(company, "ORGANIZATION_PERSON_ROLES_CHANGED"));
        await DataAsync(await ReplaceRolesAsync(company, person, [buyer, buyer], seller));
        await AssertInAsync(company, person.Id, seller);
    }

    [Theory]
    [InlineData("Ventas")]
    [InlineData("  Jefa de zona-2_b  ")]
    [InlineData("Ñandú Ü")]
    [InlineData("7")]
    // As some keyboards write it: the accent apart from its letter.
    [InlineData("Administracio\u0301n")]
    public async Task RoleName_IsWhatTheApplicationReceives(string name)
    {
        using var company = await CompanyAsync(On);

        var response = await company.Client.PostAsJsonAsync(Roles(company), new { name });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await DataAsync(response);
        Assert.Equal((name.Trim().Normalize(), 0, false), (Text(created, "name"), Number(created, "people"), Is(created, "isDefault")));
        Assert.Equal(Json(created), Json(Assert.Single((await DataAsync(await company.Client.GetAsync(Roles(company)))).EnumerateArray())));
        var stored = await InDatabaseAsync(On, db => db.Roles.SingleAsync(role => role.ApplicationSystemId == company.App.Id));
        Assert.Equal(($"{company.App.Code}:{name.Trim().Normalize()}", false, true), (stored.Name, stored.IsSystemRole, stored.IsActive));
        var audited = Assert.Single(await AuditAsync(company, "ORGANIZATION_ROLE_CREATED"));
        Assert.Equal((company.Administrator.Id, company.App.Code, stored.Id.ToString()), (audited.UserId, audited.ApplicationCode, audited.EntityId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a:b")]
    [InlineData("a/b")]
    [InlineData("a.b")]
    [InlineData("a,b")]
    [InlineData("<b>")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\u00a0b")]
    [InlineData("a\u200bb")]
    [InlineData("a\u202eb")]
    [InlineData("a\ufffeb")]
    [InlineData("\u0301")]
    // They are letters, and nothing is seen.
    [InlineData("\u3164")]
    [InlineData("a\u115fb")]
    [InlineData("a\u1160b")]
    [InlineData("Ventas\uffa0")]
    // On a page it is the same as with one space.
    [InlineData("Jefe  A")]
    [InlineData("\U0001F600")]
    [InlineData("aaaaaaaaaabbbbbbbbbbccccccccccddddddddddeeeeeeeeeef")]
    public async Task RoleName_HasOnlyLettersDigitsSpacesAndDashes(string name)
    {
        using var company = await CompanyAsync(On);

        await AssertRefusedAsync(await company.Client.PostAsJsonAsync(Roles(company), new { name }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");

        Assert.False(await InDatabaseAsync(On, db => db.Roles.AnyAsync(role => role.ApplicationSystemId == company.App.Id)));
    }

    [Fact] public Task RoleName_IsUniqueInTheApplication() => CheckUniqueAsync(On);
    [RelationalFact] public Task RoleName_IsUniqueInTheApplication_OnSqlServer() => CheckUniqueAsync(hosts.SqlServer);

    private static async Task CheckUniqueAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        using var other = await AnotherApplicationAsync(company);
        await CreateRoleAsync(company, "Ventas");
        await CreateRoleAsync(other, "Ventas");

        foreach (var same in new[] { "Ventas", "VENTAS", " ventas " })
            await AssertRefusedAsync(await company.Client.PostAsJsonAsync(Roles(company), new { name = same }), HttpStatusCode.Conflict, "ROLE_EXISTS");

        foreach (var number in Enumerable.Range(1, 19))
            await CreateRoleAsync(company, $"Rol {number}");
        await AssertRefusedAsync(await company.Client.PostAsJsonAsync(Roles(company), new { name = "Uno más" }), HttpStatusCode.Conflict, "ROLE_LIMIT_REACHED");
        await CreateRoleAsync(other, "Uno más");
    }

    [Fact] public Task Role_InUse_CannotBeDeleted() => CheckRoleInUseAsync(On);
    [RelationalFact] public Task Role_InUse_CannotBeDeleted_OnSqlServer() => CheckRoleInUseAsync(hosts.SqlServer);

    private static async Task CheckRoleInUseAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        var (role, spare) = (await CreateRoleAsync(company, "Ventas"), await CreateRoleAsync(company, "Compras"));
        var (holder, gone, accepting) = (await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host));
        await GiveAccessAsync(holder, company.App);

        // Somebody has it.
        await DataAsync(await SetRolesAsync(company, holder, role));
        await AssertRefusedAsync(await DeleteRoleAsync(company, role), HttpStatusCode.Conflict, RoleInUse);
        await DataAsync(await SetRolesAsync(company, holder, spare));

        // Whoever enters would get it.
        await ConfigureAsync(company.App, settings => settings.DefaultRoleId = role);
        Assert.Equal([("Compras", false), ("Ventas", true)], (await DataAsync(await company.Client.GetAsync(Roles(company)))).EnumerateArray().Select(item => (Text(item, "name"), Is(item, "isDefault"))));
        await AssertRefusedAsync(await DeleteRoleAsync(company, role), HttpStatusCode.Conflict, RoleInUse);
        await ConfigureAsync(company.App, settings => settings.DefaultRoleId = null);

        // Somebody will, by accepting.
        var canceled = await InviteAsync(company, NewEmail(), role);
        await AssertRefusedAsync(await DeleteRoleAsync(company, role), HttpStatusCode.Conflict, RoleInUse);
        Assert.True((await CancelAsync(company, canceled)).IsSuccessStatusCode);

        // Neither an account that no longer exists nor an invitation that gives nothing any more is somebody.
        await GiveAccessAsync(gone, company.App);
        await DataAsync(await SetRolesAsync(company, gone, role));
        await DeleteAccountAsync(company.App, gone);
        var expired = await InviteAsync(company, NewEmail(), role);
        await AgeAsync(company, expired, TimeSpan.FromDays(8));
        var accepted = await InviteAsync(company, accepting.Email, role);
        using (var browser = await SignedInAsync(accepting, company.App))
            await DataAsync(await AcceptAsync(browser, accepted));
        Assert.Equal(["Ventas", "Ventas"], await InvitedRolesAsync());
        await DataAsync(await SetRolesAsync(company, accepting));

        await AssertDoneAsync(await DeleteRoleAsync(company, role));

        Assert.False(await InDatabaseAsync(host, db => db.Roles.AnyAsync(item => item.Id == role)));
        foreach (var invitation in new[] { canceled, expired, accepted })
            Assert.Null((await StoredAsync(company, invitation)).RoleId);
        // The organization goes on seeing them, and no role that does not exist.
        Assert.Equal([null, null], await InvitedRolesAsync());
        Assert.Equal("Compras", Text(Assert.Single((await DataAsync(await company.Client.GetAsync(Roles(company)))).EnumerateArray()), "name"));
        var audited = Assert.Single(await AuditAsync(company, "ORGANIZATION_ROLE_DELETED"));
        Assert.Equal((company.Administrator.Id, company.App.Code, role.ToString()), (audited.UserId, audited.ApplicationCode, audited.EntityId));
        Assert.Contains("Ventas", audited.MetadataJson);
        await AssertRefusedAsync(await DeleteRoleAsync(company, role), HttpStatusCode.NotFound, RoleNotFound);
        // The name is free again.
        await CreateRoleAsync(company, "ventas");

        async Task<IEnumerable<string?>> InvitedRolesAsync() => (await DataAsync(await company.Client.GetAsync(company.People))).EnumerateArray().Select(item => item.GetProperty("role").GetString()).ToList();
    }

    [Fact]
    public async Task Role_OfAnotherApplication_IsNotFound()
    {
        using var company = await CompanyAsync(On);
        using var other = await AnotherApplicationAsync(company);
        using var foreign = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, company.App);
        var own = await CreateRoleAsync(company, "Ventas");
        var global = await GlobalRoleAsync();
        await DataAsync(await SetRolesAsync(company, person, own));

        foreach (var role in new[] { await CreateRoleAsync(other, "Ventas"), await CreateRoleAsync(foreign, "Ventas"), global })
        {
            await AssertRefusedAsync(await SetRolesAsync(company, person, role), HttpStatusCode.NotFound, RoleNotFound);
            await AssertRefusedAsync(await SetRolesAsync(company, person, own, role), HttpStatusCode.NotFound, RoleNotFound);
            await AssertRefusedAsync(await DeleteRoleAsync(company, role), HttpStatusCode.NotFound, RoleNotFound);
            Assert.True(await InDatabaseAsync(On, db => db.Roles.AnyAsync(item => item.Id == role)));
        }
        await AssertInAsync(company, person.Id, own);

        // What AuthCenter's administrator gave them is neither shown nor taken away.
        await GiveRoleAsync(company.App, global, person);
        await DataAsync(await SetRolesAsync(company, person));
        Assert.Empty((await PersonAsync(company, person)).GetProperty("roles").EnumerateArray());
        Assert.True(await InDatabaseAsync(On, db => db.UserRoles.AnyAsync(held => held.UserId == person.Id && held.RoleId == global)));

        Task<Guid> GlobalRoleAsync() => InDatabaseAsync(On, async db =>
        {
            var name = $"Global-{Guid.NewGuid():N}";
            var role = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = name, CreatedAt = DateTime.UtcNow };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            return role.Id;
        });
    }

    /// <summary>Two administrators of the same organization: a name is taken once, and no role that is given is lost.</summary>
    [RelationalFact]
    public async Task ChangingRolesAtTheSameTime_HasOneOutcome()
    {
        using var company = await CompanyAsync(hosts.SqlServer);
        var person = await CreatePersonAsync(company.Host);
        await GiveAccessAsync(person, company.App);
        for (var round = 0; round < 8; round++)
        {
            var name = $"Rol {round}";
            var created = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => company.Client.PostAsJsonAsync(Roles(company), new { name })));
            var role = (await DataAsync(Assert.Single(created, response => response.StatusCode == HttpStatusCode.Created))).GetProperty("id").GetGuid();
            foreach (var refused in created.Where(response => response.StatusCode != HttpStatusCode.Created))
                await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "ROLE_EXISTS");

            var (giving, deleting) = (ReplaceRolesAsync(company, person, [], role), DeleteRoleAsync(company, role));
            await Task.WhenAll(giving, deleting);

            var exists = await InDatabaseAsync(company.Host, db => db.Roles.AnyAsync(item => item.Id == role));
            if (exists)
                await AssertRefusedAsync(await deleting, HttpStatusCode.Conflict, RoleInUse);
            else
                await AssertRefusedAsync(await giving, HttpStatusCode.NotFound, RoleNotFound);
            Assert.NotEqual((await giving).IsSuccessStatusCode, (await deleting).IsSuccessStatusCode);
            await DataAsync(await SetRolesAsync(company, person));

            // Nor does an invitation go out with a role that is gone.
            var offered = await CreateRoleAsync(company, $"Para invitar {round}");
            var (inviting, removing) = (company.Client.PostAsJsonAsync(company.People, new { email = NewEmail(), roleId = offered }), DeleteRoleAsync(company, offered));
            await Task.WhenAll(inviting, removing);
            if ((await inviting).IsSuccessStatusCode)
                await AssertRefusedAsync(await removing, HttpStatusCode.Conflict, RoleInUse);
            else
                await AssertRefusedAsync(await inviting, HttpStatusCode.NotFound, RoleNotFound);
            Assert.NotEqual((await inviting).IsSuccessStatusCode, (await removing).IsSuccessStatusCode);
        }
    }

    /// <summary>It was made and only its answer was lost: it is tried again, and finds itself made.</summary>
    [RelationalFact]
    public async Task CommitThatGetsNoAnswer_IsMadeOnce()
    {
        var lost = new LostCommit();
        await using var host = With(lost);
        using var company = await CompanyAsync(host);
        var person = await CreatePersonAsync(host);
        await GiveAccessAsync(person, company.App);

        var role = (await LoseAsync(() => company.Client.PostAsJsonAsync(Roles(company), new { name = "Ventas" }))).GetProperty("id").GetGuid();
        await LoseAsync(() => SetRolesAsync(company, person, role));
        await AssertInAsync(company, person.Id, role);
        await DataAsync(await SetRolesAsync(company, person));
        await LoseAsync(() => DeleteRoleAsync(company, role));
        await LoseAsync(() => RemoveAsync(company, person));

        await AssertNotInAsync(company, person.Id);
        Assert.False(await InDatabaseAsync(host, db => db.Roles.AnyAsync(item => item.Id == role)));
        foreach (var (action, times) in new[] { ("ORGANIZATION_ROLE_CREATED", 1), ("ORGANIZATION_PERSON_ROLES_CHANGED", 2), ("ORGANIZATION_ROLE_DELETED", 1), ("ORGANIZATION_PERSON_REMOVED", 1) })
            Assert.Equal((action, times), (action, (await AuditAsync(company, action)).Count));

        async Task<JsonElement> LoseAsync(Func<Task<HttpResponseMessage>> change)
        {
            lost.Next = db => db.ChangeTracker.Entries<AuditLog>().Any();
            var response = await change();
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            Assert.Null(lost.Next);
            return JsonDocument.Parse(body).RootElement.TryGetProperty("data", out var data) ? data.Clone() : default;
        }
    }

    // --- Requests ------------------------------------------------------------------------------

    private static string Application(Company company) => $"/api/organizations/{company.Organization}/applications/{company.App.Id}";
    private static string People(Company company) => $"{Application(company)}/people";
    private static string Roles(Company company) => $"{Application(company)}/roles";

    private static async Task<JsonElement> PeopleAsync(Company company, string query = "") => await DataAsync(await company.Client.GetAsync(People(company) + query));
    private static async Task<JsonElement> PersonAsync(Company company, OrganizationPerson person) =>
        Assert.Single((await PeopleAsync(company)).GetProperty("people").EnumerateArray(), item => item.GetProperty("userId").GetGuid() == person.Id);
    private static async Task<DateTime?> LastEntryAsync(Company company, OrganizationPerson person) =>
        (await PersonAsync(company, person)).GetProperty("lastEntryAt") is { ValueKind: JsonValueKind.String } at ? at.GetDateTime() : null;
    private static Task<HttpResponseMessage> RemoveAsync(Company company, OrganizationPerson person) => company.Client.DeleteAsync($"{People(company)}/{person.Id}");
    /// <summary>As the panel does: with the roles that the person has now as those that were shown.</summary>
    private static async Task<HttpResponseMessage> SetRolesAsync(Company company, OrganizationPerson person, params Guid[] roleIds) =>
        await ReplaceRolesAsync(company, person, await InDatabaseAsync(company.Host, db => db.UserRoles
            .Where(held => held.UserId == person.Id && db.Roles.Any(role => role.Id == held.RoleId && role.ApplicationSystemId == company.App.Id)).Select(held => held.RoleId).ToArrayAsync()), roleIds);
    private static Task<HttpResponseMessage> ReplaceRolesAsync(Company company, OrganizationPerson person, Guid[] expectedRoleIds, params Guid[] roleIds) =>
        company.Client.PutAsJsonAsync($"{People(company)}/{person.Id}/roles", new { roleIds, expectedRoleIds });
    private static async Task<Guid> CreateRoleAsync(Company company, string name) => (await DataAsync(await company.Client.PostAsJsonAsync(Roles(company), new { name }))).GetProperty("id").GetGuid();
    private static Task<HttpResponseMessage> DeleteRoleAsync(Company company, Guid role) => company.Client.DeleteAsync($"{Roles(company)}/{role}");

    private static async Task AssertDoneAsync(HttpResponseMessage response) => Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

    private static async Task<HttpStatusCode> UserInfoAsync(ExternalApp app, JsonElement tokens)
    {
        using var api = app.Host.CreateClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString());
        return (await api.GetAsync("/oauth/userinfo")).StatusCode;
    }

    private static async Task<bool> IsActiveAsync(ExternalApp app, JsonElement tokens) => Is(await IntrospectAsync(app, tokens.GetProperty("access_token").GetString()!), "active");

    private static IEnumerable<string> RolesIn(JsonElement tokens) => new JwtSecurityTokenHandler().ReadJwtToken(tokens.GetProperty("access_token").GetString()).Claims
        .Where(claim => claim.Type == DomainConstants.Claims.Role).Select(claim => claim.Value).Order(StringComparer.Ordinal);

    private static IEnumerable<string> Names(JsonElement item) => item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal);
    private static int Number(JsonElement item, string property) => item.GetProperty(property).GetInt32();

    // --- Data ----------------------------------------------------------------------------------

    /// <summary>The same database on SQL Server, with this in every command or commit.</summary>
    private WebApplicationFactory<Program> With(IInterceptor interceptor) => hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(interceptor))));

    /// <summary>Another application of the same organization, where people only enter invited.</summary>
    private static async Task<Company> AnotherApplicationAsync(Company company)
    {
        var client = await PanelClientAsync(company.Host, company.Administrator);
        var (application, secret) = await RegisterApplicationAsync(client, company.Organization);
        var id = application.GetProperty("id").GetGuid();
        var code = await InDatabaseAsync(company.Host, db => db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync());
        return company with { App = new ExternalApp(id, code, Text(application, "clientId"), secret, company.Host), Client = client };
    }

    private static Task<Guid[]> AddPeopleAsync(ExternalApp app, IEnumerable<string> names) => InDatabaseAsync(app.Host, async db =>
    {
        var people = names.Select(name => (Name: name, Email: NewEmail())).Select(person => new ApplicationUser
        {
            Id = Guid.NewGuid(), FullName = person.Name, Email = person.Email, NormalizedEmail = person.Email.ToUpperInvariant(), UserName = person.Email, NormalizedUserName = person.Email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"), EmailConfirmed = true, IsActive = true, CreatedAt = DateTime.UtcNow
        }).ToArray();
        db.Users.AddRange(people);
        db.UserApplicationAccesses.AddRange(people.Select(person => new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = app.Id, IsActive = true, CreatedAt = DateTime.UtcNow }));
        await db.SaveChangesAsync();
        return people.Select(person => person.Id).ToArray();
    });

    private static Task GiveRoleAsync(ExternalApp app, Guid role, params OrganizationPerson[] people) => GiveRoleAsync(app, role, people.Select(person => person.Id).ToArray());
    private static Task GiveRoleAsync(ExternalApp app, Guid role, Guid[] people) => InDatabaseAsync(app.Host, db =>
    {
        db.UserRoles.AddRange(people.Select(person => new IdentityUserRole<Guid> { UserId = person, RoleId = role }));
        return db.SaveChangesAsync();
    });

    private static Task DeleteAccountAsync(ExternalApp app, OrganizationPerson person) => InDatabaseAsync(app.Host, async db =>
    {
        var user = await db.Users.SingleAsync(item => item.Id == person.Id);
        (user.IsActive, user.DeletedAt) = (false, DateTime.UtcNow);
        return await db.SaveChangesAsync();
    });

    private static Task<UserApplicationAccess> AccessAsync(ExternalApp app, OrganizationPerson person) =>
        InDatabaseAsync(app.Host, db => db.UserApplicationAccesses.AsNoTracking().SingleAsync(item => item.UserId == person.Id && item.ApplicationSystemId == app.Id));

    /// <summary>Neither roles, nor consent, nor codes, nor tokens, nor a session that the application knows of.</summary>
    private static async Task AssertHoldsNothingAsync(ExternalApp app, OrganizationPerson person) => Assert.Equal((0, 0, 0, 0, 0), await InDatabaseAsync(app.Host, async db => (
        await db.UserRoles.CountAsync(held => held.UserId == person.Id && db.Roles.Any(role => role.Id == held.RoleId && role.ApplicationSystemId == app.Id)),
        await db.OAuthConsentGrants.CountAsync(item => item.UserId == person.Id && item.OAuthClient.ApplicationSystemId == app.Id),
        await db.OAuthAuthorizationCodes.CountAsync(item => item.UserId == person.Id && item.OAuthClient.ApplicationSystemId == app.Id && !item.IsUsed),
        await db.RefreshTokens.CountAsync(item => item.UserId == person.Id && item.OAuthClientId == app.ClientId && item.RevokedAt == null),
        await db.SingleSignOnSessionClients.CountAsync(item => item.UserId == person.Id && item.OAuthClient.ApplicationSystemId == app.Id))));

    /// <summary>Does something else, once, before a code is written. With the number of the session of SQL Server that writes it.</summary>
    private sealed class BeforeTheCode : DbCommandInterceptor
    {
        public Func<int, Task>? Next { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && command.CommandText.Contains("INSERT INTO [OAuthAuthorizationCodes]", StringComparison.Ordinal))
            {
                Next = null;
                await next(((SqlConnection)command.Connection!).ServerProcessId);
            }
            return result;
        }
    }

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Of people: AuthCenter does its own things meanwhile.
            if (command.CommandText.Contains("[UserApplicationAccesses]", StringComparison.Ordinal))
                Count++;
            return ValueTask.FromResult(result);
        }
    }
}
