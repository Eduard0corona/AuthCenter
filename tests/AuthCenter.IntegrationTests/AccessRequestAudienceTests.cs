using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Domain.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// The internal applications that take access requests, and their roles, are shown to people of the
/// house: whoever only uses the organizations panel, or the application of an organization, is a
/// customer and learns nothing about them.
/// </summary>
public sealed class AccessRequestAudienceTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Catalog = "/api/auth/access-requests/catalog";
    private const string Requests = "/api/auth/access-requests";

    [Fact] public Task OnlyWhoHasAnInternalApplication_SeesAndRequestsOthers() => AudienceAsync(hosts.SwitchedOn);
    [RelationalFact] public Task OnlyWhoHasAnInternalApplication_SeesAndRequestsOthers_OnSqlServer() => AudienceAsync(hosts.SqlServer);

    private static async Task AudienceAsync(WebApplicationFactory<Program> factory)
    {
        var requestable = await ExternalApplicationScenario.CreateAsync(factory, external: false);
        var ofAnOrganization = await ExternalApplicationScenario.CreateAsync(factory);
        var other = await ExternalApplicationScenario.CreateAsync(factory, external: false);

        async Task GiveAsync(OrganizationPerson person, ExternalApplicationScenario application, bool active = true) =>
            await application.InDatabaseAsync(async db =>
            {
                db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = application.Application.Id, IsActive = active, CreatedAt = DateTime.UtcNow });
                return await db.SaveChangesAsync();
            });
        Task<HttpResponseMessage> AskAsync(HttpClient client, Guid applicationId) =>
            client.PostAsJsonAsync(Requests, new { applicationSystemId = applicationId, roleId = requestable.FreeRole.Id, justification = "I need it" });
        bool Offers(JsonElement catalog) => catalog.EnumerateArray().Any(item => item.GetProperty("id").GetGuid() == requestable.Application.Id);

        // The panel, an application of an organization, and an internal one still pending or withdrawn.
        var customer = await CreatePersonAsync(factory);
        using var panel = await PanelClientAsync(factory, customer);
        await GiveAsync(customer, ofAnOrganization);
        await GiveAsync(customer, other, active: false);

        Assert.Empty((await DataAsync(await panel.GetAsync(Catalog))).EnumerateArray());
        var refused = await AskAsync(panel, requestable.Application.Id);
        var unknown = await AskAsync(panel, Guid.NewGuid());
        Assert.Equal((HttpStatusCode.BadRequest, "ACCESS_REQUEST_NOT_ALLOWED"), (refused.StatusCode, await ErrorCodeAsync(refused)));
        Assert.Equal(await MessageAsync(unknown), await MessageAsync(refused));
        Assert.False(await requestable.InDatabaseAsync(db => db.AccessRequests.AnyAsync(item => item.UserId == customer.Id)));

        // Direct access to an internal application, also for whoever uses the panel too.
        var colleague = await CreatePersonAsync(factory);
        using var direct = await PanelClientAsync(factory, colleague);
        await GiveAsync(colleague, other);
        Assert.True(Offers(await DataAsync(await direct.GetAsync(Catalog))));
        Assert.Equal("Pending", (await DataAsync(await AskAsync(direct, requestable.Application.Id))).GetProperty("status").GetString());

        // Or access through a group.
        var member = await CreatePersonAsync(factory);
        using var grouped = await PanelClientAsync(factory, member);
        await other.InDatabaseAsync(async db =>
        {
            db.UserGroupMemberships.Add(new UserGroupMembership { GroupId = other.LinkedGroup.Id, UserId = member.Id, CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        Assert.True(Offers(await DataAsync(await grouped.GetAsync(Catalog))));
        Assert.Equal("Pending", (await DataAsync(await AskAsync(grouped, requestable.Application.Id))).GetProperty("status").GetString());
    }

    private static async Task<string?> MessageAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("message").GetString();
}
