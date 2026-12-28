using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>What people do with their organizations. Who may reach which one is <see cref="OrganizationIsolationTests"/>.</summary>
public sealed class OrganizationTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Route = "/api/organizations";
    private const string CurrentTerms = "2026-12";
    private const string MemberChange = "organization.member.change";
    private const OrganizationMemberRole Administrator = OrganizationMemberRole.Administrator;
    private const OrganizationMemberRole Reader = OrganizationMemberRole.Reader;

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;
    private WebApplicationFactory<Program> Off => hosts.SwitchedOff;

    // --- Creating ------------------------------------------------------------------------------

    [Fact]
    public async Task Create_MakesTheCreatorAdministrator_AndRecordsTheTerms()
    {
        var person = await CreatePersonAsync(On);
        using var panel = await PanelClientAsync(On, person);
        var home = await DataAsync(await panel.GetAsync(Route));
        Assert.True(home.GetProperty("canCreate").GetBoolean());
        Assert.Equal(JsonValueKind.Null, home.GetProperty("creationBlockedCode").ValueKind);
        Assert.Equal(CurrentTerms, home.GetProperty("termsVersion").GetString());
        Assert.Equal("https://authcenter.test/terms", home.GetProperty("termsUrl").GetString());
        Assert.Equal("https://authcenter.test/data-processing", home.GetProperty("dataProcessingUrl").GetString());
        Assert.Empty(home.GetProperty("organizations").EnumerateArray());

        var response = await CreateAsync(panel, "  Peñafiel S.A. de C.V. ");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await DataAsync(response);
        var id = created.GetProperty("id").GetGuid();
        Assert.EndsWith($"{Route}/{id}", response.Headers.Location!.AbsolutePath);
        AssertOrganization(created);
        AssertOrganization(await DataAsync(await panel.GetAsync($"{Route}/{id}")));
        var listed = Assert.Single((await DataAsync(await panel.GetAsync(Route))).GetProperty("organizations").EnumerateArray());
        Assert.Equal(id, listed.GetProperty("id").GetGuid());
        AssertOrganization(listed);

        var stored = await InDatabaseAsync(On, db => db.Organizations.AsNoTracking().Include(item => item.Members).SingleAsync(item => item.Id == id));
        Assert.Equal((CurrentTerms, person.Id), (stored.AcceptedTermsVersion, stored.CreatedByUserId));
        Assert.Equal(stored.CreatedAt, stored.AcceptedTermsAt);
        Assert.Equal((person.Id, Administrator), Assert.Single(stored.Members.Select(member => (member.UserId, member.Role))));
        var audit = Assert.Single(await AuditAsync(On, id));
        Assert.Equal(("ORGANIZATION_CREATED", person.Id), (audit.Action, audit.UserId));

        static void AssertOrganization(JsonElement item)
        {
            Assert.Equal("Peñafiel S.A. de C.V.", item.GetProperty("name").GetString());
            Assert.Equal("Active", item.GetProperty("status").GetString());
            Assert.Equal("Administrator", item.GetProperty("role").GetString());
        }
    }

    [Fact]
    public async Task Create_Twice_WithTheSameKey_MakesOneOrganization()
    {
        var person = await CreatePersonAsync(On);
        using var panel = await PanelClientAsync(On, person);
        var key = Guid.NewGuid().ToString();

        var first = await CreateAsync(panel, "Doble Clic", key: key);
        var second = await CreateAsync(panel, "Doble Clic", key: key);

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal((await DataAsync(first)).GetProperty("id").GetGuid(), (await DataAsync(second)).GetProperty("id").GetGuid());
        Assert.Equal(1, await CountOrganizationsAsync(On, person));
    }

    [Fact]
    public async Task Create_WhenSwitchedOff()
    {
        var person = await CreatePersonAsync(Off);
        var existing = await CreateOrganizationAsync(Off, person);
        using var panel = await PanelClientAsync(Off, person);

        await AssertRefusedAsync(await CreateAsync(panel, "Acme"), HttpStatusCode.Forbidden, "ORGANIZATIONS_DISABLED");

        var home = await DataAsync(await panel.GetAsync(Route));
        AssertCreationBlocked(home, "ORGANIZATIONS_DISABLED");
        Assert.Equal(existing, Assert.Single(home.GetProperty("organizations").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(1, await CountOrganizationsAsync(Off, person));
    }

    [Fact]
    public async Task Create_WithoutAConfirmedEmail()
    {
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        using var panel = await PanelClientAsync(On, person);

        await AssertRefusedAsync(await CreateAsync(panel, "Acme"), HttpStatusCode.Forbidden, "EMAIL_NOT_CONFIRMED");

        AssertCreationBlocked(await DataAsync(await panel.GetAsync(Route)), "EMAIL_NOT_CONFIRMED");
        Assert.Equal(0, await CountOrganizationsAsync(On, person));
    }

    [Theory]
    [InlineData("2025-01")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Create_WithOldTerms(string? accepted)
    {
        var person = await CreatePersonAsync(On);
        using var panel = await PanelClientAsync(On, person);

        await AssertRefusedAsync(await CreateAsync(panel, "Acme", accepted), HttpStatusCode.Conflict, "TERMS_CHANGED");

        Assert.Equal(0, await CountOrganizationsAsync(On, person));
        // The person has not accepted anything yet, so this does not prevent creating one.
        Assert.True((await DataAsync(await panel.GetAsync(Route))).GetProperty("canCreate").GetBoolean());
    }

    [Fact]
    public async Task Create_BeyondTheLimit()
    {
        var person = await CreatePersonAsync(On);
        var other = await CreatePersonAsync(On);
        var first = await CreateOrganizationAsync(On, person);
        await CreateOrganizationAsync(On, person);
        // Neither a closed one nor one where the person only reads counts.
        await SetStatusAsync(On, await CreateOrganizationAsync(On, person), OrganizationStatus.Closed);
        await CreateOrganizationAsync(On, other, (person, Reader));
        using var panel = await PanelClientAsync(On, person);

        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(panel, "La tercera")).StatusCode);
        // The limit comes before the terms.
        await AssertRefusedAsync(await CreateAsync(panel, "La cuarta", "2025-01"), HttpStatusCode.Conflict, "ORGANIZATION_LIMIT_REACHED");
        AssertCreationBlocked(await DataAsync(await panel.GetAsync(Route)), "ORGANIZATION_LIMIT_REACHED");

        await SetStatusAsync(On, first, OrganizationStatus.Closed);
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(panel, "La cuarta")).StatusCode);
    }

    [Fact]
    public async Task Create_WhileAdministratorOfASuspendedOne()
    {
        var administrator = await CreatePersonAsync(On);
        var reader = await CreatePersonAsync(On);
        var suspended = await CreateOrganizationAsync(On, administrator, (reader, Reader));
        await CreateOrganizationAsync(On, administrator);
        await CreateOrganizationAsync(On, administrator);
        await SetStatusAsync(On, suspended, OrganizationStatus.Suspended, "Phishing");
        using var administratorPanel = await PanelClientAsync(On, administrator);
        using var readerPanel = await PanelClientAsync(On, reader);

        // Also over the limit: being blocked is what counts.
        await AssertRefusedAsync(await CreateAsync(administratorPanel, "Otra"), HttpStatusCode.Forbidden, "ORGANIZATION_CREATION_BLOCKED");
        AssertCreationBlocked(await DataAsync(await administratorPanel.GetAsync(Route)), "ORGANIZATION_CREATION_BLOCKED");
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(readerPanel, "Otra")).StatusCode);

        var seen = await DataAsync(await readerPanel.GetAsync($"{Route}/{suspended}"));
        Assert.Equal(("Suspended", "Phishing", "Reader"), (seen.GetProperty("status").GetString(), seen.GetProperty("statusReason").GetString(), seen.GetProperty("role").GetString()));
    }

    [Theory]
    [InlineData("acme.com")]
    [InlineData("Auth-Center")]
    [InlineData(" x ")]
    public async Task Create_WithAForbiddenName(string name)
    {
        var person = await CreatePersonAsync(On);
        using var panel = await PanelClientAsync(On, person);

        await AssertRefusedAsync(await CreateAsync(panel, name), HttpStatusCode.BadRequest, "VALIDATION_FAILED");

        Assert.Equal(0, await CountOrganizationsAsync(On, person));
    }

    [Fact]
    public async Task Create_IsLimitedPerAddress()
    {
        using var limited = On.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var client = limited.CreateClient();

        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await CreateAsync(client, "Acme")).StatusCode);

        await AssertRefusedAsync(await CreateAsync(client, "Acme"), HttpStatusCode.TooManyRequests, "RATE_LIMIT_EXCEEDED");
    }

    // --- Members -------------------------------------------------------------------------------

    [Fact] public Task Members_AreSeenByEveryMember_AndChangedByAnAdministrator() => SeeAndChangeMembersAsync(On);
    [RelationalFact] public Task Members_AreSeenAndChanged_OnSqlServer() => SeeAndChangeMembersAsync(hosts.SqlServer);

    private static async Task SeeAndChangeMembersAsync(WebApplicationFactory<Program> factory)
    {
        var administrator = await CreatePersonAsync(factory);
        var member = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, administrator, (member, Reader));
        await CreateOrganizationAsync(factory, await CreatePersonAsync(factory), (await CreatePersonAsync(factory), Reader));
        using var panel = await PanelClientAsync(factory, administrator);
        using var memberPanel = await PanelClientAsync(factory, member);

        var seen = await MembersAsync(memberPanel, organization);
        Assert.Equal(new[] { administrator.Id, member.Id }.Order(), seen.Keys.Order());
        Assert.Equal(
            new[] { (administrator.Email, "Administrator", true), (member.Email, "Reader", true) }.Order(),
            seen.Values.Select(item => (item.GetProperty("email").GetString()!, item.GetProperty("role").GetString()!, item.GetProperty("isActive").GetBoolean())).Order());

        var changed = await DataAsync(await ChangeAsync(panel, administrator, organization, member, "Administrator", seen[member.Id].GetProperty("version").GetInt64()));
        Assert.Equal("Administrator", changed.GetProperty("role").GetString());
        Assert.Equal(member.Id, changed.GetProperty("userId").GetGuid());
        Assert.Equal(seen[member.Id].GetProperty("version").GetInt64() + 1, changed.GetProperty("version").GetInt64());

        // There is another administrator now, so leaving is allowed.
        await DataAsync(await ChangeAsync(panel, administrator, organization, administrator, "Reader"));
        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(memberPanel, member, organization, administrator)).StatusCode);

        Assert.Equal([member.Id], (await MembersAsync(memberPanel, organization)).Keys);
        var listed = Assert.Single((await DataAsync(await memberPanel.GetAsync(Route))).GetProperty("organizations").EnumerateArray());
        Assert.Equal((organization, "Administrator"), (listed.GetProperty("id").GetGuid(), listed.GetProperty("role").GetString()));
        Assert.Equal(
            [("ORGANIZATION_MEMBER_ROLE_CHANGED", administrator.Id), ("ORGANIZATION_MEMBER_ROLE_CHANGED", administrator.Id), ("ORGANIZATION_MEMBER_REMOVED", member.Id)],
            (await AuditAsync(factory, organization)).Select(item => (item.Action, item.UserId!.Value)));
        Assert.All(await AuditAsync(factory, organization), item => Assert.NotNull(item.MetadataJson));
    }

    [Fact]
    public async Task MemberChanges_NeedTheProof()
    {
        var administrator = await CreatePersonAsync(On);
        var member = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, administrator, (member, Reader));
        using var panel = await PanelClientAsync(On, administrator);
        var path = $"{Route}/{organization}/members/{member.Id}";

        await AssertRefusedAsync(await panel.PutAsJsonAsync(path, new { role = "Administrator" }), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        await AssertRefusedAsync(await panel.DeleteAsync(path), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        // A proof is for one purpose, and for one change.
        await panel.AddReauthenticationProofAsync(administrator.Password, "session.revoke-all");
        await AssertRefusedAsync(await panel.DeleteAsync(path), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        await panel.AddReauthenticationProofAsync(administrator.Password, MemberChange);
        await AssertRefusedAsync(await panel.DeleteAsync($"{Route}/{organization}/members/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "ORGANIZATION_MEMBER_NOT_FOUND");
        await AssertRefusedAsync(await panel.DeleteAsync(path), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");

        Assert.Equal("Reader", (await MembersAsync(panel, organization))[member.Id].GetProperty("role").GetString());
        Assert.Empty(await AuditAsync(On, organization));
    }

    [Fact]
    public async Task RemovedMember_LosesAccessAtOnce()
    {
        var administrator = await CreatePersonAsync(On);
        var member = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, administrator, (member, Administrator));
        using var panel = await PanelClientAsync(On, administrator);
        using var memberPanel = await PanelClientAsync(On, member);
        Assert.Equal(HttpStatusCode.OK, (await memberPanel.GetAsync($"{Route}/{organization}")).StatusCode);

        await DataAsync(await ChangeAsync(panel, administrator, organization, member, "Reader"));
        await AssertRefusedAsync(await memberPanel.DeleteAsync($"{Route}/{organization}/members/{administrator.Id}"), HttpStatusCode.Forbidden, "ORGANIZATION_ROLE_REQUIRED");

        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(panel, administrator, organization, member)).StatusCode);
        await AssertRefusedAsync(await memberPanel.GetAsync($"{Route}/{organization}"), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND");
        Assert.Empty((await DataAsync(await memberPanel.GetAsync(Route))).GetProperty("organizations").EnumerateArray());
    }

    [Fact]
    public async Task LastAdministrator_CannotBeRemovedNorDemoted()
    {
        var administrator = await CreatePersonAsync(On);
        var inactive = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, administrator, (inactive, Administrator), (await CreatePersonAsync(On), Reader));
        await SetActiveAsync(inactive, false);
        using var panel = await PanelClientAsync(On, administrator);

        await AssertRefusedAsync(await ChangeAsync(panel, administrator, organization, administrator, "Reader"), HttpStatusCode.Conflict, "LAST_ORGANIZATION_ADMINISTRATOR");
        await AssertRefusedAsync(await RemoveAsync(panel, administrator, organization, administrator), HttpStatusCode.Conflict, "LAST_ORGANIZATION_ADMINISTRATOR");
        var members = await MembersAsync(panel, organization);
        Assert.Equal("Administrator", members[administrator.Id].GetProperty("role").GetString());
        Assert.False(members[inactive.Id].GetProperty("isActive").GetBoolean());

        await SetActiveAsync(inactive, true);
        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(panel, administrator, organization, administrator)).StatusCode);
    }

    [Fact]
    public async Task AdministratorWithdrawnFromThePanel_DoesNotCount()
    {
        var administrator = await CreatePersonAsync(On);
        var withdrawn = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, administrator, (withdrawn, Administrator));
        await SetPanelAccessAsync(On, withdrawn, active: false);
        using var panel = await PanelClientAsync(On, administrator);

        await AssertRefusedAsync(await ChangeAsync(panel, administrator, organization, administrator, "Reader"), HttpStatusCode.Conflict, "LAST_ORGANIZATION_ADMINISTRATOR");
        await AssertRefusedAsync(await RemoveAsync(panel, administrator, organization, administrator), HttpStatusCode.Conflict, "LAST_ORGANIZATION_ADMINISTRATOR");

        // The panel is told, so that it does not offer what would be refused.
        var member = (await MembersAsync(panel, organization))[withdrawn.Id];
        Assert.Equal((true, false), (member.GetProperty("isActive").GetBoolean(), member.GetProperty("canOpenPanel").GetBoolean()));

        await SetPanelAccessAsync(On, withdrawn, active: true);
        Assert.True((await MembersAsync(panel, organization))[withdrawn.Id].GetProperty("canOpenPanel").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(panel, administrator, organization, administrator)).StatusCode);
    }

    [Fact]
    public async Task StaleVersion_Conflicts()
    {
        var administrator = await CreatePersonAsync(On);
        var member = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, administrator, (member, Reader));
        using var panel = await PanelClientAsync(On, administrator);
        var loaded = (await MembersAsync(panel, organization))[member.Id].GetProperty("version").GetInt64();
        await DataAsync(await ChangeAsync(panel, administrator, organization, member, "Administrator", loaded));

        await AssertRefusedAsync(await ChangeAsync(panel, administrator, organization, member, "Reader", loaded), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");

        Assert.Equal("Administrator", (await MembersAsync(panel, organization))[member.Id].GetProperty("role").GetString());
    }

    [Theory]
    [InlineData("Owner")]
    [InlineData("1")]
    [InlineData("administrator")]
    public async Task ChangeMember_WithAnUnknownRole(string role)
    {
        var administrator = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, administrator);
        using var panel = await PanelClientAsync(On, administrator);

        await AssertRefusedAsync(await ChangeAsync(panel, administrator, organization, administrator, role), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    // --- Sessions ------------------------------------------------------------------------------

    [Fact]
    public async Task MembersNeverReceiveAdministrationPermissions()
    {
        var person = await CreatePersonAsync(On);
        await CreateOrganizationAsync(On, person);
        using var panel = await PanelClientAsync(On, person);

        var claims = new JwtSecurityTokenHandler().ReadJwtToken(panel.DefaultRequestHeaders.Authorization!.Parameter).Claims.ToList();

        Assert.Equal([DomainConstants.SystemCodes.Organizations], claims.Where(claim => claim.Type == DomainConstants.Claims.Applications).Select(claim => claim.Value));
        Assert.DoesNotContain(claims, claim => claim.Type == DomainConstants.Claims.Permissions);
        Assert.Equal(HttpStatusCode.Forbidden, (await panel.GetAsync("/api/users")).StatusCode);
    }

    /// <summary>Taking the access away, or the account, ends the session, and every request checks its session.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAccountOrAccessToThePanel_TheOpenSessionEnds(bool deactivateAccount)
    {
        var person = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, person);
        using var panel = await PanelClientAsync(On, person);
        Assert.Equal(HttpStatusCode.OK, (await panel.GetAsync($"{Route}/{organization}")).StatusCode);

        await using (var scope = On.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<IUserAccessService>();
            var panelId = await InDatabaseAsync(On, db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync());
            Assert.True((deactivateAccount ? await users.DeactivateUserAsync(person.Id) : await users.RevokeAccessAsync(person.Id, panelId)).IsSuccess);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await panel.GetAsync($"{Route}/{organization}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await panel.GetAsync(Route)).StatusCode);
    }

    // --- At the same time, on SQL Server ----------------------------------------------------------

    [RelationalFact]
    public async Task SimultaneousRemovals_LeaveAnAdministrator()
    {
        var factory = hosts.SqlServer;
        var one = await CreatePersonAsync(factory);
        var other = await CreatePersonAsync(factory);
        using var onePanel = await PanelClientAsync(factory, one);
        using var otherPanel = await PanelClientAsync(factory, other);

        for (var round = 0; round < 20; round++)
        {
            var organization = await CreateOrganizationAsync(factory, one, (other, Administrator));
            await onePanel.AddReauthenticationProofAsync(one.Password, MemberChange);
            await otherPanel.AddReauthenticationProofAsync(other.Password, MemberChange);

            var responses = await Task.WhenAll(
                onePanel.DeleteAsync($"{Route}/{organization}/members/{other.Id}"),
                otherPanel.DeleteAsync($"{Route}/{organization}/members/{one.Id}"));

            // Whoever came second had been removed: at the door, or when checked again under the lock.
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NotFound], responses.Select(response => response.StatusCode).Order());
            Assert.Equal(1, await InDatabaseAsync(factory, db => db.OrganizationMembers.CountAsync(item => item.OrganizationId == organization && item.Role == Administrator)));
            Assert.Equal("ORGANIZATION_MEMBER_REMOVED", Assert.Single(await AuditAsync(factory, organization)).Action);
        }
    }

    [RelationalFact]
    public async Task SimultaneousCreations_RespectTheLimit()
    {
        var factory = hosts.SqlServer;
        var person = await CreatePersonAsync(factory);
        using var panel = await PanelClientAsync(factory, person);

        var responses = await Task.WhenAll(Enumerable.Range(1, 6).Select(number => CreateAsync(panel, $"Empresa {number}")));

        Assert.Equal(3, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.Created))
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "ORGANIZATION_LIMIT_REACHED");
        Assert.Equal(3, await CountOrganizationsAsync(factory, person));
    }

    // --- Requests ------------------------------------------------------------------------------

    private static Task<HttpResponseMessage> CreateAsync(HttpClient client, string name, string? acceptedTermsVersion = CurrentTerms, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = JsonContent.Create(new { name, acceptedTermsVersion }) };
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> ChangeAsync(HttpClient client, OrganizationPerson actor, Guid organization, OrganizationPerson member, string role, long? version = null)
    {
        await client.AddReauthenticationProofAsync(actor.Password, MemberChange);
        return await client.PutAsJsonAsync($"{Route}/{organization}/members/{member.Id}", new { role, version });
    }

    private static async Task<HttpResponseMessage> RemoveAsync(HttpClient client, OrganizationPerson actor, Guid organization, OrganizationPerson member)
    {
        await client.AddReauthenticationProofAsync(actor.Password, MemberChange);
        return await client.DeleteAsync($"{Route}/{organization}/members/{member.Id}");
    }

    private static async Task<Dictionary<Guid, JsonElement>> MembersAsync(HttpClient client, Guid organization) =>
        (await DataAsync(await client.GetAsync($"{Route}/{organization}/members"))).EnumerateArray().ToDictionary(item => item.GetProperty("userId").GetGuid());

    // --- Expectations and data -------------------------------------------------------------------

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(code, await ErrorCodeAsync(response));
        Assert.Equal(status, response.StatusCode);
    }

    private static void AssertCreationBlocked(JsonElement home, string code)
    {
        Assert.False(home.GetProperty("canCreate").GetBoolean());
        Assert.Equal(code, home.GetProperty("creationBlockedCode").GetString());
    }

    private static Task<List<AuditLog>> AuditAsync(WebApplicationFactory<Program> factory, Guid organization) => InDatabaseAsync(factory, db =>
        db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == organization).OrderBy(item => item.CreatedAt).ToListAsync());

    private static Task<int> CountOrganizationsAsync(WebApplicationFactory<Program> factory, OrganizationPerson person) =>
        InDatabaseAsync(factory, db => db.Organizations.CountAsync(item => item.Members.Any(member => member.UserId == person.Id)));

    private Task SetActiveAsync(OrganizationPerson person, bool active) => InDatabaseAsync(On, async db =>
    {
        (await db.Users.SingleAsync(item => item.Id == person.Id)).IsActive = active;
        return await db.SaveChangesAsync();
    });
}
