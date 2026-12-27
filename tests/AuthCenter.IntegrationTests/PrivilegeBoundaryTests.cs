using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Requests.Lifecycle;
using AuthCenter.Contracts.Requests.OAuth;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Contracts.Responses.Lifecycle;
using AuthCenter.Contracts.Responses.OAuth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// A credential only does what it was issued for: an application's token or grant never becomes a
/// first-party session, a provisioning token never reaches AuthCenter's administrators, and access an
/// administrator took away stays away.
/// </summary>
public sealed class PrivilegeBoundaryTests(AuthCenterWebApplicationFactory factory) : IClassFixture<AuthCenterWebApplicationFactory>
{
    private readonly PrivilegeBoundaryScenarios _scenarios = new(factory, AuthCenterWebApplicationFactory.AdminEmail, AuthCenterWebApplicationFactory.AdminPassword);

    [Fact] public Task OAuthRefreshToken_IsNotAFirstPartySession() => _scenarios.OAuthRefreshToken_IsNotAFirstPartySession();
    [Fact] public Task ReusedAuthorizationCode_RevokesTheRefreshTokenItIssued() => _scenarios.ReusedAuthorizationCode_RevokesTheRefreshTokenItIssued();
    [Fact] public Task AuthorizationCode_IsWorthlessOnceItsSessionEnded() => _scenarios.AuthorizationCode_IsWorthlessOnceItsSessionEnded();
    [Fact] public Task ApplicationProvisioningToken_CannotTakeOverOrDisableAnAdministrator() => _scenarios.ApplicationProvisioningToken_CannotTakeOverOrDisableAnAdministrator();
    [Fact] public Task ApplicationProvisioningToken_CannotTakeOverAnAdministratorThroughAGroup() => _scenarios.ApplicationProvisioningToken_CannotTakeOverAnAdministratorThroughAGroup();
    [Fact] public Task Scim_NeverDeactivatesTheLastSuperAdmin() => _scenarios.Scim_NeverDeactivatesTheLastSuperAdmin();
    [Theory, InlineData(true), InlineData(false)]
    public Task ScimRename_KeepsAccessThatWasRevokedOrIsPending(bool revoked) => _scenarios.ScimRename_KeepsAccessThatWasRevokedOrIsPending(revoked);
    [Fact] public Task DeletedAccounts_AreGoneForScim() => _scenarios.DeletedAccounts_AreGoneForScim();
    [Fact] public Task ApplicationProvisioningToken_CannotAddMembersToAGroupThatGrantsAuthCenterRoles() => _scenarios.ApplicationProvisioningToken_CannotAddMembersToAGroupThatGrantsAuthCenterRoles();
    [Fact] public Task ScimGroupDelete_LeavesTheGroupToItsOtherApplications_AndEndsMemberSessions() => _scenarios.ScimGroupDelete_LeavesTheGroupToItsOtherApplications_AndEndsMemberSessions();
    [Fact] public Task Administrator_CannotHandOutSystemRolesThroughGroups() => _scenarios.Administrator_CannotHandOutSystemRolesThroughGroups();
    [Theory, InlineData("remove-permission"), InlineData("replace-permissions"), InlineData("deactivate-role"), InlineData("deactivate-permission")]
    public Task ReducingARole_EndsTheSessionsOfThoseWhoHoldIt(string change) => _scenarios.ReducingARole_EndsTheSessionsOfThoseWhoHoldIt(change);
    [Theory]
    [InlineData("withdraw-access", false), InlineData("remove-permission", false), InlineData("deactivate-role", false)]
    [InlineData("withdraw-access", true), InlineData("remove-permission", true), InlineData("deactivate-role", true)]
    public Task LosingAccess_EndsWhatWasIssuedBeforeTheBrowserMovedToAnotherApplication(string change, bool accessToken) =>
        _scenarios.LosingAccess_EndsWhatWasIssuedBeforeTheBrowserMovedToAnotherApplication(change, accessToken);
    [Theory, InlineData(false), InlineData(true)]
    public Task ReturningToAnApplication_DoesNotReviveWhatWasIssuedBefore(bool accessToken) => _scenarios.ReturningToAnApplication_DoesNotReviveWhatWasIssuedBefore(accessToken);
    [Fact] public Task TheLastSuperAdmin_CannotDeleteTheirOwnAccount() => _scenarios.TheLastSuperAdmin_CannotDeleteTheirOwnAccount();
    [Fact] public Task PasswordChange_EndsTheOtherSessions_AndForgetsTrustedDevices() => _scenarios.PasswordChange_EndsTheOtherSessions_AndForgetsTrustedDevices();
    [Fact] public Task PasswordReset_ForgetsTrustedDevices() => _scenarios.PasswordReset_ForgetsTrustedDevices();
    [Fact] public Task ApplicationProvisioningToken_OnlyDecidesItsOwnAccess_ForSharedUsers() => _scenarios.ApplicationProvisioningToken_OnlyDecidesItsOwnAccess_ForSharedUsers();
    [Fact] public Task ApplicationProvisioningToken_EndsAccessThatComesFromAGroup() => _scenarios.ApplicationProvisioningToken_EndsAccessThatComesFromAGroup();
    [Fact] public Task ProfileRules_DoNotHandOutSystemRolesWithoutASuperAdmin() => _scenarios.ProfileRules_DoNotHandOutSystemRolesWithoutASuperAdmin();
    [Fact] public Task ApplicationProvisioningToken_CannotReachAuthCenterRolesThroughProfileRules() => _scenarios.ApplicationProvisioningToken_CannotReachAuthCenterRolesThroughProfileRules();
    [Fact] public Task SecondFactorFailures_AddUpAcrossSignIns() => _scenarios.SecondFactorFailures_AddUpAcrossSignIns();
    [Fact] public Task SingleUseState_IsTakenOnce_AndLosingTheRaceIsNotAnError() => _scenarios.SingleUseState_IsTakenOnce_AndLosingTheRaceIsNotAnError();
}

/// <summary>The same scenarios on SQL Server, where the queries are translated and the unique indexes decide races.</summary>
public sealed class PrivilegeBoundaryRelationalTests
{
    [RelationalFact]
    public async Task PrivilegeBoundaries_HoldOnSqlServer()
    {
        await using var factory = new SqlServerWebApplicationFactory();
        var scenarios = new PrivilegeBoundaryScenarios(factory, SqlServerWebApplicationFactory.AdminEmail, SqlServerWebApplicationFactory.AdminPassword);
        await scenarios.OAuthRefreshToken_IsNotAFirstPartySession();
        await scenarios.ReusedAuthorizationCode_RevokesTheRefreshTokenItIssued();
        await scenarios.AuthorizationCode_IsWorthlessOnceItsSessionEnded();
        await scenarios.ApplicationProvisioningToken_CannotTakeOverOrDisableAnAdministrator();
        await scenarios.ApplicationProvisioningToken_CannotTakeOverAnAdministratorThroughAGroup();
        await scenarios.Scim_NeverDeactivatesTheLastSuperAdmin();
        await scenarios.ScimRename_KeepsAccessThatWasRevokedOrIsPending(true);
        await scenarios.ScimRename_KeepsAccessThatWasRevokedOrIsPending(false);
        await scenarios.DeletedAccounts_AreGoneForScim();
        await scenarios.ApplicationProvisioningToken_CannotAddMembersToAGroupThatGrantsAuthCenterRoles();
        await scenarios.ScimGroupDelete_LeavesTheGroupToItsOtherApplications_AndEndsMemberSessions();
        await scenarios.Administrator_CannotHandOutSystemRolesThroughGroups();
        await scenarios.ReducingARole_EndsTheSessionsOfThoseWhoHoldIt("remove-permission");
        await scenarios.ReducingARole_EndsTheSessionsOfThoseWhoHoldIt("replace-permissions");
        await scenarios.ReducingARole_EndsTheSessionsOfThoseWhoHoldIt("deactivate-role");
        await scenarios.ReducingARole_EndsTheSessionsOfThoseWhoHoldIt("deactivate-permission");
        foreach (var accessToken in new[] { false, true })
        {
            await scenarios.LosingAccess_EndsWhatWasIssuedBeforeTheBrowserMovedToAnotherApplication("withdraw-access", accessToken);
            await scenarios.LosingAccess_EndsWhatWasIssuedBeforeTheBrowserMovedToAnotherApplication("remove-permission", accessToken);
            await scenarios.LosingAccess_EndsWhatWasIssuedBeforeTheBrowserMovedToAnotherApplication("deactivate-role", accessToken);
            await scenarios.ReturningToAnApplication_DoesNotReviveWhatWasIssuedBefore(accessToken);
        }
        await scenarios.TheLastSuperAdmin_CannotDeleteTheirOwnAccount();
        await scenarios.PasswordChange_EndsTheOtherSessions_AndForgetsTrustedDevices();
        await scenarios.PasswordReset_ForgetsTrustedDevices();
        await scenarios.ApplicationProvisioningToken_OnlyDecidesItsOwnAccess_ForSharedUsers();
        await scenarios.ApplicationProvisioningToken_EndsAccessThatComesFromAGroup();
        await scenarios.ProfileRules_DoNotHandOutSystemRolesWithoutASuperAdmin();
        await scenarios.ApplicationProvisioningToken_CannotReachAuthCenterRolesThroughProfileRules();
        await scenarios.SecondFactorFailures_AddUpAcrossSignIns();
        await scenarios.SingleUseState_IsTakenOnce_AndLosingTheRaceIsNotAnError();
        await scenarios.ParallelSecondFactorGuesses_ShareOneAttemptBudget();
    }
}

internal sealed class PrivilegeBoundaryScenarios(WebApplicationFactory<Program> factory, string adminEmail, string adminPassword)
{
    private const string Redirect = "https://myapp.com/callback";
    private readonly WebApplicationFactory<Program> _factory = factory;

    // --- OAuth grants ---

    public async Task OAuthRefreshToken_IsNotAFirstPartySession()
    {
        var (_, grant) = await SignInThroughClientAsync();
        using var client = _factory.CreateClient();

        var firstParty = await client.PostAsJsonAsync("/api/auth/refresh-token", new RefreshTokenRequest { RefreshToken = grant.Tokens.RefreshToken! });

        Assert.Equal(HttpStatusCode.Unauthorized, firstParty.StatusCode);
        Assert.Equal("INVALID_TOKEN", await ErrorCodeAsync(firstParty));
        // The refused attempt leaves the client's own grant working.
        Assert.Equal(HttpStatusCode.OK, (await RefreshGrantAsync(grant.ClientId, grant.Tokens.RefreshToken!)).StatusCode);
    }

    public async Task ReusedAuthorizationCode_RevokesTheRefreshTokenItIssued()
    {
        var (_, grant) = await SignInThroughClientAsync();

        // Someone who only saw the code cannot sign the user out with it.
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeAsync(grant.ClientId, grant.Code, Pkce().Verifier)).StatusCode);
        var renewed = await RefreshGrantAsync(grant.ClientId, grant.Tokens.RefreshToken!);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        var refreshToken = (await renewed.Content.ReadFromJsonAsync<OAuthTokenResponse>())!.RefreshToken!;

        var replay = await ExchangeAsync(grant.ClientId, grant.Code, grant.Verifier);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

        // RFC 6749 section 4.1.2: a code used twice may have been stolen, so what it issued ends.
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshGrantAsync(grant.ClientId, refreshToken)).StatusCode);
    }

    public async Task AuthorizationCode_IsWorthlessOnceItsSessionEnded()
    {
        using var admin = await SignInAsync();
        var clientId = await CreatePublicClientAsync(admin.Client);
        var (verifier, challenge) = Pkce();
        var code = await AuthorizeAsync(admin.Auth.AccessToken, clientId, challenge);
        var sessionId = new JwtSecurityTokenHandler().ReadJwtToken(admin.Auth.AccessToken).Claims.Single(claim => claim.Type == "sid").Value;
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.DeleteAsync($"/api/auth/sessions/{sessionId}")).StatusCode);

        var exchanged = await ExchangeAsync(clientId, code, verifier);

        Assert.Equal(HttpStatusCode.BadRequest, exchanged.StatusCode);
    }

    // --- Provisioning tokens ---

    public async Task ApplicationProvisioningToken_CannotTakeOverOrDisableAnAdministrator()
    {
        var application = await CreateApplicationAsync();
        var administrator = await CreateUserAsync(application.Id, systemRole: DomainConstants.Roles.Admin);
        using var scim = await CreateScimClientAsync(application.Id);

        var takeover = await PatchAsync(scim, $"Users/{administrator.Id}", new { op = "replace", path = "userName", value = $"attacker-{Guid.NewGuid():N}@example.com" });
        Assert.Equal(HttpStatusCode.BadRequest, takeover.StatusCode);
        Assert.Contains("mutability", await takeover.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(scim, $"Users/{administrator.Id}", new { op = "replace", path = "active", value = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await scim.DeleteAsync($"/scim/v2/Users/{administrator.Id}")).StatusCode);

        var stored = await UserAsync(administrator.Id);
        Assert.Equal(administrator.Email, stored.Email);
        Assert.True(stored.IsActive);
        // Attributes that decide nothing about the account's access still sync.
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(scim, $"Users/{administrator.Id}", new { op = "replace", path = "displayName", value = "Renamed Admin" })).StatusCode);
    }

    public async Task ApplicationProvisioningToken_CannotTakeOverAnAdministratorThroughAGroup()
    {
        var application = await CreateApplicationAsync();
        var member = await CreateUserAsync(application.Id);
        await CreateGroupAsync([application.Id, await AuthCenterIdAsync()], DomainConstants.Roles.Admin, member.Id);
        using var scim = await CreateScimClientAsync(application.Id);

        var takeover = await PatchAsync(scim, $"Users/{member.Id}", new { op = "replace", path = "userName", value = $"attacker-{Guid.NewGuid():N}@example.com" });

        Assert.Equal(HttpStatusCode.BadRequest, takeover.StatusCode);
        Assert.Equal(member.Email, (await UserAsync(member.Id)).Email);
    }

    public async Task Scim_NeverDeactivatesTheLastSuperAdmin()
    {
        var adminId = await DbAsync(db => db.Users.Where(user => user.Email == adminEmail).Select(user => user.Id).SingleAsync());
        using var scim = await CreateScimClientAsync(await AuthCenterIdAsync());

        Assert.Equal(HttpStatusCode.BadRequest, (await scim.DeleteAsync($"/scim/v2/Users/{adminId}")).StatusCode);

        using var admin = await SignInAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.GetAsync("/api/users")).StatusCode);
    }

    public async Task ScimRename_KeepsAccessThatWasRevokedOrIsPending(bool revoked)
    {
        var application = await CreateApplicationAsync();
        var user = await CreateUserAsync(application.Id);
        var revokedAt = revoked ? DateTime.UtcNow : (DateTime?)null;
        await UpdateAccessAsync(user.Id, application.Id, access => { access.IsActive = false; access.RevokedAt = revokedAt; });
        using var scim = await CreateScimClientAsync(application.Id);

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(scim, $"Users/{user.Id}", new { op = "replace", path = "displayName", value = "Renamed" })).StatusCode);

        var access = await AccessAsync(user.Id, application.Id);
        Assert.False(access.IsActive);
        Assert.Equal(revoked, access.RevokedAt is not null);

        // Asking for it explicitly does give the access back.
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(scim, $"Users/{user.Id}", new { op = "replace", path = "active", value = true })).StatusCode);
        Assert.True((await AccessAsync(user.Id, application.Id)).IsActive);
    }

    public async Task DeletedAccounts_AreGoneForScim()
    {
        var application = await CreateApplicationAsync();
        var user = await CreateUserAsync(application.Id);
        using (var scope = _factory.Services.CreateScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<IUserAccessService>().AdminDeleteUserAsync(user.Id)).IsSuccess);
        using var scim = await CreateScimClientAsync(application.Id);

        Assert.Equal(HttpStatusCode.NotFound, (await scim.GetAsync($"/scim/v2/Users/{user.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(scim, $"Users/{user.Id}",
            new { op = "replace", path = "userName", value = user.Email }, new { op = "replace", path = "active", value = (object)true })).StatusCode);

        var stored = await UserAsync(user.Id);
        Assert.False(stored.IsActive);
        Assert.EndsWith("@deleted.invalid", stored.Email);
    }

    public async Task ApplicationProvisioningToken_CannotAddMembersToAGroupThatGrantsAuthCenterRoles()
    {
        var application = await CreateApplicationAsync();
        var outsider = await CreateUserAsync(application.Id);
        var groupId = await CreateGroupAsync([application.Id, await AuthCenterIdAsync()], DomainConstants.Roles.Admin);
        using var scim = await CreateScimClientAsync(application.Id);

        var escalation = await PatchAsync(scim, $"Groups/{groupId}", new { op = "add", path = "members", value = new[] { new { value = outsider.Id } } });

        Assert.Equal(HttpStatusCode.BadRequest, escalation.StatusCode);
        Assert.False(await IsMemberAsync(groupId, outsider.Id));
    }

    public async Task ScimGroupDelete_LeavesTheGroupToItsOtherApplications_AndEndsMemberSessions()
    {
        var application = await CreateApplicationAsync();
        var other = await CreateApplicationAsync();
        var member = await CreateUserAsync(null);
        var groupId = await CreateGroupAsync([application.Id, other.Id], null, member.Id);
        using var client = _factory.CreateClient();
        var session = await LoginAsync(client, member.Email, member.Password, application.Code);
        using var scim = await CreateScimClientAsync(application.Id);

        Assert.Equal(HttpStatusCode.NoContent, (await scim.DeleteAsync($"/scim/v2/Groups/{groupId}")).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        Assert.True((await db.DirectoryGroups.SingleAsync(group => group.Id == groupId)).IsActive);
        Assert.Equal([other.Id], await db.GroupApplicationAssignments.Where(item => item.GroupId == groupId).Select(item => item.ApplicationSystemId).ToListAsync());
        var sessionId = Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(session.AccessToken).Claims.Single(claim => claim.Type == "sid").Value);
        Assert.NotNull((await db.RefreshTokens.SingleAsync(token => token.Id == sessionId)).RevokedAt);
    }

    // --- Administration ---

    public async Task Administrator_CannotHandOutSystemRolesThroughGroups()
    {
        var authCenterId = await AuthCenterIdAsync();
        var administrator = await CreateUserAsync(authCenterId, systemRole: DomainConstants.Roles.Admin);
        var user = await CreateUserAsync(authCenterId);
        var plainGroup = await CreateGroupAsync([authCenterId], null);
        var adminGroup = await CreateGroupAsync([authCenterId], DomainConstants.Roles.Admin);
        var adminRoleId = await RoleIdAsync(DomainConstants.Roles.Admin);
        using var client = _factory.CreateClient();
        var auth = await LoginAsync(client, administrator.Email, administrator.Password, DomainConstants.SystemCodes.AuthCenter);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        // Assigned directly, a system role needs a SuperAdmin; a group is no way around it.
        var assigned = await client.PostAsync($"/api/groups/{plainGroup}/roles/{adminRoleId}", null);
        Assert.Equal("SYSTEM_ROLE_ASSIGNMENT_FORBIDDEN", await ErrorCodeAsync(assigned));
        var replaced = await client.PutAsJsonAsync($"/api/groups/{plainGroup}/access", new { ApplicationSystemIds = new[] { authCenterId }, RoleIds = new[] { adminRoleId } });
        Assert.Equal("SYSTEM_ROLE_ASSIGNMENT_FORBIDDEN", await ErrorCodeAsync(replaced));
        var joined = await client.PostAsync($"/api/groups/{adminGroup}/members/{user.Id}", null);
        Assert.Equal("SYSTEM_ROLE_ASSIGNMENT_FORBIDDEN", await ErrorCodeAsync(joined));

        // A profile rule adds members too.
        var attributeId = await DbAsync(async db =>
        {
            var attribute = new UserProfileAttributeDefinition { Id = Guid.NewGuid(), Key = $"level-{Guid.NewGuid():N}"[..20], DisplayName = "Level", DataType = ProfileAttributeDataType.String, IsActive = true, CreatedAt = DateTime.UtcNow };
            db.UserProfileAttributeDefinitions.Add(attribute);
            await db.SaveChangesAsync();
            return attribute.Id;
        });
        object Rule(Guid groupId) => new { DirectoryGroupId = groupId, ProfileAttributeDefinitionId = attributeId, Operator = "equals", ExpectedValue = "gold" };
        Assert.Equal("SYSTEM_ROLE_ASSIGNMENT_FORBIDDEN", await ErrorCodeAsync(await client.PostAsJsonAsync("/api/lifecycle/group-rules", Rule(adminGroup))));
        // And so does bringing the group back.
        await DbAsync(async db => { (await db.DirectoryGroups.SingleAsync(group => group.Id == adminGroup)).IsActive = false; return await db.SaveChangesAsync(); });
        Assert.Equal("SYSTEM_ROLE_ASSIGNMENT_FORBIDDEN", await ErrorCodeAsync(await client.PatchAsync($"/api/groups/{adminGroup}/activate", null)));

        Assert.False(await IsMemberAsync(adminGroup, user.Id));
        // Ordinary groups stay the administrator's to manage.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/groups/{plainGroup}/members/{user.Id}", null)).StatusCode);
    }

    public async Task ReducingARole_EndsTheSessionsOfThoseWhoHoldIt(string change)
    {
        var application = await CreateApplicationAsync();
        var direct = await CreateUserAsync(application.Id);
        var viaGroup = await CreateUserAsync(null);
        var bystander = await CreateUserAsync(application.Id);
        var (roleId, permissionId) = await CreateRoleAsync(application.Id, direct.Id);
        await CreateGroupAsync([application.Id], null, viaGroup.Id, roleId);
        var sessions = new Dictionary<string, AuthResponse>();
        foreach (var account in new[] { direct, viaGroup, bystander })
        {
            using var client = _factory.CreateClient();
            sessions[account.Email] = await LoginAsync(client, account.Email, account.Password, application.Code);
        }
        using var admin = await SignInAsync();

        var response = change switch
        {
            "remove-permission" => await admin.Client.DeleteAsync($"/api/roles/{roleId}/permissions/{permissionId}"),
            "replace-permissions" => await admin.Client.PutAsJsonAsync($"/api/roles/{roleId}/permissions", new { PermissionIds = Array.Empty<Guid>() }),
            "deactivate-role" => await admin.Client.PatchAsync($"/api/roles/{roleId}/deactivate", null),
            _ => await admin.Client.PatchAsync($"/api/permissions/{permissionId}/deactivate", null)
        };
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        Assert.False(await RefreshesAsync(sessions[direct.Email]));
        Assert.False(await RefreshesAsync(sessions[viaGroup.Email]));
        Assert.True(await RefreshesAsync(sessions[bystander.Email]));
    }

    /// <summary>
    /// Single sign-on keeps one session per browser, which follows the person from one application to
    /// the next. What the first application's sign-in issued must still end with the access to it.
    /// </summary>
    public async Task LosingAccess_EndsWhatWasIssuedBeforeTheBrowserMovedToAnotherApplication(string change, bool accessToken)
    {
        var application = await CreateApplicationAsync();
        var (user, roleId, permissionId) = await CreateUserReaderAsync(application.Id);
        var console = await HostedLoginAsync(user, DomainConstants.SystemCodes.AuthCenter);
        var kept = await CredentialAsync(console, accessToken);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(kept, "/api/users"));

        var other = await HostedLoginAsync(user, application.Code, console);
        Assert.Equal(console.SessionId, other.SessionId);
        await ReduceAsync(change, user.Id, roleId, permissionId);

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(kept, "/api/users"));
        // The other application's sign-in, on the same session, is not affected.
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(await CredentialAsync(other, accessToken: false), "/ui-api/session"));
    }

    public async Task ReturningToAnApplication_DoesNotReviveWhatWasIssuedBefore(bool accessToken)
    {
        var application = await CreateApplicationAsync();
        var (user, roleId, permissionId) = await CreateUserReaderAsync(application.Id);
        var console = await HostedLoginAsync(user, DomainConstants.SystemCodes.AuthCenter);
        var kept = await CredentialAsync(console, accessToken);
        var other = await HostedLoginAsync(user, application.Code, console);
        await ReduceAsync("deactivate-role", user.Id, roleId, permissionId);
        // Credentials say when they were issued in whole seconds.
        await Task.Delay(1100);

        // Without the role the person may still sign in to the console: the session is the console's again.
        var again = await HostedLoginAsync(user, DomainConstants.SystemCodes.AuthCenter, other);

        Assert.Equal(console.SessionId, again.SessionId);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(kept, "/api/users"));
        var current = await CredentialAsync(again, accessToken);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(current, "/api/auth/sessions"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(current, "/api/users"));
    }

    public async Task TheLastSuperAdmin_CannotDeleteTheirOwnAccount()
    {
        using var admin = await SignInAsync();

        var response = await admin.Client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/auth/account")
        {
            Content = JsonContent.Create(new DeleteAccountRequest { Password = adminPassword, ConfirmDeletion = true })
        });

        Assert.Equal("LAST_SUPER_ADMIN", await ErrorCodeAsync(response));
        using var again = await SignInAsync();
        Assert.False(string.IsNullOrEmpty(again.Auth.AccessToken));
    }

    // --- Single-use state under concurrency ---

    public async Task SingleUseState_IsTakenOnce_AndLosingTheRaceIsNotAnError()
    {
        for (var round = 0; round < 20; round++)
        {
            var key = Guid.NewGuid().ToString("N");
            using (var scope = _factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<ITransientStateStore>().SetAsync("race", key, "value", DateTime.UtcNow.AddMinutes(5));

            var taken = await RaceAsync(16, store => store.TakeAsync("race", key));

            Assert.Single(taken, value => value == "value");
            Assert.Equal(15, taken.Count(value => value is null));
        }
    }

    public async Task ParallelSecondFactorGuesses_ShareOneAttemptBudget()
    {
        var user = await CreateUserAsync(await AuthCenterIdAsync());
        string pending;
        using (var scope = _factory.Services.CreateScope())
            pending = scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateMfaPendingToken(user.Id, DomainConstants.SystemCodes.AuthCenter);

        using var start = new Barrier(24);
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Factory.StartNew(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthService>();
            start.SignalAndWait();
            return (await auth.VerifyMfaAsync(new VerifyMfaRequest { MfaPendingToken = pending, BackupCode = "WRONG-CODE" }, null, null)).ErrorCode;
        }, TaskCreationOptions.LongRunning).Unwrap()));

        Assert.Equal(5, results.Count(code => code == "INVALID_MFA_CODE"));
        Assert.Equal(19, results.Count(code => code == "TOKEN_ALREADY_USED"));
    }

    // --- Account ---

    public async Task PasswordChange_EndsTheOtherSessions_AndForgetsTrustedDevices()
    {
        var user = await CreateUserAsync(await AuthCenterIdAsync());
        using var client = _factory.CreateClient();
        var current = await LoginAsync(client, user.Email, user.Password, DomainConstants.SystemCodes.AuthCenter);
        var other = await LoginAsync(client, user.Email, user.Password, DomainConstants.SystemCodes.AuthCenter);
        await TrustDeviceAsync(user.Id);
        var ownGrant = await AddGrantAsync(user.Id, SessionId(current));
        var otherGrant = await AddGrantAsync(user.Id, SessionId(other));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);

        var changed = await client.PostAsJsonAsync("/api/auth/change-password", new ChangePasswordRequest { CurrentPassword = user.Password, NewPassword = TestSecretGenerator.CreatePassword() });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

        // Whoever else knew the old password is out, with the applications they had signed in to.
        Assert.False(await RefreshesAsync(other));
        Assert.True(await IsRevokedAsync(otherGrant));
        Assert.Equal(0, await DbAsync(db => db.UserTrustedDevices.CountAsync(device => device.UserId == user.Id)));
        // The person changing it stays where they are.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/sessions")).StatusCode);
        Assert.False(await IsRevokedAsync(ownGrant));
        Assert.True(await RefreshesAsync(current));
    }

    public async Task PasswordReset_ForgetsTrustedDevices()
    {
        var user = await CreateUserAsync(await AuthCenterIdAsync());
        await TrustDeviceAsync(user.Id);
        string token;
        using (var scope = _factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            token = await users.GeneratePasswordResetTokenAsync((await users.FindByIdAsync(user.Id.ToString()))!);
        }
        using var client = _factory.CreateClient();

        var reset = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = user.Email, Token = token, NewPassword = TestSecretGenerator.CreatePassword() });

        Assert.True(reset.IsSuccessStatusCode, await reset.Content.ReadAsStringAsync());
        Assert.Equal(0, await DbAsync(db => db.UserTrustedDevices.CountAsync(device => device.UserId == user.Id)));
    }

    public async Task SecondFactorFailures_AddUpAcrossSignIns()
    {
        var user = await CreateUserAsync(await AuthCenterIdAsync());
        const string backupCode = "0123456789";
        await DbAsync(async db =>
        {
            db.UserMfaCredentials.Add(new UserMfaCredential
            {
                Id = Guid.NewGuid(), UserId = user.Id, IsEnabled = true, CreatedAt = DateTime.UtcNow, EnabledAt = DateTime.UtcNow,
                HashedBackupCodes = JsonSerializer.Serialize(new[] { Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(backupCode))) })
            });
            return await db.SaveChangesAsync();
        });

        // A success in between starts the count again: only failures in a row lock.
        for (var attempt = 0; attempt < 4; attempt++)
            Assert.Equal("INVALID_MFA_CODE", await GuessAsync(NewPending(user.Id), "WRONG-CODE"));
        Assert.Null(await GuessAsync(NewPending(user.Id), backupCode));

        // Signing in again with the password gives a new pending sign-in, not ten new guesses.
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal("INVALID_MFA_CODE", await GuessAsync(NewPending(user.Id), "WRONG-CODE"));
        Assert.Equal("ACCOUNT_LOCKED", await GuessAsync(NewPending(user.Id), "WRONG-CODE"));

        // Another account is not affected.
        var bystander = await CreateUserAsync(await AuthCenterIdAsync());
        Assert.Equal("INVALID_MFA_CODE", await GuessAsync(NewPending(bystander.Id), "WRONG-CODE"));
    }

    // --- Users several applications share ---

    public async Task ApplicationProvisioningToken_OnlyDecidesItsOwnAccess_ForSharedUsers()
    {
        var application = await CreateApplicationAsync();
        var other = await CreateApplicationAsync();
        var user = await CreateUserAsync(application.Id);
        await AddAccessAsync(user.Id, other.Id);
        using var client = _factory.CreateClient();
        var here = await LoginAsync(client, user.Email, user.Password, application.Code);
        var elsewhere = await LoginAsync(client, user.Email, user.Password, other.Code);
        using var scim = await CreateScimClientAsync(application.Id);

        // The email signs the user in everywhere, so one application's token cannot take it.
        var renamed = await PatchAsync(scim, $"Users/{user.Id}", new { op = "replace", path = "userName", value = $"attacker-{Guid.NewGuid():N}@example.com" });
        Assert.Equal(HttpStatusCode.BadRequest, renamed.StatusCode);
        Assert.Contains("mutability", await renamed.Content.ReadAsStringAsync());
        Assert.Equal(user.Email, (await UserAsync(user.Id)).Email);

        var deactivated = await PatchAsync(scim, $"Users/{user.Id}", new { op = "replace", path = "active", value = false });
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        Assert.False(JsonDocument.Parse(await deactivated.Content.ReadAsStringAsync()).RootElement.GetProperty("active").GetBoolean());
        Assert.True((await UserAsync(user.Id)).IsActive);
        Assert.False((await AccessAsync(user.Id, application.Id)).IsActive);
        Assert.True((await AccessAsync(user.Id, other.Id)).IsActive);
        Assert.False(await RefreshesAsync(here));
        Assert.True(await RefreshesAsync(elsewhere));

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(scim, $"Users/{user.Id}", new { op = "replace", path = "active", value = true })).StatusCode);
        Assert.True((await AccessAsync(user.Id, application.Id)).IsActive);

        // An account an administrator disabled stays disabled.
        await DbAsync(async db => { (await db.Users.SingleAsync(item => item.Id == user.Id)).IsActive = false; return await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(scim, $"Users/{user.Id}", new { op = "replace", path = "active", value = true })).StatusCode);
        Assert.False((await UserAsync(user.Id)).IsActive);

        // AuthCenter's own tokens manage the account itself.
        await AddAccessAsync(user.Id, await AuthCenterIdAsync());
        using var directory = await CreateScimClientAsync(await AuthCenterIdAsync());
        var newEmail = $"renamed-{Guid.NewGuid():N}@example.com";
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(directory, $"Users/{user.Id}",
            new { op = "replace", path = "active", value = (object)true }, new { op = "replace", path = "userName", value = newEmail })).StatusCode);
        Assert.True((await UserAsync(user.Id)).IsActive);
        Assert.Equal(newEmail, (await UserAsync(user.Id)).Email);
    }

    public async Task ApplicationProvisioningToken_EndsAccessThatComesFromAGroup()
    {
        var application = await CreateApplicationAsync();
        var other = await CreateApplicationAsync();
        var user = await CreateUserAsync(application.Id);
        await AddAccessAsync(user.Id, other.Id);
        var groupId = await CreateGroupAsync([application.Id], null, user.Id);
        using var scim = await CreateScimClientAsync(application.Id);

        Assert.Equal(HttpStatusCode.NoContent, (await scim.DeleteAsync($"/scim/v2/Users/{user.Id}")).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var access = scope.ServiceProvider.GetRequiredService<IUserAccessService>();
            Assert.False(await access.HasActiveAccessAsync(user.Id, application.Id));
            Assert.True(await access.HasActiveAccessAsync(user.Id, other.Id));
        }
        Assert.False(await IsMemberAsync(groupId, user.Id));

        // A profile rule would bring the member back, so the answer is not a success.
        var ruled = await CreateUserAsync(application.Id);
        await AddAccessAsync(ruled.Id, other.Id);
        var (attributeId, _) = await CreateAttributeAsync();
        var ruleGroup = await CreateGroupAsync([application.Id], null, ruled.Id);
        await AddRuleAsync(ruleGroup, attributeId);
        Assert.Equal(HttpStatusCode.BadRequest, (await scim.DeleteAsync($"/scim/v2/Users/{ruled.Id}")).StatusCode);
        Assert.True((await AccessAsync(ruled.Id, application.Id)).IsActive);
    }

    // --- Profile rules ---

    public async Task ProfileRules_DoNotHandOutSystemRolesWithoutASuperAdmin()
    {
        var authCenterId = await AuthCenterIdAsync();
        var administrator = await CreateUserAsync(authCenterId, systemRole: DomainConstants.Roles.Admin);
        var user = await CreateUserAsync(authCenterId);
        var adminGroup = await CreateGroupAsync([authCenterId], DomainConstants.Roles.Admin);
        var plainGroup = await CreateGroupAsync([authCenterId], null);
        var (attributeId, key) = await CreateAttributeAsync();
        await AddRuleAsync(adminGroup, attributeId);
        await AddRuleAsync(plainGroup, attributeId);
        using var client = _factory.CreateClient();
        var auth = await LoginAsync(client, administrator.Email, administrator.Password, DomainConstants.SystemCodes.AuthCenter);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        object profile = new { Attributes = new Dictionary<string, string> { [key] = "gold" } };

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/users/{user.Id}/profile", profile)).StatusCode);

        Assert.False(await IsMemberAsync(adminGroup, user.Id));
        Assert.True(await IsMemberAsync(plainGroup, user.Id));
        Assert.True(await DbAsync(db => db.AuditLogs.AnyAsync(log => log.Action == "DYNAMIC_GROUP_MEMBERSHIP_WITHHELD" && log.EntityId == adminGroup.ToString())));

        // A SuperAdmin may give the role, so the rule applies when they save the profile.
        using var superAdmin = await SignInAsync();
        Assert.Equal(HttpStatusCode.OK, (await superAdmin.Client.PutAsJsonAsync($"/api/users/{user.Id}/profile", profile)).StatusCode);
        Assert.True(await IsMemberAsync(adminGroup, user.Id));

        // Losing the attribute always takes the role away.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/users/{user.Id}/profile", new { Attributes = new Dictionary<string, string> { [key] = "silver" } })).StatusCode);
        Assert.False(await IsMemberAsync(adminGroup, user.Id));
    }

    public async Task ApplicationProvisioningToken_CannotReachAuthCenterRolesThroughProfileRules()
    {
        var authCenterId = await AuthCenterIdAsync();
        var application = await CreateApplicationAsync();
        var user = await CreateUserAsync(application.Id);
        await AddAccessAsync(user.Id, authCenterId);
        var (roleId, _) = await CreateRoleAsync(authCenterId, (await CreateUserAsync(authCenterId)).Id);
        var systemGroup = await CreateGroupAsync([authCenterId], DomainConstants.Roles.Admin);
        var customGroup = await CreateGroupAsync([authCenterId], null, roleId: roleId);
        var (attributeId, _) = await CreateAttributeAsync();
        await AddRuleAsync(systemGroup, attributeId);
        await AddRuleAsync(customGroup, attributeId);
        foreach (var target in new[] { application.Id, authCenterId })
            await DbAsync(async db =>
            {
                db.ProfileMappings.Add(new ProfileMapping { Id = Guid.NewGuid(), ApplicationSystemId = target, SourceSystem = "SCIM", SourcePath = "title", TargetAttributeDefinitionId = attributeId, IsActive = true, CreatedAt = DateTime.UtcNow });
                return await db.SaveChangesAsync();
            });
        using var scim = await CreateScimClientAsync(application.Id);

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(scim, $"Users/{user.Id}", new { op = "replace", path = "title", value = "gold" })).StatusCode);
        Assert.False(await IsMemberAsync(systemGroup, user.Id));
        Assert.False(await IsMemberAsync(customGroup, user.Id));

        // A token of AuthCenter itself may manage those groups directly, and so through their rules.
        using var directory = await CreateScimClientAsync(authCenterId);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(directory, $"Users/{user.Id}", new { op = "replace", path = "title", value = "gold" })).StatusCode);
        Assert.True(await IsMemberAsync(systemGroup, user.Id));
        Assert.True(await IsMemberAsync(customGroup, user.Id));
    }

    // --- Helpers ---

    private sealed record Account(Guid Id, string Email, string Password);
    private sealed record Grant(string ClientId, string Code, string Verifier, OAuthTokenResponse Tokens);

    private sealed record SignedIn(HttpClient Client, AuthResponse Auth) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    private async Task<string?[]> RaceAsync(int contenders, Func<ITransientStateStore, Task<string?>> action)
    {
        using var start = new Barrier(contenders);
        return await Task.WhenAll(Enumerable.Range(0, contenders).Select(_ => Task.Factory.StartNew(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITransientStateStore>();
            start.SignalAndWait();
            return await action(store);
        }, TaskCreationOptions.LongRunning).Unwrap()));
    }

    private async Task<SignedIn> SignInAsync()
    {
        var client = _factory.CreateClient();
        var auth = await LoginAsync(client, adminEmail, adminPassword, DomainConstants.SystemCodes.AuthCenter);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return new SignedIn(client, auth);
    }

    /// <summary>A sign-in on the hosted login, as one browser holds it at that moment.</summary>
    private sealed record BrowserSession(string Cookies, string Csrf, Guid SessionId, AuthenticatedUserDto User);

    private HttpClient CreateHostedClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });

    /// <summary>Signs in on the hosted login, in the browser that holds <paramref name="browser"/> if given.</summary>
    private async Task<BrowserSession> HostedLoginAsync(Account account, string applicationCode, BrowserSession? browser = null)
    {
        using var client = CreateHostedClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ui-api/session/login")
        {
            Content = JsonContent.Create(new LoginRequest { Email = account.Email, Password = account.Password, ApplicationCode = applicationCode })
        };
        if (browser is not null)
        {
            request.Headers.Add("Cookie", browser.Cookies);
            request.Headers.Add("X-AuthCenter-CSRF", browser.Csrf);
        }
        var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var data = (await response.Content.ReadFromJsonAsync<ApiResponse<JsonElement>>())!.Data;
        var cookies = string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(cookie => cookie.Split(';')[0]));

        using var current = new HttpRequestMessage(HttpMethod.Get, "/ui-api/session");
        current.Headers.Add("Cookie", cookies);
        var session = (await (await client.SendAsync(current)).Content.ReadFromJsonAsync<ApiResponse<JsonElement>>())!.Data;
        return new BrowserSession(cookies, data.GetProperty("csrfToken").GetString()!, session.GetProperty("sessionId").GetGuid(),
            session.GetProperty("user").Deserialize<AuthenticatedUserDto>(JsonSerializerOptions.Web)!);
    }

    /// <summary>
    /// The header that presents a sign-in: its cookie, or the first-party access token issued with it.
    /// The hosted login keeps that token to itself, so the same one is issued again here.
    /// </summary>
    private async Task<(string Name, string Value)> CredentialAsync(BrowserSession session, bool accessToken)
    {
        if (!accessToken)
            return ("Cookie", session.Cookies);
        var user = await UserAsync(session.User.Id);
        using var scope = _factory.Services.CreateScope();
        return ("Authorization", "Bearer " + scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateAccessToken(
            user, [.. session.User.Roles], [.. session.User.Permissions], [.. session.User.Applications], session.SessionId));
    }

    private async Task<HttpStatusCode> StatusAsync((string Name, string Value) credential, string path)
    {
        using var client = CreateHostedClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(credential.Name, credential.Value);
        return (await client.SendAsync(request)).StatusCode;
    }

    /// <summary>Someone with access to an application and to the console, where a role lets them read users.</summary>
    private async Task<(Account User, Guid RoleId, Guid PermissionId)> CreateUserReaderAsync(Guid applicationId)
    {
        var authCenterId = await AuthCenterIdAsync();
        var user = await CreateUserAsync(authCenterId);
        await AddAccessAsync(user.Id, applicationId);
        var (roleId, _) = await CreateRoleAsync(authCenterId, user.Id);
        var permissionId = await DbAsync(async db =>
        {
            var id = await db.Permissions.Where(permission => permission.Code == DomainConstants.Permissions.UsersRead).Select(permission => permission.Id).SingleAsync();
            db.RolePermissions.Add(new RolePermission { RoleId = roleId, PermissionId = id, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return id;
        });
        return (user, roleId, permissionId);
    }

    /// <summary>An administrator takes away the access to the console, or what a role gives there.</summary>
    private async Task ReduceAsync(string change, Guid userId, Guid roleId, Guid permissionId)
    {
        using var admin = await SignInAsync();
        var response = change switch
        {
            "withdraw-access" => await admin.Client.DeleteAsync($"/api/users/{userId}/applications/{await AuthCenterIdAsync()}"),
            "remove-permission" => await admin.Client.DeleteAsync($"/api/roles/{roleId}/permissions/{permissionId}"),
            _ => await admin.Client.PatchAsync($"/api/roles/{roleId}/deactivate", null)
        };
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<AuthResponse> LoginAsync(HttpClient client, string email, string password, string applicationCode)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = email, Password = password, ApplicationCode = applicationCode });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!;
    }

    private async Task<bool> RefreshesAsync(AuthResponse session)
    {
        using var client = _factory.CreateClient();
        return (await client.PostAsJsonAsync("/api/auth/refresh-token", new RefreshTokenRequest { RefreshToken = session.RefreshToken })).IsSuccessStatusCode;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ApiResponse<object>>())?.ErrorCode;

    private async Task<(AuthResponse Session, Grant Grant)> SignInThroughClientAsync()
    {
        using var admin = await SignInAsync();
        var clientId = await CreatePublicClientAsync(admin.Client);
        var (verifier, challenge) = Pkce();
        var code = await AuthorizeAsync(admin.Auth.AccessToken, clientId, challenge);
        var response = await ExchangeAsync(clientId, code, verifier);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (admin.Auth, new Grant(clientId, code, verifier, (await response.Content.ReadFromJsonAsync<OAuthTokenResponse>())!));
    }

    private async Task<string> CreatePublicClientAsync(HttpClient admin)
    {
        var clientId = $"pb-{Guid.NewGuid():N}"[..20];
        var response = await admin.PostAsJsonAsync("/api/oauth/clients", new CreateOAuthClientRequest
        {
            ApplicationSystemId = await AuthCenterIdAsync(),
            ClientId = clientId,
            DisplayName = "Boundary client",
            ClientType = (int)OAuthClientType.Public,
            RedirectUris = [Redirect],
            AllowedScopes = ["openid", "offline_access"],
            GrantTypes = ["authorization_code", "refresh_token"],
            LoginUrl = "https://myapp.com/login",
            RequirePkce = true
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return clientId;
    }

    private async Task<string> AuthorizeAsync(string accessToken, string clientId, string challenge)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var started = await client.GetAsync($"/oauth/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&scope=openid+offline_access&code_challenge={challenge}&code_challenge_method=S256&state={Guid.NewGuid():N}&nonce={Guid.NewGuid():N}");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var completed = await client.PostAsJsonAsync("/oauth/authorize/complete", new CompleteAuthorizationRequest
        {
            InteractionId = QueryValue(started.Headers.Location!, "interaction_id"),
            Consent = true
        });
        Assert.Equal(HttpStatusCode.Redirect, completed.StatusCode);
        return QueryValue(completed.Headers.Location!, "code");
    }

    private Task<HttpResponseMessage> ExchangeAsync(string clientId, string code, string verifier) => TokenAsync(new()
    {
        ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect, ["client_id"] = clientId, ["code_verifier"] = verifier
    });

    private Task<HttpResponseMessage> RefreshGrantAsync(string clientId, string refreshToken) => TokenAsync(new()
    {
        ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = clientId
    });

    private async Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> values)
    {
        using var client = _factory.CreateClient();
        return await client.PostAsync("/oauth/token", new FormUrlEncodedContent(values));
    }

    private static string QueryValue(Uri location, string name)
    {
        var absolute = location.IsAbsoluteUri ? location : new Uri(new Uri("https://localhost"), location);
        return System.Web.HttpUtility.ParseQueryString(absolute.Query)[name] ?? throw new InvalidOperationException($"{name} is missing in {location}.");
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<HttpClient> CreateScimClientAsync(Guid applicationId)
    {
        using var admin = await SignInAsync();
        var response = await admin.Client.PostAsJsonAsync("/api/provisioning-tokens", new CreateProvisioningTokenRequest
        {
            ApplicationSystemId = applicationId,
            Name = $"boundary-{Guid.NewGuid():N}"[..20],
            Scopes = ["scim.users.read", "scim.users.write", "scim.groups.read", "scim.groups.write"],
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var token = (await response.Content.ReadFromJsonAsync<ApiResponse<ProvisioningTokenResponse>>())!.Data!;
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return client;
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient scim, string path, params object[] operations) =>
        scim.PatchAsync($"/scim/v2/{path}", new StringContent(
            JsonSerializer.Serialize(new { schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" }, Operations = operations }),
            Encoding.UTF8, "application/scim+json"));

    private async Task<T> DbAsync<T>(Func<AuthCenterDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());
    }

    private Task<Guid> AuthCenterIdAsync() =>
        DbAsync(db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter).Select(item => item.Id).SingleAsync());

    private Task<Guid> RoleIdAsync(string systemRole) =>
        DbAsync(db => db.Roles.Where(role => role.IsSystemRole && role.DisplayName == systemRole).Select(role => role.Id).SingleAsync());

    private Task<ApplicationUser> UserAsync(Guid id) => DbAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(user => user.Id == id));

    private Task<UserApplicationAccess> AccessAsync(Guid userId, Guid applicationId) =>
        DbAsync(db => db.UserApplicationAccesses.AsNoTracking().SingleAsync(access => access.UserId == userId && access.ApplicationSystemId == applicationId));

    private Task<bool> IsMemberAsync(Guid groupId, Guid userId) =>
        DbAsync(db => db.UserGroupMemberships.AnyAsync(item => item.GroupId == groupId && item.UserId == userId));

    private static Guid SessionId(AuthResponse session) =>
        Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(session.AccessToken).Claims.Single(claim => claim.Type == "sid").Value);

    private Task TrustDeviceAsync(Guid userId) => DbAsync(async db =>
    {
        db.UserTrustedDevices.Add(new UserTrustedDevice { Id = Guid.NewGuid(), UserId = userId, TokenHash = Guid.NewGuid().ToString("N"), DeviceName = "Boundary", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(30) });
        return await db.SaveChangesAsync();
    });

    private Task<Guid> AddGrantAsync(Guid userId, Guid sessionId) => DbAsync(async db =>
    {
        var grant = new RefreshToken { Id = Guid.NewGuid(), UserId = userId, ApplicationCode = DomainConstants.SystemCodes.AuthCenter, TokenHash = Guid.NewGuid().ToString("N"), OAuthClientId = "boundary", SessionId = sessionId, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1) };
        db.RefreshTokens.Add(grant);
        await db.SaveChangesAsync();
        return grant.Id;
    });

    private Task<bool> IsRevokedAsync(Guid tokenId) => DbAsync(db => db.RefreshTokens.AnyAsync(token => token.Id == tokenId && token.RevokedAt != null));

    private string NewPending(Guid userId)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateMfaPendingToken(userId, DomainConstants.SystemCodes.AuthCenter);
    }

    private async Task<string?> GuessAsync(string pending, string backupCode)
    {
        using var scope = _factory.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IAuthService>().VerifyMfaAsync(new VerifyMfaRequest { MfaPendingToken = pending, BackupCode = backupCode }, null, null);
        return result.IsSuccess ? null : result.ErrorCode;
    }

    private Task AddAccessAsync(Guid userId, Guid applicationId) => DbAsync(async db =>
    {
        db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = userId, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = DateTime.UtcNow });
        return await db.SaveChangesAsync();
    });

    private Task<(Guid Id, string Key)> CreateAttributeAsync() => DbAsync(async db =>
    {
        var attribute = new UserProfileAttributeDefinition { Id = Guid.NewGuid(), Key = $"level-{Guid.NewGuid():N}"[..20], DisplayName = "Level", DataType = ProfileAttributeDataType.String, IsActive = true, CreatedAt = DateTime.UtcNow };
        db.UserProfileAttributeDefinitions.Add(attribute);
        await db.SaveChangesAsync();
        return (attribute.Id, attribute.Key);
    });

    private Task AddRuleAsync(Guid groupId, Guid attributeId) => DbAsync(async db =>
    {
        db.DynamicGroupRules.Add(new DynamicGroupRule { Id = Guid.NewGuid(), DirectoryGroupId = groupId, ProfileAttributeDefinitionId = attributeId, Operator = "eq", ExpectedValueJson = "\"gold\"", IsActive = true, CreatedAt = DateTime.UtcNow });
        return await db.SaveChangesAsync();
    });

    private Task UpdateAccessAsync(Guid userId, Guid applicationId, Action<UserApplicationAccess> change) => DbAsync(async db =>
    {
        change(await db.UserApplicationAccesses.SingleAsync(access => access.UserId == userId && access.ApplicationSystemId == applicationId));
        return await db.SaveChangesAsync();
    });

    private Task<ApplicationSystem> CreateApplicationAsync() => DbAsync(async db =>
    {
        var code = $"PB{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        var application = new ApplicationSystem
        {
            Id = Guid.NewGuid(), Code = code, Name = code, IsActive = true, CreatedAt = DateTime.UtcNow,
            RegistrationSettings = new ApplicationRegistrationSettings
            {
                Id = Guid.NewGuid(), RegistrationMode = ApplicationRegistrationMode.InviteOnly, AllowPasswordLogin = true, CreatedAt = DateTime.UtcNow
            }
        };
        db.ApplicationSystems.Add(application);
        await db.SaveChangesAsync();
        return application;
    });

    private async Task<Account> CreateUserAsync(Guid? applicationId, string? systemRole = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"boundary-{Guid.NewGuid():N}@example.com";
        var password = TestSecretGenerator.CreatePassword();
        var user = new ApplicationUser { Id = Guid.NewGuid(), FullName = "Boundary User", Email = email, UserName = email, EmailConfirmed = true, HasLocalPassword = true, IsActive = true, CreatedAt = DateTime.UtcNow };
        Assert.True((await users.CreateAsync(user, password)).Succeeded);
        var applications = new HashSet<Guid>();
        if (applicationId is { } id)
            applications.Add(id);
        if (systemRole is not null)
        {
            applications.Add(await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter).Select(item => item.Id).SingleAsync());
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = await db.Roles.Where(role => role.IsSystemRole && role.DisplayName == systemRole).Select(role => role.Id).SingleAsync() });
        }
        foreach (var application in applications)
            db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = user.Id, ApplicationSystemId = application, IsActive = true, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return new Account(user.Id, email, password);
    }

    private Task<(Guid RoleId, Guid PermissionId)> CreateRoleAsync(Guid applicationId, Guid holderId) => DbAsync(async db =>
    {
        var name = $"ROLE_{Guid.NewGuid():N}";
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = name, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = DateTime.UtcNow };
        var permission = new Permission { Id = Guid.NewGuid(), ApplicationSystemId = applicationId, Code = $"P_{Guid.NewGuid():N}".ToUpperInvariant(), Name = "Permission", IsActive = true, CreatedAt = DateTime.UtcNow };
        db.Roles.Add(role);
        db.Permissions.Add(permission);
        db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = permission.Id, CreatedAt = DateTime.UtcNow });
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = holderId, RoleId = role.Id });
        await db.SaveChangesAsync();
        return (role.Id, permission.Id);
    });

    private async Task<Guid> CreateGroupAsync(IReadOnlyList<Guid> applicationIds, string? systemRole, Guid? memberId = null, Guid? roleId = null)
    {
        if (systemRole is not null)
            roleId = await RoleIdAsync(systemRole);
        return await DbAsync(async db =>
        {
            var name = $"Group {Guid.NewGuid():N}";
            var group = new DirectoryGroup { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = true, CreatedAt = DateTime.UtcNow };
            db.DirectoryGroups.Add(group);
            foreach (var applicationId in applicationIds)
                db.GroupApplicationAssignments.Add(new GroupApplicationAssignment { GroupId = group.Id, ApplicationSystemId = applicationId, CreatedAt = DateTime.UtcNow });
            if (roleId is { } role)
                db.GroupRoleAssignments.Add(new GroupRoleAssignment { GroupId = group.Id, RoleId = role, CreatedAt = DateTime.UtcNow });
            if (memberId is { } member)
                db.UserGroupMemberships.Add(new UserGroupMembership { GroupId = group.Id, UserId = member, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return group.Id;
        });
    }
}
