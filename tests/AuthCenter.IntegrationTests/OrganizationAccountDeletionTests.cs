using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>Deleting an account never leaves an active organization without its only administrator by the person's own hand.</summary>
public sealed class OrganizationAccountDeletionTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Account = "/api/auth/account";
    private const string Refusal = "SOLE_ORGANIZATION_ADMINISTRATOR";
    private const OrganizationMemberRole Administrator = OrganizationMemberRole.Administrator;
    private const OrganizationMemberRole Reader = OrganizationMemberRole.Reader;

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    [Fact] public Task SoleAdministratorOfAnActiveOrganization_CannotDeleteTheAccount() => RefuseSoleAdministratorAsync(On);
    [RelationalFact] public Task SoleAdministratorOfAnActiveOrganization_CannotDeleteTheAccount_OnSqlServer() => RefuseSoleAdministratorAsync(hosts.SqlServer);

    private static async Task RefuseSoleAdministratorAsync(WebApplicationFactory<Program> factory)
    {
        var person = await CreatePersonAsync(factory);
        var inactive = await CreatePersonAsync(factory);
        var last = await CreateOrganizationAsync(factory, person, (inactive, Administrator));
        var first = await CreateOrganizationAsync(factory, person, (await CreatePersonAsync(factory), Reader));
        // Neither one with another administrator nor one where the person only reads is named.
        await CreateOrganizationAsync(factory, person, (await CreatePersonAsync(factory), Administrator));
        await CreateOrganizationAsync(factory, await CreatePersonAsync(factory), (person, Reader));
        var suffix = Guid.NewGuid().ToString("N");
        await RenameAsync(factory, last, $"Zeta {suffix}");
        await RenameAsync(factory, first, $"Alfa {suffix}");
        await SetActiveAsync(factory, inactive, false);
        using var client = await PanelClientAsync(factory, person);

        // The password is still asked for first.
        var wrongPassword = await DeleteAccountAsync(client, person.Password + "x");
        Assert.Equal("INVALID_PASSWORD", await ErrorCodeAsync(wrongPassword));

        var response = await DeleteAccountAsync(client, person.Password);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(Refusal, body.GetProperty("errorCode").GetString());
        Assert.Equal([$"Alfa {suffix}", $"Zeta {suffix}"], body.GetProperty("details").EnumerateArray().Select(item => item.GetString()));
        var stored = await UserAsync(factory, person);
        Assert.Equal((true, (DateTime?)null, person.Email), (stored.IsActive, stored.DeletedAt, stored.Email));
        Assert.Equal(4, await MembershipCountAsync(factory, person));
        Assert.Empty(await RemovalsAsync(factory, first));
        // The session was not revoked.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact] public Task WithAnotherActiveAdministrator_TheAccountIsDeleted() => DeleteWithAnotherAdministratorAsync(On);
    [RelationalFact] public Task WithAnotherActiveAdministrator_TheAccountIsDeleted_OnSqlServer() => DeleteWithAnotherAdministratorAsync(hosts.SqlServer);

    private static async Task DeleteWithAnotherAdministratorAsync(WebApplicationFactory<Program> factory)
    {
        var person = await CreatePersonAsync(factory);
        var other = await CreatePersonAsync(factory);
        var administered = await CreateOrganizationAsync(factory, person, (other, Administrator));
        var read = await CreateOrganizationAsync(factory, other, (person, Reader));
        var members = await InDatabaseAsync(factory, db => db.OrganizationMembers.AsNoTracking()
            .Where(member => member.UserId == person.Id).ToDictionaryAsync(member => member.OrganizationId));
        using var client = await PanelClientAsync(factory, person);

        Assert.Equal(HttpStatusCode.OK, (await DeleteAccountAsync(client, person.Password)).StatusCode);

        Assert.NotNull((await UserAsync(factory, person)).DeletedAt);
        Assert.Equal(0, await MembershipCountAsync(factory, person));
        foreach (var organization in new[] { administered, read })
            AssertRemoval(Assert.Single(await RemovalsAsync(factory, organization)), members[organization], actorId: person.Id);
        // The organizations keep who created them and what was accepted.
        var stored = await InDatabaseAsync(factory, db => db.Organizations.AsNoTracking().SingleAsync(item => item.Id == administered));
        Assert.Equal((person.Id, "2026-12"), (stored.CreatedByUserId, stored.AcceptedTermsVersion));
    }

    [Fact] public Task WithAnotherAdministratorWhoCannotOpenThePanel_TheAccountIsKept() => KeepWithoutUsefulAdministratorAsync(On);
    [RelationalFact] public Task WithAnotherAdministratorWhoCannotOpenThePanel_TheAccountIsKept_OnSqlServer() => KeepWithoutUsefulAdministratorAsync(hosts.SqlServer);

    private static async Task KeepWithoutUsefulAdministratorAsync(WebApplicationFactory<Program> factory)
    {
        var person = await CreatePersonAsync(factory);
        var other = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person, (other, Administrator));
        await SetPanelAccessAsync(factory, other, active: false);
        using var client = await PanelClientAsync(factory, person);

        var response = await DeleteAccountAsync(client, person.Password);

        Assert.Equal((HttpStatusCode.Conflict, Refusal), (response.StatusCode, await ErrorCodeAsync(response)));
        Assert.Null((await UserAsync(factory, person)).DeletedAt);
        Assert.Equal(1, await MembershipCountAsync(factory, person));
        Assert.Empty(await RemovalsAsync(factory, organization));

        await GivePanelThroughGroupAsync(factory, other);
        Assert.Equal(HttpStatusCode.OK, (await DeleteAccountAsync(client, person.Password)).StatusCode);
        Assert.Single(await RemovalsAsync(factory, organization));
    }

    /// <summary>They could neither appoint another nor close it, and the organization has already nobody who manages it.</summary>
    [Fact] public Task SoleAdministratorWhoCannotOpenThePanel_CanDeleteTheAccount() => DeleteWithoutPanelAsync(On);
    [RelationalFact] public Task SoleAdministratorWhoCannotOpenThePanel_CanDeleteTheAccount_OnSqlServer() => DeleteWithoutPanelAsync(hosts.SqlServer);

    private static async Task DeleteWithoutPanelAsync(WebApplicationFactory<Program> factory)
    {
        var person = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person);
        await SetPanelAccessAsync(factory, person, active: false);
        // Signed in to another application, from which the account is deleted.
        using var client = await PanelClientAsync(factory, person, DomainConstants.SystemCodes.AuthCenter);

        Assert.Equal(HttpStatusCode.OK, (await DeleteAccountAsync(client, person.Password)).StatusCode);

        Assert.NotNull((await UserAsync(factory, person)).DeletedAt);
        Assert.Equal(0, await MembershipCountAsync(factory, person));
        Assert.Single(await RemovalsAsync(factory, organization));
    }

    [Theory]
    [InlineData(OrganizationStatus.Suspended)]
    [InlineData(OrganizationStatus.Closed)]
    public async Task SoleAdministratorOfASuspendedOrClosedOne_CanDeleteTheAccount(OrganizationStatus status)
    {
        var person = await CreatePersonAsync(On);
        var organization = await CreateOrganizationAsync(On, person);
        await SetStatusAsync(On, organization, status);
        using var client = await PanelClientAsync(On, person);

        Assert.Equal(HttpStatusCode.OK, (await DeleteAccountAsync(client, person.Password)).StatusCode);

        Assert.Equal(status, await InDatabaseAsync(On, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Status).SingleAsync()));
        Assert.Equal(0, await MembershipCountAsync(On, person));
        Assert.Single(await RemovalsAsync(On, organization));
    }

    [Fact] public Task AuthCenterAdministrator_CanDeactivateOrDeleteTheSoleAdministrator() =>
        DeactivateAndDeleteAsync(On, AuthCenterWebApplicationFactory.AdminEmail, AuthCenterWebApplicationFactory.AdminPassword);

    [RelationalFact] public Task AuthCenterAdministrator_CanDeactivateOrDeleteTheSoleAdministrator_OnSqlServer() =>
        DeactivateAndDeleteAsync(hosts.SqlServer, SqlServerWebApplicationFactory.AdminEmail, SqlServerWebApplicationFactory.AdminPassword);

    private static async Task DeactivateAndDeleteAsync(WebApplicationFactory<Program> factory, string adminEmail, string adminPassword)
    {
        var admin = await InDatabaseAsync(factory, db => db.Users.AsNoTracking().SingleAsync(user => user.Email == adminEmail));
        var person = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person);
        var member = await InDatabaseAsync(factory, db => db.OrganizationMembers.AsNoTracking().SingleAsync(item => item.UserId == person.Id));
        using var console = await PanelClientAsync(factory, new OrganizationPerson(admin.Id, admin.FullName, adminEmail, adminPassword), DomainConstants.SystemCodes.AuthCenter);

        Assert.Equal(HttpStatusCode.OK, (await console.PatchAsync($"/api/users/{person.Id}/deactivate", null)).StatusCode);
        await console.AddReauthenticationProofAsync(adminPassword, "admin.user.delete");
        Assert.Equal(HttpStatusCode.OK, (await console.DeleteAsync($"/api/users/{person.Id}")).StatusCode);

        Assert.NotNull((await UserAsync(factory, person)).DeletedAt);
        Assert.Equal(0, await MembershipCountAsync(factory, person));
        AssertRemoval(Assert.Single(await RemovalsAsync(factory, organization)), member, actorId: admin.Id);
        Assert.Equal(OrganizationStatus.Active, await InDatabaseAsync(factory, db => db.Organizations.Where(item => item.Id == organization).Select(item => item.Status).SingleAsync()));
    }

    // --- At the same time, on SQL Server ----------------------------------------------------------

    [RelationalFact]
    public async Task TwoAdministratorsDeletingAtOnce_LeaveOne()
    {
        var factory = hosts.SqlServer;
        for (var round = 0; round < 5; round++)
        {
            var one = await CreatePersonAsync(factory);
            var other = await CreatePersonAsync(factory);
            var organization = await CreateOrganizationAsync(factory, one, (other, Administrator));
            using var onePanel = await PanelClientAsync(factory, one);
            using var otherPanel = await PanelClientAsync(factory, other);

            var responses = await Task.WhenAll(DeleteAccountAsync(onePanel, one.Password), DeleteAccountAsync(otherPanel, other.Password));

            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(response => response.StatusCode).Order());
            Assert.Equal(1, await AdministratorsWithActiveAccountAsync(factory, organization));
        }
    }

    /// <summary>Changes to members take only the organization's lock, which deleting must share.</summary>
    [RelationalFact]
    public async Task Deletion_WaitsForAChangeToTheOrganizationsMembers_AndSeesIt()
    {
        var factory = hosts.SqlServer;
        var person = await CreatePersonAsync(factory);
        var other = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, person, (other, Administrator));
        using var client = await PanelClientAsync(factory, person);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();

        var response = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await OrganizationLock.AcquireAsync(db, organization);
            var deletion = DeleteAccountAsync(client, person.Password);
            Assert.NotSame(deletion, await Task.WhenAny(deletion, Task.Delay(TimeSpan.FromSeconds(5))));
            await db.OrganizationMembers.Where(member => member.OrganizationId == organization && member.UserId == other.Id).ExecuteDeleteAsync();
            await transaction.CommitAsync();
            return await deletion;
        });

        Assert.Equal(Refusal, await ErrorCodeAsync(response));
        Assert.Equal(1, await AdministratorsWithActiveAccountAsync(factory, organization));
    }

    // --- Requests and data -----------------------------------------------------------------------

    private static Task<HttpResponseMessage> DeleteAccountAsync(HttpClient client, string password) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, Account) { Content = JsonContent.Create(new { password, confirmDeletion = true }) });

    private static Task<ApplicationUser> UserAsync(WebApplicationFactory<Program> factory, OrganizationPerson person) =>
        InDatabaseAsync(factory, db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(user => user.Id == person.Id));

    private static Task<int> MembershipCountAsync(WebApplicationFactory<Program> factory, OrganizationPerson person) =>
        InDatabaseAsync(factory, db => db.OrganizationMembers.CountAsync(member => member.UserId == person.Id));

    private static Task<int> AdministratorsWithActiveAccountAsync(WebApplicationFactory<Program> factory, Guid organization) =>
        InDatabaseAsync(factory, db => db.OrganizationMembers.CountAsync(member =>
            member.OrganizationId == organization && member.Role == Administrator && member.User.IsActive));

    private static Task<List<AuditLog>> RemovalsAsync(WebApplicationFactory<Program> factory, Guid organization) => InDatabaseAsync(factory, db =>
        db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == organization && item.Action == "ORGANIZATION_MEMBER_REMOVED").ToListAsync());

    private static void AssertRemoval(AuditLog audit, OrganizationMember member, Guid actorId)
    {
        Assert.Equal((actorId, nameof(OrganizationMember), member.Id.ToString()), (audit.UserId!.Value, audit.EntityName, audit.EntityId));
        var metadata = JsonDocument.Parse(audit.MetadataJson!).RootElement;
        Assert.Equal((member.UserId, member.Role.ToString()), (metadata.GetProperty("userId").GetGuid(), metadata.GetProperty("role").GetString()));
    }

    private static Task RenameAsync(WebApplicationFactory<Program> factory, Guid organization, string name) => InDatabaseAsync(factory, async db =>
    {
        (await db.Organizations.SingleAsync(item => item.Id == organization)).Name = name;
        return await db.SaveChangesAsync();
    });

    private static Task SetActiveAsync(WebApplicationFactory<Program> factory, OrganizationPerson person, bool active) => InDatabaseAsync(factory, async db =>
    {
        (await db.Users.SingleAsync(item => item.Id == person.Id)).IsActive = active;
        return await db.SaveChangesAsync();
    });
}
