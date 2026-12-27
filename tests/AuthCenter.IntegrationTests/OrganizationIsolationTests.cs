using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AuthCenter.Api.Authorization;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// No organization reaches another. The routes come from the running application, so a new one is
/// tried here without being listed; only a route that names something inside an organization has to
/// say, in <see cref="NestedResources"/>, how to ask for it, and it fails until it does.
/// </summary>
public sealed partial class OrganizationIsolationTests(AuthCenterWebApplicationFactory factory) : IClassFixture<AuthCenterWebApplicationFactory>
{
    /// <summary>A valid request for a resource of organization A: its other route values, its body and the proof it needs.</summary>
    private sealed record NestedResource(Func<Scenario, Dictionary<string, string>> RouteValues, object? Body, string? ProofPurpose);

    private static readonly Dictionary<string, NestedResource> NestedResources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PUT api/organizations/{organizationId:guid}/members/{userId:guid}"] =
            new(scenario => new() { ["userId"] = scenario.Reader.Id.ToString() }, new { role = "Administrator" }, "organization.member.change"),
        ["DELETE api/organizations/{organizationId:guid}/members/{userId:guid}"] =
            new(scenario => new() { ["userId"] = scenario.Reader.Id.ToString() }, null, "organization.member.change")
    };

    /// <summary>What the access attribute answers; none of them may reach someone who is allowed in.</summary>
    private static readonly string[] AccessCodes =
        ["ORGANIZATION_SIGN_IN_REQUIRED", "ORGANIZATION_NOT_FOUND", "ORGANIZATION_ROLE_REQUIRED", "ORGANIZATION_SUSPENDED"];

    public static bool IsOrganizationRoute(RouteEndpoint e) => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/organizations", StringComparison.OrdinalIgnoreCase);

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
        var scenario = await CreateScenarioAsync();
        var suspended = await CreateOrganizationAsync(factory, scenario.AdministratorOfA, (scenario.Reader, OrganizationMemberRole.Reader));
        await SetStatusAsync(factory, suspended, OrganizationStatus.Suspended);
        var closed = await CreateOrganizationAsync(factory, scenario.AdministratorOfA);
        await SetStatusAsync(factory, closed, OrganizationStatus.Closed);
        var outsider = await CreatePersonAsync(factory);

        using var anonymous = factory.CreateClient();
        using var administratorOfA = await PanelClientAsync(factory, scenario.AdministratorOfA);
        using var readerOfA = await PanelClientAsync(factory, scenario.Reader);
        using var administratorOfB = await PanelClientAsync(factory, scenario.AdministratorOfB);
        using var withoutOrganization = await PanelClientAsync(factory, outsider);
        using var fromTheConsole = await PanelClientAsync(factory, scenario.AdministratorOfA, DomainConstants.SystemCodes.AuthCenter);
        var before = await DescribeAsync(scenario.A);

        foreach (var route in Routes())
        {
            Assert.True((await SendAsync(anonymous, route, scenario.A)).StatusCode == HttpStatusCode.Unauthorized, $"{route} answers without a session.");
            await AssertRefusedAsync(route, "a session of another application", await SendAsync(fromTheConsole, route, scenario.A), HttpStatusCode.Forbidden, "ORGANIZATION_SIGN_IN_REQUIRED");
            if (!route.HasOrganization)
                continue;

            // Someone else's, closed and nonexistent look exactly the same.
            var notFound = await AssertRefusedAsync(route, "an organization that does not exist", await SendAsync(administratorOfA, route, Guid.NewGuid()), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND");
            Assert.Equal(notFound, await AssertRefusedAsync(route, "the administrator of another", await SendAsync(administratorOfB, route, scenario.A), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND"));
            Assert.Equal(notFound, await AssertRefusedAsync(route, "a person without organization", await SendAsync(withoutOrganization, route, scenario.A), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND"));
            Assert.Equal(notFound, await AssertRefusedAsync(route, "a closed organization", await SendAsync(administratorOfA, route, closed), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND"));

            if (route.IsRead)
            {
                await AssertAdmittedAsync(route, "the administrator of a suspended organization", await SendAsync(administratorOfA, route, suspended));
                if (route.Access?.Level == OrganizationAccessLevel.Member)
                    await AssertAdmittedAsync(route, "a reader", await SendAsync(readerOfA, route, scenario.A));
            }
            else
            {
                await AssertRefusedAsync(route, "a reader", await SendAsync(readerOfA, route, scenario.A), HttpStatusCode.Forbidden, "ORGANIZATION_ROLE_REQUIRED");
                await AssertRefusedAsync(route, "a suspended organization", await SendAsync(administratorOfA, route, suspended), HttpStatusCode.Conflict, "ORGANIZATION_SUSPENDED");
            }
        }
        Assert.Equal(before, await DescribeAsync(scenario.A));

        // The refusals above mean something only if the right person gets through.
        foreach (var route in Routes().Where(route => route.HasOrganization))
        {
            var own = await CreateOrganizationAsync(factory, scenario.AdministratorOfA);
            await AssertAdmittedAsync(route, "its administrator", await SendAsync(administratorOfA, route, own));
        }
    }

    [Fact]
    public async Task EveryNestedResource_OfAnotherOrganization_IsNotFound()
    {
        var nested = Routes().Where(route => route.HasOrganization && route.OtherParameters.Count > 0).ToList();
        Assert.NotEmpty(nested);

        foreach (var route in nested)
        {
            Assert.True(NestedResources.TryGetValue(route.ToString(), out var resource), $"{route} is not in {nameof(NestedResources)}: add how to ask for its resource.");
            var scenario = await CreateScenarioAsync();
            var values = resource!.RouteValues(scenario);
            Assert.Equal(route.OtherParameters.Order(), values.Keys.Order());
            using var administratorOfA = await PanelClientAsync(factory, scenario.AdministratorOfA);
            using var administratorOfB = await PanelClientAsync(factory, scenario.AdministratorOfB);
            var before = await DescribeAsync(scenario.A);

            if (resource.ProofPurpose is not null)
                await administratorOfB.AddReauthenticationProofAsync(scenario.AdministratorOfB.Password, resource.ProofPurpose);
            var foreign = await SendAsync(administratorOfB, route, scenario.B, values, resource.Body);

            Assert.True(foreign.StatusCode == HttpStatusCode.NotFound, $"{route} reaches a resource of another organization: {(int)foreign.StatusCode} {await foreign.Content.ReadAsStringAsync()}");
            // It looked for the resource: B's administrator is let into B.
            Assert.NotEqual("ORGANIZATION_NOT_FOUND", await ErrorCodeAsync(foreign));
            Assert.Equal(before, await DescribeAsync(scenario.A));

            // The very same request is good for whoever owns the resource.
            if (resource.ProofPurpose is not null)
                await administratorOfA.AddReauthenticationProofAsync(scenario.AdministratorOfA.Password, resource.ProofPurpose);
            var owned = await SendAsync(administratorOfA, route, scenario.A, values, resource.Body);
            Assert.True(owned.IsSuccessStatusCode, $"{route}: the request in {nameof(NestedResources)} is not valid: {(int)owned.StatusCode} {await owned.Content.ReadAsStringAsync()}");
        }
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

    /// <summary>Sends the request; route values that are not given name something that does not exist.</summary>
    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client, OrganizationRoute route, Guid organizationId, IReadOnlyDictionary<string, string>? values = null, object? body = null)
    {
        var path = RouteParameter().Replace(route.Pattern, match =>
            string.Equals(match.Groups[1].Value, OrganizationAccessAttribute.RouteParameter, StringComparison.OrdinalIgnoreCase)
                ? organizationId.ToString()
                : values?.GetValueOrDefault(match.Groups[1].Value) ?? Guid.NewGuid().ToString());
        return client.SendAsync(new HttpRequestMessage(new HttpMethod(route.Method), "/" + path) { Content = body is null ? null : JsonContent.Create(body) });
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

    private static async Task AssertAdmittedAsync(OrganizationRoute route, string who, HttpResponseMessage response)
    {
        var code = await ErrorCodeAsync(response);
        Assert.True(response.StatusCode != HttpStatusCode.Unauthorized && !AccessCodes.Contains(code), $"{route}, {who}: refused with {(int)response.StatusCode} {code}");
    }

    // --- Data ----------------------------------------------------------------------------------

    /// <summary>Two organizations with nobody in common. The reader belongs to A.</summary>
    private sealed record Scenario(Guid A, Guid B, OrganizationPerson AdministratorOfA, OrganizationPerson Reader, OrganizationPerson AdministratorOfB);

    private async Task<Scenario> CreateScenarioAsync()
    {
        var administratorOfA = await CreatePersonAsync(factory);
        var reader = await CreatePersonAsync(factory);
        var administratorOfB = await CreatePersonAsync(factory);
        return new Scenario(
            await CreateOrganizationAsync(factory, administratorOfA, (reader, OrganizationMemberRole.Reader)),
            await CreateOrganizationAsync(factory, administratorOfB),
            administratorOfA, reader, administratorOfB);
    }

    /// <summary>The organization as it is stored, with its members.</summary>
    private Task<string> DescribeAsync(Guid organizationId) => InDatabaseAsync(factory, async db => JsonSerializer.Serialize(new
    {
        Organization = await db.Organizations.AsNoTracking().Where(item => item.Id == organizationId)
            .Select(item => new { item.Name, item.Status, item.StatusReason, item.Version }).SingleAsync(),
        Members = await db.OrganizationMembers.AsNoTracking().Where(item => item.OrganizationId == organizationId).OrderBy(item => item.Id)
            .Select(item => new { item.Id, item.UserId, item.Role, item.Version }).ToListAsync()
    }));
}
