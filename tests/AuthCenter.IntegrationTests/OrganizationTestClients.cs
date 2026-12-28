using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

public sealed record OrganizationPerson(Guid Id, string FullName, string Email, string Password);

/// <summary>People, organizations and panel sessions for the organization tests, written straight to the database.</summary>
internal static class OrganizationTestClients
{
    /// <summary>An account with a password and no access to any application yet.</summary>
    public static async Task<OrganizationPerson> CreatePersonAsync(WebApplicationFactory<Program> factory, bool emailConfirmed = true)
    {
        var person = new OrganizationPerson(Guid.NewGuid(), $"Person {Guid.NewGuid():N}", $"person-{Guid.NewGuid():N}@example.com", TestSecretGenerator.CreatePassword());
        await using var scope = factory.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(new ApplicationUser
        {
            Id = person.Id,
            FullName = person.FullName,
            Email = person.Email,
            UserName = person.Email,
            EmailConfirmed = emailConfirmed,
            HasLocalPassword = true,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        }, person.Password);
        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(error => error.Description)));
        return person;
    }

    /// <summary>An active organization with these members.</summary>
    public static Task<Guid> CreateOrganizationAsync(
        WebApplicationFactory<Program> factory,
        OrganizationPerson administrator,
        params (OrganizationPerson Person, OrganizationMemberRole Role)[] members) => InDatabaseAsync(factory, async db =>
    {
        var now = DateTime.UtcNow;
        var organization = new Organization
        {
            Id = Guid.NewGuid(),
            Name = $"Acme {Guid.NewGuid():N}",
            Status = OrganizationStatus.Active,
            CreatedByUserId = administrator.Id,
            CreatedAt = now,
            AcceptedTermsVersion = "2026-12",
            AcceptedTermsAt = now
        };
        db.Organizations.Add(organization);
        foreach (var (person, role) in members.Prepend((administrator, OrganizationMemberRole.Administrator)))
            db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = organization.Id, UserId = person.Id, Role = role, CreatedAt = now });
        await db.SaveChangesAsync();
        return organization.Id;
    });

    public static Task SetStatusAsync(WebApplicationFactory<Program> factory, Guid organizationId, OrganizationStatus status, string? reason = null) =>
        InDatabaseAsync(factory, async db =>
        {
            var organization = await db.Organizations.SingleAsync(item => item.Id == organizationId);
            organization.Status = status;
            organization.StatusReason = reason;
            organization.StatusChangedAt = DateTime.UtcNow;
            return await db.SaveChangesAsync();
        });

    /// <summary>A client signed in to the application (the panel unless told otherwise), with access to it if the person had none.</summary>
    public static async Task<HttpClient> PanelClientAsync(
        WebApplicationFactory<Program> factory, OrganizationPerson person, string applicationCode = DomainConstants.SystemCodes.Organizations)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await IssueSessionAsync(factory, person, applicationCode)).AccessToken);
        return client;
    }

    /// <summary>Gives the person the panel, or withdraws it, as AuthCenter's administrator does.</summary>
    public static Task SetPanelAccessAsync(WebApplicationFactory<Program> factory, OrganizationPerson person, bool active) => InDatabaseAsync(factory, async db =>
    {
        var panel = await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync();
        var access = await db.UserApplicationAccesses.SingleOrDefaultAsync(item => item.UserId == person.Id && item.ApplicationSystemId == panel);
        if (access is null)
            db.UserApplicationAccesses.Add(access = new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = panel, CreatedAt = DateTime.UtcNow });
        (access.IsActive, access.RevokedAt) = (active, active ? null : DateTime.UtcNow);
        return await db.SaveChangesAsync();
    });

    /// <summary>Gives the person the panel through an active group, whatever their own access says.</summary>
    public static Task GivePanelThroughGroupAsync(WebApplicationFactory<Program> factory, OrganizationPerson person) => InDatabaseAsync(factory, async db =>
    {
        var now = DateTime.UtcNow;
        var panel = await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync();
        var group = new DirectoryGroup { Id = Guid.NewGuid(), Name = $"Group {Guid.NewGuid():N}", NormalizedName = $"GROUP {Guid.NewGuid():N}", IsActive = true, CreatedAt = now };
        db.DirectoryGroups.Add(group);
        db.GroupApplicationAssignments.Add(new GroupApplicationAssignment { GroupId = group.Id, ApplicationSystemId = panel, CreatedAt = now });
        db.UserGroupMemberships.Add(new UserGroupMembership { GroupId = group.Id, UserId = person.Id, CreatedAt = now });
        return await db.SaveChangesAsync();
    });

    public static async Task<AuthResponse> IssueSessionAsync(WebApplicationFactory<Program> factory, OrganizationPerson person, string applicationCode)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var applicationId = await db.ApplicationSystems.Where(item => item.Code == applicationCode).Select(item => item.Id).SingleAsync();
        if (!await db.UserApplicationAccesses.AnyAsync(item => item.UserId == person.Id && item.ApplicationSystemId == applicationId))
        {
            db.UserApplicationAccesses.Add(new UserApplicationAccess
            {
                Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var user = await db.Users.SingleAsync(item => item.Id == person.Id);
        // As the hosted login does: nothing else signs in to the application of an organization.
        scope.ServiceProvider.GetRequiredService<SignInChannel>().IsHostedLogin = true;
        var issued = await scope.ServiceProvider.GetRequiredService<IAuthenticationSessionIssuer>().IssueAsync(user, applicationId, applicationCode, null, null);
        Assert.True(issued.IsSuccess, issued.ErrorCode);
        return issued.Data!;
    }

    /// <summary>What the panel answers to registering an application: the application and, once, its secret.</summary>
    public static async Task<(JsonElement Application, string? Secret)> RegisterApplicationAsync(
        HttpClient panel, Guid organizationId, string? name = null, string type = "Web", string url = "https://app.example.test")
    {
        var created = await DataAsync(await panel.PostAsJsonAsync($"/api/organizations/{organizationId}/applications", new { name = name ?? $"App {Guid.NewGuid():N}", type, url }));
        return (created.GetProperty("application"), created.GetProperty("clientSecret").GetString());
    }

    public static async Task<T> InDatabaseAsync<T>(WebApplicationFactory<Program> factory, Func<AuthCenterDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());
    }

    /// <summary>The error code of a response, or null when it carries none.</summary>
    public static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return body.StartsWith('{') && JsonDocument.Parse(body).RootElement.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
    }

    public static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }
}
