using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Common.Exceptions;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// The applications of an organization are read-only for the administration console and SCIM. The
/// administrative writes come from the running application: a new one fails here until it is in
/// <see cref="ApplicationWrites"/>, with a valid request, or in <see cref="OtherWrites"/>, with the
/// reason why it does not touch an application or is entitled to.
/// </summary>
public sealed class ExternalApplicationGuardTests(AuthCenterWebApplicationFactory factory) : IClassFixture<AuthCenterWebApplicationFactory>
{
    private const string ErrorCode = "EXTERNAL_APPLICATION_READ_ONLY";
    /// <summary>A public address, so that validating it needs no name resolution. The tests never call it.</summary>
    public const string HookUrl = "https://1.1.1.1/hooks";

    /// <summary>A request that is valid for the application of the scenario.</summary>
    private sealed record WriteRequest(
        Func<ExternalApplicationScenario, string> Path,
        Func<ExternalApplicationScenario, object>? Body = null,
        string? ProofPurpose = null,
        Action<ExternalApplicationScenario>? Arrange = null);

    private static readonly Dictionary<string, WriteRequest[]> ApplicationWrites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PUT api/applications/{id:guid}"] = [new(s => $"api/applications/{s.Application.Id}", _ => new { name = "Renamed", registrationMode = "Open", allowPasswordLogin = true })],
        ["PUT api/applications/{id:guid}/branding"] = [new(s => $"api/applications/{s.Application.Id}/branding", _ => new { displayName = "Other", primaryColor = "#112233", backgroundColor = "#FFFFFF" })],
        ["PATCH api/applications/{id:guid}/activate"] = [new(s => $"api/applications/{s.Application.Id}/activate", Arrange: s => s.Application.IsActive = false)],
        ["PATCH api/applications/{id:guid}/deactivate"] =
        [
            new(s => $"api/applications/{s.Application.Id}/deactivate"),
            new(s => $"api/applications/{s.Application.Id}/deactivate", Arrange: s => s.Application.IsActive = false)
        ],

        ["POST api/roles"] = [new(_ => "api/roles", s => new { name = $"New {Guid.NewGuid():N}", applicationSystemId = s.Application.Id })],
        ["PUT api/roles/{id:guid}"] = [new(s => $"api/roles/{s.FreeRole.Id}", _ => new { name = "Renamed" })],
        ["POST api/roles/{roleId:guid}/permissions/{permissionId:guid}"] = [new(s => $"api/roles/{s.AssignedRole.Id}/permissions/{s.FreePermission.Id}")],
        ["DELETE api/roles/{roleId:guid}/permissions/{permissionId:guid}"] = [new(s => $"api/roles/{s.AssignedRole.Id}/permissions/{s.GrantedPermission.Id}")],
        ["PUT api/roles/{roleId:guid}/permissions"] =
        [
            new(s => $"api/roles/{s.AssignedRole.Id}/permissions", s => new { permissionIds = new[] { s.FreePermission.Id } }),
            // Nothing to save, but it would be audited as a change.
            new(s => $"api/roles/{s.AssignedRole.Id}/permissions", s => new { permissionIds = new[] { s.GrantedPermission.Id } })
        ],
        ["PATCH api/roles/{id:guid}/activate"] =
        [
            new(s => $"api/roles/{s.InactiveRole.Id}/activate"),
            new(s => $"api/roles/{s.AssignedRole.Id}/activate")
        ],
        ["PATCH api/roles/{id:guid}/deactivate"] =
        [
            new(s => $"api/roles/{s.AssignedRole.Id}/deactivate"),
            // Nothing to save, but it would end the sessions of whoever holds it.
            new(s => $"api/roles/{s.InactiveRole.Id}/deactivate")
        ],
        ["POST api/permissions"] = [new(_ => "api/permissions", s => new { applicationSystemId = s.Application.Id, code = $"NEW_{Guid.NewGuid():N}".ToUpperInvariant(), name = "New" })],
        ["PUT api/permissions/{id:guid}"] = [new(s => $"api/permissions/{s.FreePermission.Id}", _ => new { name = "Renamed" })],
        ["PATCH api/permissions/{id:guid}/activate"] =
        [
            new(s => $"api/permissions/{s.InactivePermission.Id}/activate"),
            new(s => $"api/permissions/{s.GrantedPermission.Id}/activate")
        ],
        ["PATCH api/permissions/{id:guid}/deactivate"] =
        [
            new(s => $"api/permissions/{s.GrantedPermission.Id}/deactivate"),
            new(s => $"api/permissions/{s.InactivePermission.Id}/deactivate")
        ],

        ["POST api/users"] =
        [
            new(_ => "api/users", s => new { fullName = "New", email = NewEmail(), applicationSystemId = s.Application.Id, grantApplicationAccess = true, roleIds = new[] { s.FreeRole.Id } }),
            new(_ => "api/users", s => new { fullName = "New", email = NewEmail(), applicationSystemId = s.Application.Id, grantApplicationAccess = true, applicationAccessIsActive = false })
        ],
        ["POST api/users/invitations"] = [new(_ => "api/users/invitations", s => new { fullName = "Invited", email = NewEmail(), applicationSystemId = s.Application.Id, roleIds = new[] { s.FreeRole.Id } })],
        ["PUT api/users/{id:guid}/access"] =
        [
            new(s => $"api/users/{s.Newcomer.Id}/access", s => new { applicationSystemIds = new[] { s.Application.Id }, roleIds = new[] { s.FreeRole.Id } }),
            new(s => $"api/users/{s.Holder.Id}/access", _ => new { applicationSystemIds = Array.Empty<Guid>(), roleIds = Array.Empty<Guid>() })
        ],
        ["POST api/users/{id:guid}/applications/{applicationId:guid}"] =
        [
            new(s => $"api/users/{s.Newcomer.Id}/applications/{s.Application.Id}"),
            // Nothing to save, but it would end the person's sessions in the application.
            new(s => $"api/users/{s.Holder.Id}/applications/{s.Application.Id}")
        ],
        ["PATCH api/users/{id:guid}/applications/{applicationId:guid}/approve"] = [new(s => $"api/users/{s.Waiting.Id}/applications/{s.Application.Id}/approve")],
        ["DELETE api/users/{id:guid}/applications/{applicationId:guid}"] = [new(s => $"api/users/{s.Holder.Id}/applications/{s.Application.Id}")],
        ["POST api/users/{id:guid}/roles/{roleId:guid}"] = [new(s => $"api/users/{s.Holder.Id}/roles/{s.FreeRole.Id}")],
        ["DELETE api/users/{id:guid}/roles/{roleId:guid}"] = [new(s => $"api/users/{s.Holder.Id}/roles/{s.AssignedRole.Id}")],

        ["POST api/groups/{groupId:guid}/applications/{applicationSystemId:guid}"] = [new(s => $"api/groups/{s.FreeGroup.Id}/applications/{s.Application.Id}")],
        ["DELETE api/groups/{groupId:guid}/applications/{applicationSystemId:guid}"] = [new(s => $"api/groups/{s.LinkedGroup.Id}/applications/{s.Application.Id}")],
        ["POST api/groups/{groupId:guid}/roles/{roleId:guid}"] = [new(s => $"api/groups/{s.LinkedGroup.Id}/roles/{s.FreeRole.Id}")],
        ["DELETE api/groups/{groupId:guid}/roles/{roleId:guid}"] = [new(s => $"api/groups/{s.LinkedGroup.Id}/roles/{s.AssignedRole.Id}")],
        ["PUT api/groups/{groupId:guid}/access"] =
        [
            new(s => $"api/groups/{s.FreeGroup.Id}/access", s => new { applicationSystemIds = new[] { s.Application.Id }, roleIds = Array.Empty<Guid>() }),
            new(s => $"api/groups/{s.LinkedGroup.Id}/access", _ => new { applicationSystemIds = Array.Empty<Guid>(), roleIds = Array.Empty<Guid>() })
        ],

        ["POST api/oauth/clients"] = [new(_ => "api/oauth/clients", s => new { applicationSystemId = s.Application.Id, clientId = $"new-{Guid.NewGuid():N}", displayName = "New", clientType = 0, redirectUris = new[] { "https://new.example.test/callback" }, allowedScopes = new[] { "openid" }, grantTypes = new[] { "authorization_code" }, loginUrl = "https://new.example.test/login" })],
        ["PUT api/oauth/clients/{clientId}"] = [new(s => $"api/oauth/clients/{s.Client.ClientId}", _ => new { displayName = "Renamed", redirectUris = new[] { "https://other.example.test/callback" }, allowedScopes = new[] { "openid" }, grantTypes = new[] { "authorization_code" }, loginUrl = "https://other.example.test/login" })],
        ["DELETE api/oauth/clients/{clientId}"] = [new(s => $"api/oauth/clients/{s.Client.ClientId}", ProofPurpose: "admin.oauth-client.deactivate")],
        ["POST api/oauth/clients/{clientId}/rotate-secret"] = [new(s => $"api/oauth/clients/{s.Client.ClientId}/rotate-secret", ProofPurpose: "admin.oauth-client.rotate-secret")],

        ["POST api/api-resources"] = [new(_ => "api/api-resources", s => new { applicationSystemId = s.Application.Id, identifier = $"https://api.example.test/{Guid.NewGuid():N}", displayName = "New", scopes = new[] { NewScope() } })],
        ["PUT api/api-resources/{id:guid}"] = [new(s => $"api/api-resources/{s.Api.Id}", _ => new { displayName = "Renamed", scopes = new[] { NewScope() } })],

        ["POST api/access-policies/applications/{applicationSystemId:guid}/drafts"] = [new(s => $"api/access-policies/applications/{s.Application.Id}/drafts", Arrange: s => s.Policy.Status = AccessPolicyVersionStatus.Published)],
        ["POST api/access-policies/applications/{applicationSystemId:guid}/versions/{policyVersionId:guid}/publish"] =
            [new(s => $"api/access-policies/applications/{s.Application.Id}/versions/{s.Policy.Id}/publish", ProofPurpose: "admin.access-policy.publish")],
        ["POST api/access-policies"] = [new(_ => "api/access-policies", s => new { applicationSystemId = s.Application.Id, policyVersionId = s.Policy.Id, name = "New", priority = 20 })],
        ["PUT api/access-policies/{ruleId:guid}"] = [new(s => $"api/access-policies/{s.PolicyRule.Id}", _ => new { name = "Renamed", priority = 30, action = "Deny" })],
        ["DELETE api/access-policies/{ruleId:guid}"] = [new(s => $"api/access-policies/{s.PolicyRule.Id}")],

        ["POST api/event-hooks"] = [new(_ => "api/event-hooks", s => new { applicationSystemId = s.Application.Id, name = $"new-{Guid.NewGuid():N}", url = HookUrl, eventTypes = new[] { "USER_CREATED" } })],
        ["PUT api/event-hooks/{id:guid}"] = [new(s => $"api/event-hooks/{s.Hook.Id}", s => new { name = $"renamed-{Guid.NewGuid():N}", url = HookUrl, eventTypes = new[] { "USER_CREATED" }, isActive = true, version = s.Hook.Version })],
        ["POST api/event-hooks/{id:guid}/verify"] = [new(s => $"api/event-hooks/{s.Hook.Id}/verify")],
        ["DELETE api/event-hooks/{id:guid}"] = [new(s => $"api/event-hooks/{s.Hook.Id}")],
        ["POST api/event-hooks/{id:guid}/rotate-secret"] = [new(s => $"api/event-hooks/{s.Hook.Id}/rotate-secret", ProofPurpose: "admin.event-hook.rotate-secret")],
        ["POST api/event-hooks/deliveries/{id:guid}/replay"] = [new(s => $"api/event-hooks/deliveries/{s.DeadDelivery.Id}/replay")],

        ["POST api/federation/providers"] = [new(_ => "api/federation/providers", s => ProviderBody(s.Application.Id), "admin.federation.change")],
        ["PUT api/federation/providers/{id:guid}"] = [new(s => $"api/federation/providers/{s.Provider.Id}", s => ProviderBody(s.Application.Id, s.Provider.Version), "admin.federation.change")],
        ["DELETE api/federation/providers/{id:guid}"] = [new(s => $"api/federation/providers/{s.Provider.Id}", ProofPurpose: "admin.federation.change")],
        ["POST api/federation/routing-rules"] = [new(_ => "api/federation/routing-rules", s => new { federationProviderId = s.Provider.Id, priority = 50, emailDomain = "new.example.test" }, "admin.federation.change")],
        ["PUT api/federation/routing-rules/{id:guid}"] = [new(s => $"api/federation/routing-rules/{s.FirstRoute.Id}", s => new { priority = 60, emailDomain = "other.example.test", isActive = true, version = s.FirstRoute.Version }, "admin.federation.change")],
        ["PUT api/federation/routing-rules/order"] =
            [new(_ => "api/federation/routing-rules/order", s => new { rules = new[] { new { id = s.FirstRoute.Id, priority = 2, version = s.FirstRoute.Version }, new { id = s.SecondRoute.Id, priority = 1, version = s.SecondRoute.Version } } }, "admin.federation.change")],
        ["DELETE api/federation/routing-rules/{id:guid}"] = [new(s => $"api/federation/routing-rules/{s.FirstRoute.Id}", ProofPurpose: "admin.federation.change")],

        ["POST api/saml/service-providers"] = [new(_ => "api/saml/service-providers", s => SamlBody($"https://sp.example.test/{Guid.NewGuid():N}", s.Application.Id))],
        ["PUT api/saml/service-providers/{id:guid}"] = [new(s => $"api/saml/service-providers/{s.Saml.Id}", s => SamlBody(s.Saml.EntityId))],
        ["DELETE api/saml/service-providers/{id:guid}"] = [new(s => $"api/saml/service-providers/{s.Saml.Id}")],

        ["POST api/provisioning-tokens"] = [new(_ => "api/provisioning-tokens", s => new { applicationSystemId = s.Application.Id, name = "New", scopes = new[] { "scim.users.read" }, expiresAt = DateTime.UtcNow.AddDays(1) })],
        ["POST api/provisioning-tokens/{id:guid}/rotate"] = [new(s => $"api/provisioning-tokens/{s.Provisioning.Id}/rotate?expiresAt={DateTime.UtcNow.AddDays(2):O}", ProofPurpose: "admin.provisioning-token.rotate")],
        ["DELETE api/provisioning-tokens/{id:guid}"] = [new(s => $"api/provisioning-tokens/{s.Provisioning.Id}", ProofPurpose: "admin.provisioning-token.revoke")],

        ["POST api/lifecycle/profile-mappings"] = [new(_ => "api/lifecycle/profile-mappings", s => new { applicationSystemId = s.Application.Id, sourcePath = "nickName", targetAttributeDefinitionId = s.Attribute.Id })],
        ["PUT api/lifecycle/profile-mappings/{id:guid}"] = [new(s => $"api/lifecycle/profile-mappings/{s.Mapping.Id}", s => new { sourcePath = "nickName", targetAttributeDefinitionId = s.Attribute.Id, isActive = true, version = s.Mapping.Version })],
        ["DELETE api/lifecycle/profile-mappings/{id:guid}"] = [new(s => $"api/lifecycle/profile-mappings/{s.Mapping.Id}")],

        ["PUT api/governance/applications/{id:guid}"] = [new(s => $"api/governance/applications/{s.Application.Id}", s => new { accessRequestsEnabled = false, ownerUserIds = new[] { s.Member.Id } })],
        ["POST api/governance/access-requests/{id:guid}/approve"] = [new(s => $"api/governance/access-requests/{s.Request.Id}/approve", _ => new { })],
        ["POST api/governance/access-requests/{id:guid}/reject"] = [new(s => $"api/governance/access-requests/{s.Request.Id}/reject", _ => new { comment = "No" })],
        ["POST api/governance/access-reviews"] = [new(_ => "api/governance/access-reviews", s => new { name = "New", applicationSystemId = s.Application.Id, dueAt = DateTime.UtcNow.AddDays(7) }, Arrange: s => s.Review.Status = AccessReviewStatus.Cancelled)],
        ["POST api/governance/access-reviews/{id:guid}/cancel"] = [new(s => $"api/governance/access-reviews/{s.Review.Id}/cancel")],
        ["POST api/governance/access-reviews/{id:guid}/items/{itemId:guid}/decision"] =
        [
            new(s => $"api/governance/access-reviews/{s.Review.Id}/items/{s.ReviewItem.Id}/decision", _ => new { decision = "Revoke" }),
            new(s => $"api/governance/access-reviews/{s.Review.Id}/items/{s.ReviewItem.Id}/decision", _ => new { decision = "Keep" })
        ],
        ["POST api/governance/sod-rules"] = [new(_ => "api/governance/sod-rules", s => new { name = $"New {Guid.NewGuid():N}", firstRoleId = s.AssignedRole.Id, secondRoleId = s.FreeRole.Id })],
        ["PUT api/governance/sod-rules/{id:guid}"] = [new(s => $"api/governance/sod-rules/{s.Duties.Id}", s => new { name = s.Duties.Name, firstRoleId = s.FreeRole.Id, secondRoleId = s.ThirdRole.Id, isActive = false })],
        ["DELETE api/governance/sod-rules/{id:guid}"] = [new(s => $"api/governance/sod-rules/{s.Duties.Id}")]
    };

    /// <summary>The administrative writes that do not touch an application, or are entitled to, and why.</summary>
    private static readonly Dictionary<string, string> OtherWrites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["POST api/applications"] = "Creates an internal application: the request cannot name an organization.",
        ["POST api/groups"] = "Creates a group without applications.",
        ["PUT api/groups/{groupId:guid}"] = "Changes the name and description of the group.",
        ["PATCH api/groups/{groupId:guid}/activate"] = "Changes the group, not what it is linked to.",
        ["PATCH api/groups/{groupId:guid}/deactivate"] = "Changes the group, not what it is linked to.",
        ["POST api/groups/{groupId:guid}/members/{userId:guid}"] = "Changes who is in the group, not what it is linked to.",
        ["DELETE api/groups/{groupId:guid}/members/{userId:guid}"] = "Changes who is in the group, not what it is linked to.",
        ["POST api/lifecycle/group-rules"] = "Decides who is in a group from their profile.",
        ["PUT api/lifecycle/group-rules/{id:guid}"] = "Decides who is in a group from their profile.",
        ["DELETE api/lifecycle/group-rules/{id:guid}"] = "Decides who is in a group from their profile.",
        ["POST api/profile-schema"] = "Defines an attribute of people for the whole directory.",
        ["PUT api/profile-schema/{definitionId:guid}"] = "Defines an attribute of people for the whole directory.",
        ["DELETE api/profile-schema/{definitionId:guid}"] = "Turns off an attribute of people; the mappings to it are not changed.",
        ["PUT api/users/{userId:guid}/profile"] = "Changes the person's profile.",
        ["PUT api/users/{id:guid}"] = "Changes the person's name and picture.",
        ["PATCH api/users/{id:guid}/activate"] = "Changes the person's account; their accesses stay as they are.",
        ["PATCH api/users/{id:guid}/deactivate"] = "Changes the person's account, which AuthCenter's administrator decides wherever the person has access.",
        ["POST api/users/{id:guid}/force-password-change"] = "Changes the person's credentials.",
        ["DELETE api/users/{id:guid}/mfa"] = "Changes the person's credentials.",
        ["DELETE api/users/{id:guid}"] = "Deletes the person, wherever they have access: what they owned and asked for goes with them.",
        ["POST api/federation/providers/{id:guid}/test"] = "Reads the provider's metadata and stores nothing.",
        ["POST api/saml/service-providers/parse-metadata"] = "Reads the document in the request and stores nothing.",
        ["POST api/organization-administration/{id:guid}/suspend"] = "Turns off every application of the organization, on purpose: it is how the administrator intervenes.",
        ["POST api/organization-administration/{id:guid}/reactivate"] = "Turns the applications the suspension turned off back on, on purpose.",
        ["POST api/organization-administration/{id:guid}/reopen"] = "Turns the applications closing turned off back on, on purpose.",
        ["POST api/organization-administration/{id:guid}/administrators"] = "Changes who is in the organization, not its applications."
    };

    [Fact]
    public void EveryAdministrativeWriteRoute_IsInExactlyOneTable() => AssertRoutesAreListed(factory);

    [RelationalFact]
    public async Task EveryAdministrativeWrite_OnAnExternalApplication_IsRejected()
    {
        // On SQL Server, where revoking tokens does not go through SaveChanges.
        await using var server = new SqlServerWebApplicationFactory();
        var hooks = new EchoHandler();
        await using var host = server.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient("EventHooks").ConfigurePrimaryHttpMessageHandler(() => hooks)));
        AssertRoutesAreListed(host);
        using var admin = await AdminClientAsync(host, SqlServerWebApplicationFactory.AdminEmail, SqlServerWebApplicationFactory.AdminPassword);
        var failures = new List<string>();

        foreach (var (route, requests) in ApplicationWrites)
        {
            for (var index = 0; index < requests.Length; index++)
            {
                var name = $"{route} [{index}]";
                var request = requests[index];
                var external = await ExternalApplicationScenario.CreateAsync(host, arrange: request.Arrange);
                await AddProofAsync(admin, request, SqlServerWebApplicationFactory.AdminPassword);
                var before = await external.SnapshotAsync();
                var called = hooks.Calls;

                var refused = await SendAsync(admin, route, request, external);

                if (refused.StatusCode != HttpStatusCode.Conflict || await ErrorCodeAsync(refused) != ErrorCode)
                    failures.Add($"{name}: {(int)refused.StatusCode} {await refused.Content.ReadAsStringAsync()}");
                failures.AddRange((await external.ChangesSinceAsync(before)).Select(change => $"{name} changed {change}"));
                if (hooks.Calls != called)
                    failures.Add($"{name} called the event hook");

                // The refusal means something only if the same request is good for an internal application.
                var twin = await ExternalApplicationScenario.CreateAsync(host, external: false, request.Arrange);
                await AddProofAsync(admin, request, SqlServerWebApplicationFactory.AdminPassword);
                var accepted = await SendAsync(admin, route, request, twin);
                if (!accepted.IsSuccessStatusCode)
                    failures.Add($"{name} is not a valid request: {(int)accepted.StatusCode} {await accepted.Content.ReadAsStringAsync()}");
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} failures:\n{string.Join("\n", failures)}");
    }

    [Fact]
    public async Task ScimWrites_OnAnExternalApplication_AreRejected()
    {
        var writes = new (string Method, Func<ExternalApplicationScenario, string> Path, Func<ExternalApplicationScenario, object?> Body)[]
        {
            ("POST", _ => "Users", _ => new { userName = NewEmail() }),
            ("PUT", s => $"Users/{s.Holder.Id}", s => new { userName = s.Holder.Email, displayName = "Renamed" }),
            // Only the person changes: no row of the application would be saved.
            ("PATCH", s => $"Users/{s.Holder.Id}", _ => Patch("displayName", "Renamed")),
            ("PATCH", s => $"Users/{s.Holder.Id}", _ => Patch("active", false)),
            ("DELETE", s => $"Users/{s.Holder.Id}", _ => null),
            ("POST", _ => "Groups", _ => new { displayName = $"New {Guid.NewGuid():N}" }),
            ("PUT", s => $"Groups/{s.LinkedGroup.Id}", s => new { displayName = s.LinkedGroup.Name, members = Array.Empty<object>() }),
            ("PATCH", s => $"Groups/{s.LinkedGroup.Id}", _ => Patch("displayName", $"Renamed {Guid.NewGuid():N}")),
            ("DELETE", s => $"Groups/{s.LinkedGroup.Id}", _ => null)
        };
        foreach (var (method, path, body) in writes)
        {
            var name = $"{method} {path(await ExternalApplicationScenario.CreateAsync(factory))}";
            var external = await ExternalApplicationScenario.CreateAsync(factory);
            using var client = ScimClient(external);
            var person = await PersonAsync(external);
            var before = await external.SnapshotAsync();

            var refused = await client.SendAsync(Request(method, path(external), body(external)));

            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, $"{name}: {(int)refused.StatusCode} {await refused.Content.ReadAsStringAsync()}");
            Assert.Equal("application/scim+json", refused.Content.Headers.ContentType?.MediaType);
            var error = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("urn:ietf:params:scim:api:messages:2.0:Error", error.GetProperty("schemas")[0].GetString());
            Assert.Equal("409", error.GetProperty("status").GetString());
            Assert.Contains("organization", error.GetProperty("detail").GetString(), StringComparison.Ordinal);
            before.Remove("provisioning tokens"); // When the token was last used is recorded.
            Assert.Empty(await external.ChangesSinceAsync(before));
            Assert.Equal(person, await PersonAsync(external));
            // The diagnostics of the token show the refusal as it was answered.
            Assert.Equal([409], await external.InDatabaseAsync(db => db.ScimRequestLogs.Where(item => item.ProvisioningTokenId == external.Provisioning.Id).Select(item => item.StatusCode).ToListAsync()));

            var twin = await ExternalApplicationScenario.CreateAsync(factory, external: false);
            using var internalClient = ScimClient(twin);
            var accepted = await internalClient.SendAsync(Request(method, path(twin), body(twin)));
            Assert.True(accepted.IsSuccessStatusCode, $"{name} is not a valid request: {(int)accepted.StatusCode} {await accepted.Content.ReadAsStringAsync()}");
        }

        static object Patch(string path, object value) => new { schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" }, Operations = new[] { new { op = "replace", path, value } } };
        static HttpRequestMessage Request(string method, string path, object? body) =>
            new(new HttpMethod(method), $"/scim/v2/{path}") { Content = body is null ? null : JsonContent.Create(body) };
        static Task<string> PersonAsync(ExternalApplicationScenario scenario) =>
            scenario.InDatabaseAsync(async db => JsonSerializer.Serialize(await db.Users.AsNoTracking().SingleAsync(item => item.Id == scenario.Holder.Id)));
    }

    [Fact]
    public async Task ScimReads_OnAnExternalApplication_StillWork()
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory);
        using var client = ScimClient(external);

        foreach (var path in new[] { "Users", $"Users/{external.Holder.Id}", "Groups", $"Groups/{external.LinkedGroup.Id}" })
        {
            var response = await client.GetAsync($"/scim/v2/{path}");
            Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
        Assert.NotNull(await external.InDatabaseAsync(db => db.ProvisioningTokens.Where(item => item.Id == external.Provisioning.Id).Select(item => item.LastUsedAt).SingleAsync()));
    }

    /// <param name="active">Its organization may have turned the application, or the role, off: that must not lock the person's other accesses.</param>
    [Theory, InlineData(true), InlineData(false)]
    public async Task SavingAPersonsAccess_KeepsTheirExternalApplications(bool active)
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory, arrange: scenario => scenario.Application.IsActive = active);
        var added = await ExternalApplicationScenario.CreateAsync(factory, external: false);
        using var admin = await AdminClientAsync();
        var before = await external.SnapshotAsync();

        // The list the console loaded, inactive role included, plus one.
        var saved = await admin.PutAsJsonAsync($"/api/users/{external.Holder.Id}/access", new
        {
            applicationSystemIds = new[] { external.Application.Id, added.Application.Id },
            roleIds = new[] { external.AssignedRole.Id, external.InactiveRole.Id, added.AssignedRole.Id }
        });

        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        // The person's sessions end, as with every change of their access.
        foreach (var table in new[] { "tokens", "audit events", "messages" })
            before.Remove(table);
        Assert.Empty(await external.ChangesSinceAsync(before));
        Assert.True(await added.InDatabaseAsync(db => db.UserApplicationAccesses.AnyAsync(item => item.UserId == external.Holder.Id && item.ApplicationSystemId == added.Application.Id && item.IsActive)));
        Assert.True(await added.InDatabaseAsync(db => db.UserRoles.AnyAsync(item => item.UserId == external.Holder.Id && item.RoleId == added.AssignedRole.Id)));
    }

    /// <summary>What a person may have in an external application that is not a plain active access.</summary>
    public enum Loose
    {
        RoleWithoutAccess,
        RoleWithWithdrawnAccess,
        PendingRegistrationWithItsRole,
        PendingRequestForAnAccessTheyHave,
        PendingRequestForARoleTheyHave
    }

    /// <param name="roleSent">The console leaves out the roles of an application that is not selected; another client may send them.</param>
    [Theory]
    [InlineData(Loose.RoleWithoutAccess, false)]
    [InlineData(Loose.RoleWithoutAccess, true)]
    [InlineData(Loose.RoleWithWithdrawnAccess, false)]
    [InlineData(Loose.RoleWithWithdrawnAccess, true)]
    [InlineData(Loose.PendingRegistrationWithItsRole, false)]
    [InlineData(Loose.PendingRegistrationWithItsRole, true)]
    [InlineData(Loose.PendingRequestForAnAccessTheyHave, true)]
    [InlineData(Loose.PendingRequestForARoleTheyHave, true)]
    public async Task SavingAPersonsAccess_LeavesWhatIsLooseInAnExternalApplication(Loose loose, bool roleSent)
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory);
        var added = await ExternalApplicationScenario.CreateAsync(factory, external: false);
        var person = loose switch
        {
            Loose.PendingRegistrationWithItsRole => external.Waiting,
            Loose.PendingRequestForAnAccessTheyHave or Loose.PendingRequestForARoleTheyHave => external.Holder,
            _ => external.Newcomer
        };
        await external.InDatabaseAsync(async db =>
        {
            if (person == external.Holder)
            {
                (await db.AccessRequests.SingleAsync(item => item.UserId == person.Id)).RequestedRoleId = loose == Loose.PendingRequestForARoleTheyHave ? external.AssignedRole.Id : null;
                return await db.SaveChangesAsync();
            }
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = person.Id, RoleId = external.AssignedRole.Id });
            if (loose == Loose.RoleWithWithdrawnAccess)
                db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = external.Application.Id, IsActive = false, CreatedAt = DateTime.UtcNow, RevokedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        using var admin = await AdminClientAsync();
        var before = await external.SnapshotAsync();
        var held = person == external.Holder;

        // The console sends the applications the person has active access to, and only the roles of those.
        var applications = held ? new[] { external.Application.Id, added.Application.Id } : [added.Application.Id];
        var roles = held ? new[] { external.AssignedRole.Id, external.InactiveRole.Id, added.AssignedRole.Id }
            : roleSent ? [external.AssignedRole.Id, added.AssignedRole.Id] : [added.AssignedRole.Id];
        await AssertOkAsync(await admin.PutAsJsonAsync($"/api/users/{person.Id}/access", new { applicationSystemIds = applications, roleIds = roles }));

        foreach (var table in new[] { "tokens", "audit events", "messages" })
            before.Remove(table);
        Assert.Empty(await external.ChangesSinceAsync(before));
        Assert.True(await added.InDatabaseAsync(db => db.UserApplicationAccesses.AnyAsync(item => item.UserId == person.Id && item.ApplicationSystemId == added.Application.Id && item.IsActive)));
        Assert.True(await added.InDatabaseAsync(db => db.UserRoles.AnyAsync(item => item.UserId == person.Id && item.RoleId == added.AssignedRole.Id)));

        // Another role of the external application is still not given with it. With the application, or it would be refused for that.
        await AssertRefusedAsync(await admin.PutAsJsonAsync($"/api/users/{person.Id}/access", new
        {
            applicationSystemIds = applications.Append(external.Application.Id).Distinct(),
            roleIds = roles.Append(external.FreeRole.Id)
        }));
        Assert.Empty(await external.ChangesSinceAsync(before));
    }

    /// <param name="active">Its organization may be suspended, or have turned the role off: that must not lock the group's other accesses.</param>
    [Theory, InlineData(true), InlineData(false)]
    public async Task SavingAGroupsAccess_KeepsItsExternalApplications(bool active)
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory, arrange: scenario => scenario.Application.IsActive = scenario.AssignedRole.IsActive = active);
        var added = await ExternalApplicationScenario.CreateAsync(factory, external: false);
        using var admin = await AdminClientAsync();
        var before = await external.SnapshotAsync();
        var path = $"/api/groups/{external.LinkedGroup.Id}/access";

        await AssertOkAsync(await admin.PutAsJsonAsync(path, new
        {
            applicationSystemIds = new[] { external.Application.Id, added.Application.Id },
            roleIds = new[] { external.AssignedRole.Id, added.AssignedRole.Id }
        }));

        before.Remove("audit events");
        Assert.Empty(await external.ChangesSinceAsync(before));
        Assert.True(await added.InDatabaseAsync(db => db.GroupApplicationAssignments.AnyAsync(item => item.GroupId == external.LinkedGroup.Id && item.ApplicationSystemId == added.Application.Id)));
        Assert.True(await added.InDatabaseAsync(db => db.GroupRoleAssignments.AnyAsync(item => item.GroupId == external.LinkedGroup.Id && item.RoleId == added.AssignedRole.Id)));

        // Neither another group can be given it, nor this one another of its roles.
        var givenToAnother = await admin.PutAsJsonAsync($"/api/groups/{external.FreeGroup.Id}/access", new { applicationSystemIds = new[] { external.Application.Id }, roleIds = Array.Empty<Guid>() });
        if (active)
            await AssertRefusedAsync(givenToAnother);
        else
            // Nobody is given an inactive application, whoever owns it.
            Assert.Equal("APP_INACTIVE", await ErrorCodeAsync(givenToAnother));
        await AssertRefusedAsync(await admin.PutAsJsonAsync(path, new
        {
            applicationSystemIds = new[] { external.Application.Id, added.Application.Id },
            roleIds = new[] { external.AssignedRole.Id, external.FreeRole.Id, added.AssignedRole.Id }
        }));
        // Ending the sessions is undone with the transaction, which this database does not have.
        before.Remove("tokens");
        Assert.Empty(await external.ChangesSinceAsync(before));
    }

    [Fact]
    public async Task RemovingAnExternalApplicationFromAPerson_IsRejected()
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory);
        using var admin = await AdminClientAsync();
        var before = await external.SnapshotAsync();
        var path = $"/api/users/{external.Holder.Id}/access";

        await AssertRefusedAsync(await admin.PutAsJsonAsync(path, new { applicationSystemIds = Array.Empty<Guid>(), roleIds = Array.Empty<Guid>() }));
        // Nor one of the roles they have in it.
        await AssertRefusedAsync(await admin.PutAsJsonAsync(path, new { applicationSystemIds = new[] { external.Application.Id }, roleIds = new[] { external.AssignedRole.Id } }));
        await AssertRefusedAsync(await admin.DeleteAsync($"/api/users/{external.Holder.Id}/applications/{external.Application.Id}"));

        Assert.Empty(await external.ChangesSinceAsync(before));
    }

    [Fact]
    public async Task DeactivatingAndDeletingAPerson_StillWorks()
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory);
        using var admin = await AdminClientAsync();
        var before = await external.SnapshotAsync();

        await AssertOkAsync(await admin.PatchAsync($"/api/users/{external.Holder.Id}/deactivate", null));
        await AssertOkAsync(await admin.PatchAsync($"/api/users/{external.Holder.Id}/activate", null));
        await admin.AddReauthenticationProofAsync(AuthCenterWebApplicationFactory.AdminPassword, "admin.user.delete");
        await AssertOkAsync(await admin.DeleteAsync($"/api/users/{external.Holder.Id}"));

        await external.InDatabaseAsync(async db =>
        {
            Assert.NotNull((await db.Users.IgnoreQueryFilters().SingleAsync(item => item.Id == external.Holder.Id)).DeletedAt);
            Assert.False(await db.ApplicationOwners.AnyAsync(item => item.UserId == external.Holder.Id));
            Assert.Equal(AccessRequestStatus.Cancelled, await db.AccessRequests.Where(item => item.UserId == external.Holder.Id).Select(item => item.Status).SingleAsync());
            Assert.False(await db.RefreshTokens.AnyAsync(item => item.UserId == external.Holder.Id && item.RevokedAt == null));
            return true;
        });
        // Nothing else of the application went with them.
        foreach (var table in new[] { "owners", "requests", "tokens", "people", "audit events", "messages" })
            before.Remove(table);
        Assert.Empty(await external.ChangesSinceAsync(before));
    }

    /// <summary>
    /// The references through which an entity may belong to an application and that the guard does not
    /// follow, and why that is safe. The guard reads the owner of an entity from its own
    /// ApplicationSystemId or, when it has none, from what it refers to that has one.
    /// </summary>
    private static readonly Dictionary<string, string> ReferencesNotFollowed = new()
    {
        ["AccessRequest.RequestedRoleId"] = "Requests are created only with a role of the application they are for, which is followed.",
        ["ApplicationAccessPolicyRule.PolicyVersionId+ApplicationSystemId"] = "The key itself makes the version one of the application the rule names, which is followed.",
        ["OrganizationInvitation.RoleId"] = "Invitations are created only with a role of the application they are for, which is followed."
    };

    [Fact]
    public async Task EveryReferenceToAnApplication_IsFollowedByTheGuardOrListed()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var model = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().Model;
        const string owner = nameof(OAuthClient.ApplicationSystemId);
        var application = model.FindEntityType(typeof(ApplicationSystem))!;
        // Whatever reaches an application through any chain of references.
        var ofAnApplication = new HashSet<IEntityType> { application };
        while (model.GetEntityTypes().Where(type => !ofAnApplication.Contains(type) && type.GetForeignKeys().Any(key => ofAnApplication.Contains(key.PrincipalEntityType))).ToList() is { Count: > 0 } more)
            ofAnApplication.UnionWith(more);

        var notFollowed = ofAnApplication.Where(type => type != application)
            .SelectMany(type => type.GetForeignKeys()
                .Where(key => ofAnApplication.Contains(key.PrincipalEntityType))
                .Where(key => key.PrincipalEntityType == application
                    ? key.Properties is not [{ Name: owner }]
                    : type.FindProperty(owner) is not null || key.Properties.Count != 1 || key.PrincipalEntityType.FindProperty(owner) is null)
                .Select(key => $"{type.ClrType.Name}.{string.Join('+', key.Properties.Select(property => property.Name))}"))
            .Order().ToList();

        Assert.Equal(ReferencesNotFollowed.Keys.Order(), notFollowed);
        Assert.All(ReferencesNotFollowed.Values, reason => Assert.False(string.IsNullOrWhiteSpace(reason)));
    }

    [Fact]
    public async Task InternalApplications_AreUnaffected()
    {
        using var admin = await AdminClientAsync();
        var created = await DataAsync(await admin.PostAsJsonAsync("/api/applications", new { code = $"I{Guid.NewGuid():N}"[..12].ToUpperInvariant(), name = "Internal", registrationMode = "Closed", allowPasswordLogin = true }));
        var applicationId = created.GetProperty("id").GetGuid();
        var role = (await DataAsync(await admin.PostAsJsonAsync("/api/roles", new { name = $"Role {Guid.NewGuid():N}", applicationSystemId = applicationId }))).GetProperty("id").GetGuid();
        // Someone who also has an external application, with a role in it.
        var external = await ExternalApplicationScenario.CreateAsync(factory);
        var before = await external.SnapshotAsync();

        await AssertOkAsync(await admin.PostAsync($"/api/users/{external.Holder.Id}/applications/{applicationId}", null));
        await AssertOkAsync(await admin.PostAsync($"/api/users/{external.Holder.Id}/roles/{role}", null));
        await AssertOkAsync(await admin.DeleteAsync($"/api/users/{external.Holder.Id}/roles/{role}"));
        await AssertOkAsync(await admin.DeleteAsync($"/api/users/{external.Holder.Id}/applications/{applicationId}"));
        await AssertOkAsync(await admin.PatchAsync($"/api/applications/{applicationId}/deactivate", null));

        foreach (var table in new[] { "tokens", "audit events", "messages" })
            before.Remove(table);
        Assert.Empty(await external.ChangesSinceAsync(before));
    }

    [Fact]
    public async Task MovingSomethingBetweenApplications_IsRejectedInBothDirections()
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory);
        var internalOne = await ExternalApplicationScenario.CreateAsync(factory, external: false);
        using var admin = await AdminClientAsync();

        foreach (var (from, to) in new[] { (external, internalOne), (internalOne, external) })
        {
            var before = (From: await from.SnapshotAsync(), To: await to.SnapshotAsync());
            await admin.AddReauthenticationProofAsync(AuthCenterWebApplicationFactory.AdminPassword, "admin.federation.change");
            // The proof itself is audited.
            before.From.Remove("audit events");
            before.To.Remove("audit events");
            await AssertRefusedAsync(await admin.PutAsJsonAsync($"/api/federation/providers/{from.Provider.Id}", ProviderBody(to.Application.Id, from.Provider.Version)));
            Assert.Empty(await from.ChangesSinceAsync(before.From));
            Assert.Empty(await to.ChangesSinceAsync(before.To));
        }
    }

    [Fact]
    public async Task Scopes_NestRestoreAndEndWithTheirRequest()
    {
        var external = await ExternalApplicationScenario.CreateAsync(factory);
        await RenameAsync();
        var backgroundRefused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task background;

        using (ExternalApplicationWriteGuard.Enforce())
        {
            await AssertReadOnlyAsync();
            using (ExternalApplicationWriteGuard.Allow())
            {
                await Task.Yield();
                await RenameAsync();
                using (ExternalApplicationWriteGuard.Enforce())
                    await AssertReadOnlyAsync();
                await RenameAsync();
            }
            await AssertReadOnlyAsync();
            // What is opened inside a call ends with it, and does not reach whoever called.
            await AllowInsideAsync();
            await AssertReadOnlyAsync();
            background = Task.Run(async () =>
            {
                await AssertReadOnlyAsync();
                backgroundRefused.SetResult();
                await requestEnded.Task;
                await RenameAsync();
            });
            await Task.WhenAny(backgroundRefused.Task, background);
        }
        await RenameAsync();
        requestEnded.SetResult();
        await background;

        async Task AllowInsideAsync()
        {
            using var allowed = ExternalApplicationWriteGuard.Allow();
            await RenameAsync();
        }
        async Task AssertReadOnlyAsync()
        {
            await Assert.ThrowsAsync<ExternalApplicationReadOnlyException>(() => RenameAsync());
            await Assert.ThrowsAsync<ExternalApplicationReadOnlyException>(() => RenameAsync(synchronously: true));
        }
        Task RenameAsync(bool synchronously = false) => external.InDatabaseAsync(async db =>
        {
            (await db.ApplicationSystems.SingleAsync(item => item.Id == external.Application.Id)).Name = $"Renamed {Guid.NewGuid():N}";
            return synchronously ? db.SaveChanges() : await db.SaveChangesAsync();
        });
    }

    [RelationalFact]
    public async Task Ownership_IsAskedOnceAndOnlyWhenNeeded()
    {
        await using var server = new SqlServerWebApplicationFactory();
        var scenario = await ExternalApplicationScenario.CreateAsync(server, external: false);
        var queries = new QueryCounter();
        var options = new DbContextOptionsBuilder<AuthCenterDbContext>().UseSqlServer(server.ConnectionString).AddInterceptors(queries).Options;
        var now = DateTime.UtcNow;

        Assert.Equal(0, await OwnershipQueriesAsync(db => db.UserApplicationAccesses.Add(Access(scenario.Newcomer.Id))));
        using (ExternalApplicationWriteGuard.Enforce())
        {
            // Neither what is not of an application nor a new internal one, with its settings and roles.
            Assert.Equal(0, await OwnershipQueriesAsync(db =>
            {
                var application = new ApplicationSystem { Id = Guid.NewGuid(), Code = $"N{Guid.NewGuid():N}"[..12], Name = "New", CreatedAt = now };
                db.AddRange(application,
                    new ApplicationRegistrationSettings { Id = Guid.NewGuid(), ApplicationSystemId = application.Id, CreatedAt = now },
                    new DirectoryGroup { Id = Guid.NewGuid(), Name = "New", NormalizedName = "NEW", CreatedAt = now });
            }));
            // One, however many things and kinds of things change.
            Assert.Equal(1, await OwnershipQueriesAsync(db => db.AddRange(
                Access(scenario.Member.Id),
                new RolePermission { RoleId = scenario.FreeRole.Id, PermissionId = scenario.FreePermission.Id },
                new RolePermission { RoleId = scenario.ThirdRole.Id, PermissionId = scenario.FreePermission.Id },
                new ApiScope { Id = Guid.NewGuid(), ApiResourceId = scenario.Api.Id, Name = $"n{Guid.NewGuid():N}", DisplayName = "New", CreatedAt = now })));
        }

        UserApplicationAccess Access(Guid userId) => new() { Id = Guid.NewGuid(), UserId = userId, ApplicationSystemId = scenario.Application.Id, IsActive = true, CreatedAt = now };
        async Task<int> OwnershipQueriesAsync(Action<AuthCenterDbContext> change)
        {
            await using var db = new AuthCenterDbContext(options);
            change(db);
            var before = queries.Count;
            await db.SaveChangesAsync();
            return queries.Count - before;
        }
    }

    // --- Routes --------------------------------------------------------------------------------

    private static void AssertRoutesAreListed(WebApplicationFactory<Program> host)
    {
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
                .Any(item => item.Policy?.StartsWith("AUTHCENTER_", StringComparison.Ordinal) == true && item.Policy.EndsWith("_WRITE", StringComparison.Ordinal)))
            .SelectMany(endpoint => endpoint.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods
                .Where(method => !HttpMethods.IsGet(method))
                .Select(method => $"{method} {endpoint.RoutePattern.RawText!.TrimStart('/')}"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.NotEmpty(routes);
        var listed = ApplicationWrites.Keys.Concat(OtherWrites.Keys).ToList();
        Assert.True(listed.Distinct(StringComparer.OrdinalIgnoreCase).Count() == listed.Count, "A route is in both tables.");
        var missing = routes.Except(listed, StringComparer.OrdinalIgnoreCase).Order().ToList();
        Assert.True(missing.Count == 0, $"In neither {nameof(ApplicationWrites)} nor {nameof(OtherWrites)}:\n{string.Join("\n", missing)}");
        var gone = listed.Except(routes, StringComparer.OrdinalIgnoreCase).Order().ToList();
        Assert.True(gone.Count == 0, $"Listed, but no such route:\n{string.Join("\n", gone)}");
        Assert.All(OtherWrites, route => Assert.False(string.IsNullOrWhiteSpace(route.Value), $"{route.Key} has no reason."));
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string route, WriteRequest request, ExternalApplicationScenario scenario) =>
        client.SendAsync(new HttpRequestMessage(new HttpMethod(route.Split(' ')[0]), "/" + request.Path(scenario)) { Content = request.Body is null ? null : JsonContent.Create(request.Body(scenario)) });

    private static async Task AddProofAsync(HttpClient client, WriteRequest request, string password)
    {
        if (request.ProofPurpose is not null)
            await client.AddReauthenticationProofAsync(password, request.ProofPurpose);
    }

    private static string NewEmail() => $"new-{Guid.NewGuid():N}@example.com";

    private static object NewScope() => new { name = $"n{Guid.NewGuid():N}", displayName = "New" };

    private static object ProviderBody(Guid applicationId, long version = 0) => new
    {
        applicationSystemId = applicationId, name = $"idp-{Guid.NewGuid():N}", protocol = "Oidc", issuer = "https://other.example.test", clientId = "client",
        oidcCallbackUrl = "https://authcenter.example.test/callback", accountLinkingMode = "Disabled", version
    };

    private static object SamlBody(string entityId, Guid? applicationId = null) => new
    {
        applicationSystemId = applicationId, name = $"saml-{Guid.NewGuid():N}"[..20], entityId, assertionConsumerServiceUrls = new[] { "https://sp.example.test/acs" },
        attributes = new[] { new { name = "mail", source = "email" } }
    };

    // --- Clients and expectations --------------------------------------------------------------

    private Task<HttpClient> AdminClientAsync() => AdminClientAsync(factory, AuthCenterWebApplicationFactory.AdminEmail, AuthCenterWebApplicationFactory.AdminPassword);

    private static async Task<HttpClient> AdminClientAsync(WebApplicationFactory<Program> host, string email, string password)
    {
        var client = host.CreateClient();
        var login = await DataAsync(await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = email, Password = password, ApplicationCode = DomainConstants.SystemCodes.AuthCenter }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
        return client;
    }

    private HttpClient ScimClient(ExternalApplicationScenario scenario)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scenario.ProvisioningSecret);
        return client;
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response) => Assert.True(
        response.StatusCode == HttpStatusCode.Conflict && await ErrorCodeAsync(response) == ErrorCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");

    private static async Task AssertOkAsync(HttpResponseMessage response) =>
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");

    /// <summary>An event hook that answers the verification challenge.</summary>
    private sealed class EchoHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            response.Headers.Add("X-AuthCenter-Verification", request.Headers.GetValues("X-AuthCenter-Verification"));
            return Task.FromResult(response);
        }
    }

    /// <summary>Counts the queries that ask who owns an application.</summary>
    private sealed class QueryCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[OrganizationId] IS NOT NULL", StringComparison.Ordinal))
                Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
