using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AuthCenter.Api.Authorization;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter where every domain has its record published and organizations may have their own identity provider.</summary>
public sealed class OrganizationIsolationFactory : AuthCenterWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Organizations:SignOnEnabled", "true");
        builder.ConfigureTestServices(services => services.AddSingleton<IDomainRecords>(new TestDomainRecords { Otherwise = DomainRecordResult.Found }));
    }
}

/// <summary>
/// No organization reaches another. The routes come from the running application, so a new one is
/// tried here without being listed; only a route that names something inside an organization has to
/// say, in <see cref="NestedResources"/>, how to ask for it, and it fails until it does. A new kind
/// of resource is added to <see cref="CreateOrganizationWithEverythingAsync"/>.
/// </summary>
public sealed partial class OrganizationIsolationTests(OrganizationIsolationFactory factory) : IClassFixture<OrganizationIsolationFactory>
{
    /// <summary>
    /// A valid request for a resource of an organization: its other route values, its body and the
    /// proof it needs; and how the resource is stored, to see whether a request changed it. A read that
    /// shows one resource at a time says in <c>AlsoRead</c> which other one to look at for leaks, and a body
    /// that names something of the organization is made by <c>BodyOf</c>.
    /// </summary>
    private sealed record NestedResource(
        Func<TestOrganization, Dictionary<string, string>> RouteValues,
        Func<AuthCenterDbContext, TestOrganization, Task<object?>> Describe,
        object? Body = null,
        string? ProofPurpose = null,
        Func<TestOrganization, Dictionary<string, string>>? AlsoRead = null,
        Func<TestOrganization, object>? BodyOf = null);

    // Only what the route names is found here. A route that takes the id of another organization's
    // resource in its query or its body needs a test of its own.
    private static readonly Dictionary<string, NestedResource> NestedResources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PUT api/organizations/{organizationId:guid}/members/{userId:guid}"] =
            new(ReaderInRoute, DescribeReaderAsync, new { role = "Administrator" }, MemberChangePurpose),
        ["DELETE api/organizations/{organizationId:guid}/members/{userId:guid}"] =
            new(ReaderInRoute, DescribeReaderAsync, ProofPurpose: MemberChangePurpose),
        [$"GET {Application}"] = new(ActiveInRoute, DescribeApplicationsAsync, AlsoRead: InactiveInRoute),
        [$"PUT {Application}/access"] = new(ActiveInRoute, DescribeApplicationsAsync, new { entry = "Open", allowPassword = true }),
        [$"PUT {Application}/appearance"] = new(ActiveInRoute, DescribeApplicationsAsync, new { name = "Renamed", primaryColor = "#2563EB", backgroundColor = "#F8FAFC" }),
        [$"PUT {Application}/connection"] =
            new(ActiveInRoute, DescribeApplicationsAsync, new { redirectUris = new[] { "https://other.example.test/callback" }, postLogoutRedirectUris = Array.Empty<string>(), allowedOrigins = Array.Empty<string>() }),
        [$"POST {Application}/activate"] = new(InactiveInRoute, DescribeApplicationsAsync),
        [$"POST {Application}/rotate-secret"] = new(ActiveInRoute, DescribeApplicationsAsync, ProofPurpose: "organization.application.rotate-secret"),
        [$"POST {Application}/deactivate"] = new(ActiveInRoute, DescribeApplicationsAsync, ProofPurpose: DeactivatePurpose),
        // An application that never changed is the version 0, and so is its connection.
        [$"POST {Application}/promote"] = new(ActiveInRoute, DescribeApplicationsAsync, new { connectionVersion = 0, version = 0 }, "organization.application.promote"),
        [$"POST {Domain}/check"] = new(DomainInRoute, DescribeDomainAsync),
        [$"DELETE {Domain}"] = new(DomainInRoute, DescribeDomainAsync),
        [$"GET {Application}/invitations"] = new(ActiveInRoute, DescribeInvitationsAsync),
        [$"POST {Application}/invitations"] = new(ActiveInRoute, DescribeInvitationsAsync, new { email = "somebody@example.com" }),
        [$"POST {Invitation}/resend"] = new(ToApplicationInRoute, DescribeInvitationsAsync),
        [$"DELETE {Invitation}"] = new(ToTeamInRoute, DescribeInvitationsAsync),
        [$"GET {Application}/people"] = new(ActiveInRoute, DescribePeopleAsync),
        [$"GET {Person}"] = new(CustomerInRoute, DescribePeopleAsync),
        [$"DELETE {Person}"] = new(CustomerInRoute, DescribePeopleAsync),
        [$"PUT {Person}/roles"] = new(CustomerInRoute, DescribePeopleAsync, BodyOf: organization => new { roleIds = Array.Empty<Guid>(), expectedRoleIds = new[] { organization.HeldRole.Id } }),
        [$"GET {Application}/roles"] = new(ActiveInRoute, DescribePeopleAsync),
        [$"POST {Application}/roles"] = new(ActiveInRoute, DescribePeopleAsync, new { name = "Ventas" }),
        [$"DELETE {Application}/roles/{{roleId:guid}}"] = new(FreeRoleInRoute, DescribePeopleAsync)
    };

    private const string Application = "api/organizations/{organizationId:guid}/applications/{applicationId:guid}";
    private const string Domain = "api/organizations/{organizationId:guid}/domains/{domainId:guid}";
    private const string Invitation = "api/organizations/{organizationId:guid}/invitations/{invitationId:guid}";
    private const string Person = $"{Application}/people/{{userId:guid}}";
    private const string MemberChangePurpose = "organization.member.change";
    private const string DeactivatePurpose = "organization.application.deactivate";

    private static Dictionary<string, string> ReaderInRoute(TestOrganization organization) => new() { ["userId"] = organization.Reader.Id.ToString() };

    private static async Task<object?> DescribeReaderAsync(AuthCenterDbContext db, TestOrganization organization) =>
        await db.OrganizationMembers.AsNoTracking().Where(item => item.OrganizationId == organization.Id && item.UserId == organization.Reader.Id)
            .Select(item => new { item.Id, item.Role, item.CreatedAt, item.Version }).SingleOrDefaultAsync();

    private static Dictionary<string, string> ActiveInRoute(TestOrganization organization) => new() { ["applicationId"] = organization.Active.Id.ToString() };
    private static Dictionary<string, string> InactiveInRoute(TestOrganization organization) => new() { ["applicationId"] = organization.Inactive.Id.ToString() };

    private static async Task<object?> DescribeApplicationsAsync(AuthCenterDbContext db, TestOrganization organization)
    {
        Guid[] ids = [organization.Active.Id, organization.Inactive.Id];
        return await db.OAuthClients.AsNoTracking().Where(client => ids.Contains(client.ApplicationSystemId)).OrderBy(client => client.Id)
            .Select(client => new
            {
                client.ApplicationSystemId, client.ApplicationSystem.OrganizationId, client.ApplicationSystem.Name, client.ApplicationSystem.IsActive, client.ApplicationSystem.ProductionAt, client.ApplicationSystem.Version,
                client.ApplicationSystem.RegistrationSettings!.RegistrationMode, client.ClientId, client.HashedClientSecret, client.RedirectUrisJson, client.PostLogoutRedirectUrisJson,
                client.AllowedCorsOriginsJson, client.BackchannelLogoutUri, ConnectionVersion = client.Version
            }).ToListAsync();
    }

    private static Dictionary<string, string> DomainInRoute(TestOrganization organization) => new() { ["domainId"] = organization.Domain.Id.ToString() };

    private static async Task<object?> DescribeDomainAsync(AuthCenterDbContext db, TestOrganization organization) =>
        await db.OrganizationDomains.AsNoTracking().Where(item => item.Id == organization.Domain.Id)
            .Select(item => new { item.OrganizationId, item.Name, item.Token, item.VerifiedAt, item.LostAt, item.AnsweredAt, item.NextCheckAt, item.FailedChecks, item.Version }).SingleOrDefaultAsync();

    private static Dictionary<string, string> ToApplicationInRoute(TestOrganization organization) => new() { ["invitationId"] = organization.ToApplication.Id.ToString() };
    private static Dictionary<string, string> ToTeamInRoute(TestOrganization organization) => new() { ["invitationId"] = organization.ToTeam.Id.ToString() };

    private static async Task<object?> DescribeInvitationsAsync(AuthCenterDbContext db, TestOrganization organization) =>
        await db.OrganizationInvitations.AsNoTracking().Where(item => item.OrganizationId == organization.Id).OrderBy(item => item.Id)
            .Select(item => new { item.Id, item.ApplicationSystemId, item.MemberRole, item.Email, item.TokenHash, item.CreatedAt, item.ExpiresAt, item.AcceptedAt, item.EndedAt }).ToListAsync();

    private static Dictionary<string, string> CustomerInRoute(TestOrganization organization) => new(ActiveInRoute(organization)) { ["userId"] = organization.Customer.Id.ToString() };
    private static Dictionary<string, string> FreeRoleInRoute(TestOrganization organization) => new(ActiveInRoute(organization)) { ["roleId"] = organization.FreeRole.Id.ToString() };

    private static async Task<object?> DescribePeopleAsync(AuthCenterDbContext db, TestOrganization organization) => new
    {
        Roles = await db.Roles.AsNoTracking().Where(role => role.ApplicationSystemId == organization.Active.Id).OrderBy(role => role.Id).Select(role => new { role.Id, role.Name, role.DisplayName }).ToListAsync(),
        People = await db.UserApplicationAccesses.AsNoTracking().Where(access => access.ApplicationSystemId == organization.Active.Id).OrderBy(access => access.Id)
            .Select(access => new { access.Id, access.UserId, access.IsActive, access.RevokedAt }).ToListAsync(),
        Held = await db.UserRoles.AsNoTracking().Where(held => db.Roles.Any(role => role.Id == held.RoleId && role.ApplicationSystemId == organization.Active.Id))
            .OrderBy(held => held.UserId).ThenBy(held => held.RoleId).Select(held => new { held.UserId, held.RoleId }).ToListAsync()
    };

    /// <summary>What the access attribute answers; none of them may reach someone who is allowed in.</summary>
    private static readonly string[] AccessCodes =
        ["ORGANIZATION_SIGN_IN_REQUIRED", "ORGANIZATION_NOT_FOUND", "ORGANIZATION_ROLE_REQUIRED", "ORGANIZATION_SUSPENDED"];

    /// <summary>Everything under api/organizations, and whatever names an organization anywhere else.</summary>
    public static bool IsOrganizationRoute(RouteEndpoint e) =>
        e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/organizations", StringComparison.OrdinalIgnoreCase) ||
        e.RoutePattern.GetParameter(OrganizationAccessAttribute.RouteParameter) is not null;

    [Theory]
    [InlineData("api/organizations", true)]
    [InlineData("/api/organizations/{organizationId:guid}/close", true)]
    [InlineData("api/reports/{organizationId:guid}", true)]
    // The administrator of AuthCenter, who acts on every organization, with permissions.
    [InlineData("api/organization-administration/{id:guid}", false)]
    public void OrganizationRoutes_AreRecognizedWhereverTheyAre(string pattern, bool expected) =>
        Assert.Equal(expected, IsOrganizationRoute(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0, null, null)));

    [Fact]
    public void EveryOrganizationRoute_DeclaresItsAccess()
    {
        Assert.All(Routes(), route =>
        {
            Assert.True(route.Access is not null, $"{route} does not declare its access.");
            if (route.HasOrganization)
                Assert.True(route.Access!.Level is OrganizationAccessLevel.Member or OrganizationAccessLevel.Administrator, $"{route} does not ask for a member.");
            if (route.HasOrganization && !route.IsRead)
                Assert.True(route.Access!.Level == OrganizationAccessLevel.Administrator, $"{route} changes an organization without asking for an administrator.");
        });
    }

    [Fact]
    public async Task EveryOrganizationRoute_RejectsWhoeverIsNotAllowed()
    {
        var (a, b) = await CreateScenarioAsync();
        var outsider = await CreatePersonAsync(factory);
        using var anonymous = factory.CreateClient();
        using var administratorOfA = await PanelClientAsync(factory, a.Administrator);
        using var readerOfA = await PanelClientAsync(factory, a.Reader);
        using var administratorOfB = await PanelClientAsync(factory, b.Administrator);
        using var withoutOrganization = await PanelClientAsync(factory, outsider);
        using var fromTheConsole = await PanelClientAsync(factory, a.Administrator, DomainConstants.SystemCodes.AuthCenter);
        var routes = Routes();
        var ofOneOrganization = routes.Where(route => route.HasOrganization).ToList();
        var notFound = new Dictionary<OrganizationRoute, string>();
        var before = await DescribeAsync(a);

        foreach (var route in routes)
        {
            Assert.True((await SendAsync(anonymous, route, a)).StatusCode == HttpStatusCode.Unauthorized, $"{route} answers without a session.");
            await AssertRefusedAsync(route, "a session of another application", await SendAsync(fromTheConsole, route, a), HttpStatusCode.Forbidden, "ORGANIZATION_SIGN_IN_REQUIRED");
        }
        foreach (var route in ofOneOrganization)
        {
            // Someone else's and nonexistent look exactly the same.
            notFound[route] = await AssertRefusedAsync(route, "an organization that does not exist", await SendAsync(administratorOfA, route, a with { Id = Guid.NewGuid() }), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND");
            Assert.Equal(notFound[route], await AssertRefusedAsync(route, "the administrator of another", await SendAsync(administratorOfB, route, a), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND"));
            Assert.Equal(notFound[route], await AssertRefusedAsync(route, "a person without organization", await SendAsync(withoutOrganization, route, a), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND"));
            if (!route.IsRead)
                await AssertRefusedAsync(route, "a reader", await SendAsync(readerOfA, route, a), HttpStatusCode.Forbidden, "ORGANIZATION_ROLE_REQUIRED");
        }
        Assert.Equal(before, await DescribeAsync(a));

        await SetStatusAsync(factory, a.Id, OrganizationStatus.Suspended);
        before = await DescribeAsync(a);
        foreach (var route in ofOneOrganization)
        {
            var response = await SendAsync(administratorOfA, route, a);
            if (route.IsRead)
                await AssertAdmittedAsync(route, "the administrator of a suspended organization", response);
            else
                await AssertRefusedAsync(route, "a suspended organization", response, HttpStatusCode.Conflict, "ORGANIZATION_SUSPENDED");
        }
        Assert.Equal(before, await DescribeAsync(a));

        // A closed one looks like one that does not exist.
        await SetStatusAsync(factory, a.Id, OrganizationStatus.Closed);
        before = await DescribeAsync(a);
        foreach (var route in ofOneOrganization)
            Assert.Equal(notFound[route], await AssertRefusedAsync(route, "a closed organization", await SendAsync(administratorOfA, route, a), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND"));
        Assert.Equal(before, await DescribeAsync(a));

        // The refusals above mean something only if the right person gets through. Reads: the next test.
        foreach (var route in ofOneOrganization.Where(route => !route.IsRead))
        {
            var own = a with { Id = await CreateOrganizationAsync(factory, a.Administrator) };
            await AssertAdmittedAsync(route, "its administrator", await SendAsync(administratorOfA, route, own));
        }
    }

    [Fact]
    public async Task EveryRead_ShowsNothingOfAnotherOrganization()
    {
        var (a, b) = await CreateScenarioAsync();
        using var administratorOfA = await PanelClientAsync(factory, a.Administrator);
        using var readerOfA = await PanelClientAsync(factory, a.Reader);
        using var administratorOfB = await PanelClientAsync(factory, b.Administrator);
        var seenByB = new HashSet<string>();

        foreach (var route in Routes().Where(route => route.IsRead))
        {
            AssertShowsNothingOf(b, route, "the administrator of another", await ReadAsync(administratorOfA, route, a, "its administrator"));
            if (route.Access?.Level != OrganizationAccessLevel.Administrator)
                AssertShowsNothingOf(b, route, "a reader of another", await ReadAsync(readerOfA, route, a, "its reader"));

            // Nothing was shown because it was filtered, not because there was nothing to show.
            var own = Shown(b, await ReadAsync(administratorOfB, route, b, "its administrator"));
            Assert.True(own.Count > 0, $"{route} shows its own administrator nothing recognizable: add its resource to {nameof(CreateOrganizationWithEverythingAsync)}.");
            seenByB.UnionWith(own);
        }
        Assert.Equal(b.Identifiers.Order(), seenByB.Order());
    }

    [Fact]
    public async Task EveryNestedResource_OfAnotherOrganization_IsNotFound()
    {
        var nested = Routes().Where(route => route.HasOrganization && route.OtherParameters.Count > 0).ToList();
        Assert.NotEmpty(nested);

        foreach (var route in nested)
        {
            var resource = NestedResourceOf(route);
            var (a, b) = await CreateScenarioAsync();
            using var administratorOfA = await PanelClientAsync(factory, a.Administrator);
            using var administratorOfB = await PanelClientAsync(factory, b.Administrator);
            var body = resource.BodyOf?.Invoke(a) ?? resource.Body;
            var before = await DescribeAsync(a);
            var resourceBefore = await DescribeAsync(resource, a);

            // B's administrator, with B in the route and everything else of A.
            if (resource.ProofPurpose is not null)
                await administratorOfB.AddReauthenticationProofAsync(b.Administrator.Password, resource.ProofPurpose);
            var foreign = await SendAsync(administratorOfB, route, a with { Id = b.Id }, body);

            Assert.True(foreign.StatusCode == HttpStatusCode.NotFound, $"{route} reaches a resource of another organization: {(int)foreign.StatusCode} {await foreign.Content.ReadAsStringAsync()}");
            // It looked for the resource: B's administrator is let into B.
            var code = await ErrorCodeAsync(foreign);
            Assert.True(code is not null and not "ORGANIZATION_NOT_FOUND", $"{route}: the resource was never looked for ({code ?? "no code"}).");
            Assert.Equal(before, await DescribeAsync(a));

            // The very same request is good for whoever owns the resource, and changes what is described.
            if (resource.ProofPurpose is not null)
                await administratorOfA.AddReauthenticationProofAsync(a.Administrator.Password, resource.ProofPurpose);
            var owned = await SendAsync(administratorOfA, route, a, body);
            Assert.True(owned.IsSuccessStatusCode, $"{route}: the request in {nameof(NestedResources)} is not valid: {(int)owned.StatusCode} {await owned.Content.ReadAsStringAsync()}");
            if (!route.IsRead)
                Assert.True(resourceBefore != await DescribeAsync(resource, a), $"{route}: the description in {nameof(NestedResources)} does not show what the request changes.");
        }
    }

    /// <summary>What is asked for in the query, and not in the route: the people of another organization are not found with it.</summary>
    [Fact]
    public async Task SearchAndPages_ShowNobodyOfAnotherOrganization()
    {
        var (a, b) = await CreateScenarioAsync();
        using var administratorOfA = await PanelClientAsync(factory, a.Administrator);
        var people = $"/api/organizations/{a.Id}/applications/{a.Active.Id}/people";

        foreach (var text in new[] { b.Customer.Email, b.Customer.FullName, b.Administrator.Email, b.ToApplication.Email, "@example.com", "Person" })
        {
            var found = await (await administratorOfA.GetAsync($"{people}?search={Uri.EscapeDataString(text)}")).Content.ReadAsStringAsync();
            Assert.Empty(Shown(b, found));
            // Those that anybody has find one's own.
            Assert.Equal(text is "@example.com" or "Person", found.Contains(a.Customer.Email, StringComparison.OrdinalIgnoreCase));
        }
        foreach (var page in new[] { 1, 2 })
            Assert.Empty(Shown(b, await (await administratorOfA.GetAsync($"{people}?page={page}")).Content.ReadAsStringAsync()));

        // Nor by who they are, wherever they are looked for: in one's application, in theirs or in one of the platform.
        var platform = await InDatabaseAsync(factory, db => db.ApplicationSystems.Where(application => application.OrganizationId == null).Select(application => application.Id).FirstAsync());
        foreach (var (application, person, code) in new[]
        {
            (a.Active.Id, b.Customer.Id, "PERSON_NOT_FOUND"), (a.Inactive.Id, a.Customer.Id, "PERSON_NOT_FOUND"), (b.Active.Id, b.Customer.Id, "APPLICATION_NOT_FOUND"),
            (platform, a.Administrator.Id, "APPLICATION_NOT_FOUND"), (platform, a.Customer.Id, "APPLICATION_NOT_FOUND")
        })
        {
            var hidden = await administratorOfA.GetAsync($"/api/organizations/{a.Id}/applications/{application}/people/{person}");
            Assert.Equal((HttpStatusCode.NotFound, code), (hidden.StatusCode, await ErrorCodeAsync(hidden)));
        }

        // Nor is one's person given a role of theirs.
        var refused = await administratorOfA.PutAsJsonAsync($"{people}/{a.Customer.Id}/roles", new { roleIds = new[] { b.FreeRole.Id }, expectedRoleIds = new[] { a.HeldRole.Id } });
        Assert.Equal((HttpStatusCode.NotFound, "ROLE_NOT_FOUND"), (refused.StatusCode, await ErrorCodeAsync(refused)));
    }

    /// <summary>What goes on in another organization is not reached by naming its application, nor by going on from its events.</summary>
    [Fact]
    public async Task ActivityFilterAndPages_ShowNothingOfAnotherOrganization()
    {
        var (a, b) = await CreateScenarioAsync();
        using var administratorOfA = await PanelClientAsync(factory, a.Administrator);
        using var administratorOfB = await PanelClientAsync(factory, b.Administrator);
        var (activityOfA, activityOfB) = ($"/api/organizations/{a.Id}/activity", $"/api/organizations/{b.Id}/activity");
        // Two pages of B, with events before and after its cursor.
        await InDatabaseAsync(factory, async db =>
        {
            for (var minute = 0; minute < 60; minute++)
                db.AddAudit("ORGANIZATION_ROLE_CREATED", b.Id, b.Administrator.Id, "ApplicationRole", Guid.NewGuid(), new { role = b.FreeRole.Name }, DateTime.UtcNow.AddMinutes(minute - 30));
            return await db.SaveChangesAsync();
        });
        var before = (await DataAsync(await administratorOfB.GetAsync(activityOfB))).GetProperty("before").GetString()!;

        foreach (var application in new[] { b.Active, b.Inactive })
        {
            var foreign = await administratorOfA.GetAsync($"{activityOfA}?applicationId={application.Id}");
            Assert.Equal((HttpStatusCode.NotFound, "APPLICATION_NOT_FOUND"), (foreign.StatusCode, await ErrorCodeAsync(foreign)));
            foreign = await administratorOfA.GetAsync($"{activityOfA}?applicationId={application.Id}&before={before}");
            Assert.Equal((HttpStatusCode.NotFound, "APPLICATION_NOT_FOUND"), (foreign.StatusCode, await ErrorCodeAsync(foreign)));
            Assert.NotEmpty((await DataAsync(await administratorOfB.GetAsync($"{activityOfB}?applicationId={application.Id}"))).GetProperty("events").EnumerateArray());
        }

        // It is a date: from there on, what A sees is its own.
        var continued = await administratorOfA.GetAsync($"{activityOfA}?before={before}");
        Assert.Empty(Shown(b, await continued.Content.ReadAsStringAsync()));
        Assert.NotEmpty((await DataAsync(await administratorOfB.GetAsync($"{activityOfB}?before={before}"))).GetProperty("events").EnumerateArray());
        var ofTheirs = await administratorOfA.GetAsync($"{activityOfA}?applicationId={a.Active.Id}&before={before}");
        Assert.Empty(Shown(b, await ofTheirs.Content.ReadAsStringAsync()));
    }

    // --- Routes --------------------------------------------------------------------------------

    private sealed record OrganizationRoute(string Method, string Pattern, IReadOnlyList<string> Parameters, OrganizationAccessAttribute? Access)
    {
        public bool IsRead => HttpMethods.IsGet(Method);
        public bool HasOrganization => Parameters.Contains(OrganizationAccessAttribute.RouteParameter, StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> OtherParameters => Parameters.Where(name => !string.Equals(name, OrganizationAccessAttribute.RouteParameter, StringComparison.OrdinalIgnoreCase)).ToList();
        public override string ToString() => $"{Method} {Pattern}";
    }

    private List<OrganizationRoute> Routes()
    {
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(IsOrganizationRoute)
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [HttpMethods.Get, HttpMethods.Post]).Select(method => new OrganizationRoute(
                method,
                endpoint.RoutePattern.RawText!.TrimStart('/'),
                endpoint.RoutePattern.Parameters.Select(parameter => parameter.Name).ToList(),
                endpoint.Metadata.GetMetadata<OrganizationAccessAttribute>())))
            .ToList();
        Assert.Contains(routes, route => route.HasOrganization);
        return routes;
    }

    private static NestedResource NestedResourceOf(OrganizationRoute route)
    {
        Assert.True(NestedResources.TryGetValue(route.ToString(), out var resource), $"{route} is not in {nameof(NestedResources)}: add how to ask for its resource.");
        return resource!;
    }

    /// <summary>Asks for the organization, and for the resource of it that the route names.</summary>
    private static Task<HttpResponseMessage> SendAsync(HttpClient client, OrganizationRoute route, TestOrganization organization, object? body = null, Dictionary<string, string>? routeValues = null)
    {
        var values = routeValues ?? (route.OtherParameters.Count == 0 ? [] : NestedResourceOf(route).RouteValues(organization));
        Assert.Equal(route.OtherParameters.Order(), values.Keys.Order());
        values[OrganizationAccessAttribute.RouteParameter] = organization.Id.ToString();
        var path = RouteParameter().Replace(route.Pattern, match => values[match.Groups[1].Value]);
        return client.SendAsync(new HttpRequestMessage(new HttpMethod(route.Method), "/" + path) { Content = body is null ? null : JsonContent.Create(body) });
    }

    private static async Task<string> ReadAsync(HttpClient client, OrganizationRoute route, TestOrganization organization, string who)
    {
        var response = await SendAsync(client, route, organization);
        await AssertAdmittedAsync(route, who, response);
        var body = await response.Content.ReadAsStringAsync();
        if (route.OtherParameters.Count == 0 || NestedResourceOf(route).AlsoRead is not { } other)
            return body;
        response = await SendAsync(client, route, organization, routeValues: other(organization));
        await AssertAdmittedAsync(route, who, response);
        return body + await response.Content.ReadAsStringAsync();
    }

    [GeneratedRegex(@"\{\**(\w+)[^}]*\}")]
    private static partial Regex RouteParameter();

    // --- Expectations --------------------------------------------------------------------------

    /// <summary>Checks the refusal and returns its body without the trace of the request, to compare it with others.</summary>
    private static async Task<string> AssertRefusedAsync(OrganizationRoute route, string who, HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status && await ErrorCodeAsync(response) == code, $"{route}, {who}: expected {(int)status} {code}, got {(int)response.StatusCode} {body}");
        var comparable = JsonNode.Parse(body)!.AsObject();
        comparable.Remove("traceId");
        return comparable.ToJsonString();
    }

    /// <summary>A read has to succeed. The rest is sent without body or proof, so it may be refused for that, with a reason.</summary>
    private static async Task AssertAdmittedAsync(OrganizationRoute route, string who, HttpResponseMessage response)
    {
        var code = await ErrorCodeAsync(response);
        var admitted = route.IsRead
            ? response.IsSuccessStatusCode
            : (int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.Unauthorized && !AccessCodes.Contains(code)
                && (response.StatusCode != HttpStatusCode.NotFound || code is not null);
        Assert.True(admitted, $"{route}, {who}: not let in, {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private static void AssertShowsNothingOf(TestOrganization other, OrganizationRoute route, string who, string body)
    {
        var shown = Shown(other, body);
        Assert.True(shown.Count == 0, $"{route} shows {who} organization: {string.Join(", ", shown)}");
    }

    // The identifiers are letters, digits and characters that JSON never escapes, so the text is enough.
    private static List<string> Shown(TestOrganization organization, string body) =>
        organization.Identifiers.Where(identifier => body.Contains(identifier, StringComparison.OrdinalIgnoreCase)).ToList();

    // --- Data ----------------------------------------------------------------------------------

    private sealed record TestApplication(Guid Id, string Name, string ClientId, string RedirectUri);

    private sealed record TestDomain(Guid Id, string Name, string RecordValue);

    private sealed record TestInvitation(Guid Id, string Email);

    private sealed record TestRole(Guid Id, string Name);

    private sealed record TestSignOn(string Issuer, string ClientId);

    /// <param name="Customer">Is in <paramref name="Active"/>, with <paramref name="HeldRole"/>.</param>
    private sealed record TestOrganization(
        Guid Id, string Name, OrganizationPerson Administrator, OrganizationPerson Reader, TestApplication Active, TestApplication Inactive, TestDomain Domain, TestDomain Proven,
        TestInvitation ToTeam, TestInvitation ToApplication, OrganizationPerson Customer, TestRole HeldRole, TestRole FreeRole, TestSignOn SignOn)
    {
        /// <summary>
        /// What identifies it and everything in it, wherever it is shown. Its own administrator sees
        /// all of it through the reads; nobody else sees any. All unique, and plain ASCII.
        /// </summary>
        public IReadOnlyList<string> Identifiers =>
        [
            Id.ToString(), Name,
            Administrator.Id.ToString(), Administrator.FullName, Administrator.Email,
            Reader.Id.ToString(), Reader.FullName, Reader.Email,
            Active.Id.ToString(), Active.Name, Active.ClientId, Active.RedirectUri,
            Inactive.Id.ToString(), Inactive.Name, Inactive.ClientId, Inactive.RedirectUri,
            Domain.Id.ToString(), Domain.Name, Domain.RecordValue,
            Proven.Id.ToString(), Proven.Name, Proven.RecordValue,
            ToTeam.Id.ToString(), ToTeam.Email,
            ToApplication.Id.ToString(), ToApplication.Email,
            Customer.Id.ToString(), Customer.FullName, Customer.Email,
            HeldRole.Id.ToString(), HeldRole.Name, FreeRole.Id.ToString(), FreeRole.Name,
            SignOn.Issuer, SignOn.ClientId
        ];
    }

    /// <summary>
    /// An organization with one of each thing an organization has. Whoever adds a kind of resource
    /// creates one here and adds what identifies it to
    /// <see cref="TestOrganization.Identifiers"/>: that is how the reads are checked for leaks.
    /// </summary>
    private async Task<TestOrganization> CreateOrganizationWithEverythingAsync()
    {
        var administrator = await CreatePersonAsync(factory);
        var reader = await CreatePersonAsync(factory);
        var id = await CreateOrganizationAsync(factory, administrator, (reader, OrganizationMemberRole.Reader));
        var name = await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == id).Select(item => item.Name).SingleAsync());
        using var panel = await PanelClientAsync(factory, administrator);
        var active = await RegisterAsync();
        var inactive = await RegisterAsync();
        await panel.AddReauthenticationProofAsync(administrator.Password, DeactivatePurpose);
        await DataAsync(await panel.PostAsync($"/api/organizations/{id}/applications/{inactive.Id}/deactivate", null));
        var domain = await AddDomainAsync($"{Guid.NewGuid():N}.example");
        // Where the active application is, which could go to production.
        var proven = await AddDomainAsync(new Uri(active.RedirectUri).Host);
        await DataAsync(await panel.PostAsync($"/api/organizations/{id}/domains/{proven.Id}/check", null));
        var toApplication = await InviteAsync($"applications/{active.Id}/invitations", new { email = $"{Guid.NewGuid():N}@example.com" });
        await panel.AddReauthenticationProofAsync(administrator.Password, MemberChangePurpose);
        var toTeam = await InviteAsync("invitations", new { email = $"{Guid.NewGuid():N}@example.com", role = "Reader" });
        var customer = await CreatePersonAsync(factory);
        await GiveAccessAsync(customer, new ExternalApp(active.Id, string.Empty, active.ClientId, null, factory));
        var (held, free) = (await AddRoleAsync(), await AddRoleAsync());
        await DataAsync(await panel.PutAsJsonAsync($"/api/organizations/{id}/applications/{active.Id}/people/{customer.Id}/roles", new { roleIds = new[] { held.Id }, expectedRoleIds = Array.Empty<Guid>() }));
        var signOn = new TestSignOn($"https://{Guid.NewGuid():N}.example", $"{Guid.NewGuid():N}");
        await panel.AddReauthenticationProofAsync(administrator.Password, "organization.sign-on.change");
        await DataAsync(await panel.PutAsJsonAsync($"/api/organizations/{id}/sign-on/connection", new { protocol = "Oidc", issuer = signOn.Issuer, clientId = signOn.ClientId, clientSecret = $"{Guid.NewGuid():N}" }));
        return new TestOrganization(id, name, administrator, reader, active, inactive, domain, proven, toTeam, toApplication, customer, held, free, signOn);

        async Task<TestRole> AddRoleAsync()
        {
            var added = await DataAsync(await panel.PostAsJsonAsync($"/api/organizations/{id}/applications/{active.Id}/roles", new { name = $"Role {Guid.NewGuid():N}" }));
            return new(added.GetProperty("id").GetGuid(), added.GetProperty("name").GetString()!);
        }

        async Task<TestInvitation> InviteAsync(string route, object request)
        {
            var invited = await DataAsync(await panel.PostAsJsonAsync($"/api/organizations/{id}/{route}", request));
            return new(invited.GetProperty("id").GetGuid(), invited.GetProperty("email").GetString()!);
        }

        async Task<TestDomain> AddDomainAsync(string name)
        {
            var added = await DataAsync(await panel.PostAsJsonAsync($"/api/organizations/{id}/domains", new { name }));
            return new(added.GetProperty("id").GetGuid(), added.GetProperty("name").GetString()!, added.GetProperty("recordValue").GetString()!);
        }

        async Task<TestApplication> RegisterAsync()
        {
            var (application, _) = await RegisterApplicationAsync(panel, id, url: $"https://{Guid.NewGuid():N}.example.test");
            return new(application.GetProperty("id").GetGuid(), application.GetProperty("name").GetString()!, application.GetProperty("clientId").GetString()!,
                application.GetProperty("redirectUris")[0].GetString()!);
        }
    }

    /// <summary>Two organizations with nobody in common.</summary>
    private async Task<(TestOrganization A, TestOrganization B)> CreateScenarioAsync() =>
        (await CreateOrganizationWithEverythingAsync(), await CreateOrganizationWithEverythingAsync());

    /// <summary>The organization as it is stored, with its members and every resource of <see cref="NestedResources"/>.</summary>
    private Task<string> DescribeAsync(TestOrganization organization) => InDatabaseAsync(factory, async db =>
    {
        var resources = new List<object?>();
        foreach (var resource in NestedResources.Values)
            resources.Add(await resource.Describe(db, organization));
        return JsonSerializer.Serialize(new
        {
            Organization = await db.Organizations.AsNoTracking().Where(item => item.Id == organization.Id)
                .Select(item => new { item.Name, item.Status, item.StatusReason, item.Version }).SingleAsync(),
            Members = await db.OrganizationMembers.AsNoTracking().Where(item => item.OrganizationId == organization.Id).OrderBy(item => item.Id)
                .Select(item => new { item.Id, item.UserId, item.Role, item.Version }).ToListAsync(),
            SignOn = await db.OrganizationSignOns.AsNoTracking().Where(item => item.OrganizationId == organization.Id).Select(item => new { item.IsActive, item.Version }).ToListAsync(),
            Connections = await db.OrganizationSignOnConnections.AsNoTracking().Where(item => item.OrganizationId == organization.Id).OrderBy(item => item.Id).Select(item => new { item.Id, item.Issuer, item.IsLive, item.TestedAt }).ToListAsync(),
            Resources = resources
        });
    });

    private Task<string> DescribeAsync(NestedResource resource, TestOrganization organization) =>
        InDatabaseAsync(factory, async db => JsonSerializer.Serialize(await resource.Describe(db, organization)));
}
