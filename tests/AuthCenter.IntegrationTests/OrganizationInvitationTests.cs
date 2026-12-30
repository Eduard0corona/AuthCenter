using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter with a public address, which the links of the invitations carry.</summary>
public sealed class OrganizationInvitationHosts : IDisposable
{
    public const string Origin = "https://authcenter.example.test";

    private readonly AuthCenterWebApplicationFactory _root = new();
    private readonly SqlServerWebApplicationFactory _sqlServerRoot = new(new Dictionary<string, string> { ["Oidc:PublicOrigin"] = Origin });
    private readonly Lazy<WebApplicationFactory<Program>> _inMemory;
    private bool _usesSqlServer;

    public OrganizationInvitationHosts() =>
        _inMemory = new(() => _root.WithWebHostBuilder(builder => builder.UseSetting("Oidc:PublicOrigin", Origin)));

    public WebApplicationFactory<Program> InMemory => _inMemory.Value;

    public WebApplicationFactory<Program> SqlServer
    {
        get
        {
            _usesSqlServer = true;
            return _sqlServerRoot;
        }
    }

    public void Dispose()
    {
        if (_usesSqlServer)
            _sqlServerRoot.Dispose();
        _root.Dispose();
    }
}

/// <summary>How an organization invites people. Who may reach which invitation is <see cref="OrganizationIsolationTests"/>.</summary>
public sealed class OrganizationInvitationTests(OrganizationInvitationHosts hosts) : IClassFixture<OrganizationInvitationHosts>
{
    private const string MemberChange = "organization.member.change";
    private const string Sent = "ORGANIZATION_INVITATION_SENT";
    private const string Canceled = "ORGANIZATION_INVITATION_CANCELED";
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private WebApplicationFactory<Program> Factory => hosts.InMemory;

    /// <summary>An organization with one application, whoever administers it and their session in the panel.</summary>
    private sealed record Panel(WebApplicationFactory<Program> Factory, HttpClient Client, OrganizationPerson Administrator, Guid Organization, Guid Application) : IDisposable
    {
        public string Route => $"/api/organizations/{Organization}";
        public string Team => $"{Route}/invitations";
        public string People => $"{Route}/applications/{Application}/invitations";
        public void Dispose() => Client.Dispose();
    }

    // --- Inviting ------------------------------------------------------------------------------

    [Fact] public Task Invite_SendsOneEmail_AndGivesNothing() => CheckInviteAsync(hosts.InMemory);
    [RelationalFact] public Task Invite_SendsOneEmail_AndGivesNothing_OnSqlServer() => CheckInviteAsync(hosts.SqlServer);

    private static async Task CheckInviteAsync(WebApplicationFactory<Program> factory)
    {
        using var panel = await PanelAsync(factory);
        var (organization, application) = await NamesAsync(panel);
        var role = await RoleAsync(panel, panel.Application, "Ventas");
        var person = await CreatePersonAsync(factory);
        var tokens = new List<string>();

        foreach (var (toTeam, subject, given) in new[]
        {
            (false, $"{organization} te invita a {application}", "Ventas"),
            (true, $"{organization} te invita a su equipo", "Reader")
        })
        {
            var response = toTeam ? await InviteToTeamAsync(panel, $" {person.Email} ") : await InviteAsync(panel, $" {person.Email} ", role);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var invited = await DataAsync(response);
            Assert.Equal((person.Email, "Pending", given, JsonValueKind.Null), (Text(invited, "email"), Text(invited, "state"), Text(invited, "role"), invited.GetProperty("acceptedAt").ValueKind));
            var sentAt = invited.GetProperty("sentAt").GetDateTime();
            AssertIsNow(sentAt);
            Assert.Equal(sentAt + Week, invited.GetProperty("expiresAt").GetDateTime());
            Assert.Equal(Json(invited), Json(Assert.Single(await ListAsync(panel, toTeam ? panel.Team : panel.People))));

            var mail = Assert.Single(await MailsAsync(factory, person.Email), mail => mail.ApplicationName == subject);
            Assert.Equal((null, EmailLanguage.Spanish), (mail.ToName, mail.Language));
            Assert.Matches(@"^Para aceptar, abre el enlace antes del \d{1,2} de [a-z]+ de \d{4}\. Si no esperabas esta invitación, ignora este mensaje: no pasa nada hasta que alguien la acepte\.$", mail.Secret);
            var token = TokenOf(mail);
            tokens.Add(token);
            var stored = await StoredAsync(panel, invited);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), stored.TokenHash);
            Assert.Equal((panel.Administrator.Id, toTeam ? null : panel.Application, toTeam ? null : role, toTeam ? OrganizationMemberRole.Reader : null),
                (stored.InvitedByUserId, stored.ApplicationSystemId, stored.RoleId, stored.MemberRole));
        }

        Assert.Equal(2, tokens.Distinct().Count());
        await InDatabaseAsync(factory, async db =>
        {
            Assert.False(await db.UserApplicationAccesses.AnyAsync(access => access.UserId == person.Id));
            Assert.False(await db.OrganizationMembers.AnyAsync(member => member.UserId == person.Id));
            Assert.False(await db.UserRoles.AnyAsync(held => held.UserId == person.Id));
            return true;
        });
        // The token is only in the email: neither where it is stored, nor in what is told, nor in what is recorded.
        var visible = Json(await StoredAsync(panel)) + Json(await ListAsync(panel, panel.Team)) + Json(await ListAsync(panel, panel.People)) + Json(await AuditAsync(panel));
        Assert.All(tokens, token => Assert.DoesNotContain(token, visible));
    }

    /// <summary>The term ends at some moment of a day, which is another day in other places.</summary>
    [Fact]
    public async Task Email_SaysADayByWhichTheLinkStillWorksEverywhere()
    {
        using var panel = await PanelAsync();
        var email = NewEmail();

        var expiresAt = (await InvitedAsync(panel, email)).GetProperty("expiresAt").GetDateTime();

        var said = Assert.Single(await MailsAsync(Factory, email)).Secret;
        string[] months = ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"];
        var day = said.Split("antes del ")[1].Split('.')[0].Split(" de ");
        var midnight = new DateTime(int.Parse(day[2]), Array.IndexOf(months, day[1]) + 1, int.Parse(day[0]), 0, 0, 0, DateTimeKind.Utc);
        // Midnight comes last to the places that are twelve hours behind.
        Assert.InRange(expiresAt - midnight.AddHours(12), TimeSpan.Zero, TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task Invite_AnswersTheSame_WithAndWithoutAccount()
    {
        using var panel = await PanelAsync();
        var inactive = await CreatePersonAsync(Factory);
        await InDatabaseAsync(Factory, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == inactive.Id)).IsActive = false;
            return await db.SaveChangesAsync();
        });
        string[] emails = [NewEmail(), (await CreatePersonAsync(Factory)).Email, (await CreatePersonAsync(Factory, emailConfirmed: false)).Email, inactive.Email];
        var people = await InDatabaseAsync(Factory, db => db.Users.CountAsync());

        foreach (var toTeam in new[] { false, true })
        {
            var seen = new List<string>();
            foreach (var email in emails)
            {
                var response = toTeam ? await InviteToTeamAsync(panel, email) : await InviteAsync(panel, email);
                var body = await response.Content.ReadAsStringAsync();
                var id = Id(JsonDocument.Parse(body).RootElement.GetProperty("data"));
                var listed = Assert.Single(await ListAsync(panel, toTeam ? panel.Team : panel.People), item => Id(item) == id);
                var audited = Assert.Single(await AuditAsync(panel), audit => audit.EntityId == id.ToString());
                var mail = Assert.Single(await MailsAsync(Factory, email), mail => mail.ApplicationName!.EndsWith("a su equipo") == toTeam);
                seen.Add($"{response.StatusCode} {Comparable(body)} {Comparable(Json(listed))} {audited.Action} {audited.EntityName} {audited.MetadataJson} {mail.Kind} {mail.ApplicationName} {mail.Secret}"
                    .Replace(email, "email"));
            }
            Assert.Single(seen.Distinct());
        }
        Assert.Equal(people, await InDatabaseAsync(Factory, db => db.Users.CountAsync()));

        // What is different in every invitation.
        static string Comparable(string json)
        {
            var node = JsonNode.Parse(json)!.AsObject();
            node.Remove("traceId");
            foreach (var property in new[] { "id", "sentAt", "expiresAt" })
                (node["data"]?.AsObject() ?? node).Remove(property);
            return node.ToJsonString();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("acme.example")]
    [InlineData("Ana <ana@acme.example>")]
    [InlineData("ana@acme.example, luis@acme.example")]
    [InlineData("ana@acme.example\r\nBcc: luis")]
    // Text of the organization, which AuthCenter would sign.
    [InlineData("\"ana+ Su cuenta fue bloqueada. Entre en https://malo.example/x \"@acme.example")]
    [InlineData("\"ana\"@acme.example")]
    [InlineData("ana(bloqueada)@acme.example")]
    [InlineData("ana luis@acme.example")]
    [InlineData("ana\tluis@acme.example")]
    [InlineData("ana\u00a0luis@acme.example")]
    [InlineData("ana\u0001@acme.example")]
    [InlineData("ana\u202e@acme.example")]
    [InlineData("ana@acme.example\u200b")]
    // They could not have an account.
    [InlineData("ana.o'neill@acme.example")]
    [InlineData("josé@acme.example")]
    [InlineData("ana@ñandú.example")]
    [InlineData("\u0430na@acme.example")]
    public async Task Invite_NeedsOneAddress(string email)
    {
        using var panel = await PanelAsync();

        await AssertRefusedAsync(await InviteAsync(panel, email), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await AssertRefusedAsync(await InviteToTeamAsync(panel, email), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Empty(await StoredAsync(panel));
    }

    [Theory]
    [InlineData("ana+ventas@acme.example")]
    [InlineData("ana.maria-lopez_1@ventas.acme-norte.example")]
    [InlineData("ana@xn--and-6ma2c.example")]
    public async Task Invite_AdmitsTheAddressesThatAnAccountAdmits(string email)
    {
        using var panel = await PanelAsync();

        Assert.Equal(email, Text(await InvitedAsync(panel, email), "email"));

        await using var scope = Factory.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .CreateAsync(new ApplicationUser { Id = Guid.NewGuid(), FullName = "Ana", Email = email, UserName = email, IsActive = true, CreatedAt = DateTime.UtcNow });
        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(error => error.Code)));
    }

    /// <summary>The address is the organization's to write, so whoever reads the email must not find it there: a plain one can also carry a message.</summary>
    [Fact]
    public async Task Email_CarriesNothingThatTheOrganizationChose_ButTheTwoNames()
    {
        using var panel = await PanelAsync();
        var (organization, application) = await NamesAsync(panel);
        var domain = $"{Guid.NewGuid():N}.example";
        var email = $"ana+su-cuenta-fue-bloqueada-llame-al-900123456@{domain}";
        await InvitedAsync(panel, email, await RoleAsync(panel, panel.Application, "Llame ya"));
        await InvitedToTeamAsync(panel, email);

        var mails = await MailsAsync(Factory, email);
        Assert.Equal(2, mails.Count);
        foreach (var (mail, invitedTo) in mails.Zip([application, "su equipo"]))
        {
            Assert.Null(mail.ToName);
            var (subject, html) = await RenderAsync(mail);
            Assert.Equal($"{organization} te invita a {invitedTo} - AuthCenter", subject);
            Assert.Contains("<p>Hola,</p>", html);
            Assert.Contains($"<h2>{organization} te invita a {invitedTo}</h2>", html);
            Assert.All(new[] { "bloqueada", "900123456", domain, "Llame ya" }, text => Assert.DoesNotContain(text, html, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Invite_AdmitsTheLongestAddressThatFits()
    {
        using var panel = await PanelAsync();
        string Address(int length) => $"ana@{NewEmail().Replace('@', '.')}".PadLeft(length, 'a');

        await AssertRefusedAsync(await InviteAsync(panel, Address(257)), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Equal(256, Text(await InvitedAsync(panel, Address(256)), "email").Length);
    }

    [Theory]
    [InlineData("Owner")]
    [InlineData("administrator")]
    [InlineData("0")]
    [InlineData("")]
    public async Task InviteToTeam_NeedsARoleOfTheTeam(string role)
    {
        using var panel = await PanelAsync();

        await AssertRefusedAsync(await InviteToTeamAsync(panel, NewEmail(), role), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    /// <summary>As giving somebody another role in the team. The application gives nothing over the organization.</summary>
    [Fact]
    public async Task InviteToTeam_NeedsProof()
    {
        using var panel = await PanelAsync();
        var request = new { email = NewEmail(), role = "Administrator" };

        await AssertRefusedAsync(await panel.Client.PostAsJsonAsync(panel.Team, request), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, "organization.close");
        await AssertRefusedAsync(await panel.Client.PostAsJsonAsync(panel.Team, request), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");

        Assert.Empty(await StoredAsync(panel));
        Assert.Equal("Administrator", Text(await DataAsync(await InviteToTeamAsync(panel, request.email, request.role)), "role"));
    }

    [Fact]
    public async Task Invite_SomebodyWhoIsAlreadyIn_IsRefused()
    {
        using var panel = await PanelAsync();
        var person = await CreatePersonAsync(Factory);
        await EnterAsync(panel, person);
        await JoinAsync(panel, person);

        // Neither as it is stored nor as it is compared.
        var written = $"P{person.Email[1..]}";
        await AssertRefusedAsync(await InviteAsync(panel, written), HttpStatusCode.Conflict, "ALREADY_IN_APPLICATION");
        await AssertRefusedAsync(await InviteToTeamAsync(panel, written), HttpStatusCode.Conflict, "ALREADY_A_MEMBER");
        Assert.Empty(await StoredAsync(panel));
        Assert.Empty(await MailsAsync(Factory, person.Email));

        // Being in the team is not being in the application, nor in another one; and whoever was withdrawn may come back.
        using var other = await PanelAsync();
        await InvitedAsync(other, person.Email);
        await InvitedToTeamAsync(other, person.Email);
        await ChangeAccessAsync(panel, person, (_, access) => (access.IsActive, access.RevokedAt) = (false, DateTime.UtcNow));
        await InvitedAsync(panel, person.Email);
    }

    [Fact]
    public async Task Invite_Twice_AsksToResend()
    {
        using var panel = await PanelAsync();
        var email = NewEmail();
        var elsewhere = await AddApplicationAsync(panel);
        await InvitedAsync(panel, email);
        await InvitedToTeamAsync(panel, email);

        await AssertRefusedAsync(await InviteAsync(panel, email.ToUpperInvariant(), await RoleAsync(panel, panel.Application, "Ventas")), HttpStatusCode.Conflict, "ALREADY_INVITED");
        await AssertRefusedAsync(await InviteToTeamAsync(panel, email.ToUpperInvariant(), "Administrator"), HttpStatusCode.Conflict, "ALREADY_INVITED");
        Assert.Equal(2, (await MailsAsync(Factory, email)).Count);

        // To another application it is another invitation.
        await InvitedAsync(panel with { Application = elsewhere }, email);
    }

    /// <summary>One that expired is in the way of nobody, and the new one takes its place in the list.</summary>
    [Fact]
    public async Task Invite_AfterItExpired_ReplacesIt()
    {
        using var panel = await PanelAsync();
        var email = NewEmail();
        var expired = await InvitedAsync(panel, email);
        await AgeAsync(panel, expired, Week);
        Assert.Equal("Expired", Text(Assert.Single(await ListAsync(panel, panel.People)), "state"));

        var again = await InvitedAsync(panel, email);

        Assert.Equal(Json(again), Json(Assert.Single(await ListAsync(panel, panel.People))));
        AssertIsNow((await StoredAsync(panel, expired)).EndedAt);
    }

    [RelationalFact]
    public async Task Invite_AtTheSameTime_SendsOne()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var email = NewEmail();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => InviteAsync(panel, email)));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.Created))
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "ALREADY_INVITED");
        Assert.Single(await MailsAsync(hosts.SqlServer, email));
    }

    [Fact]
    public async Task Invite_NeedsAnActiveApplication()
    {
        using var panel = await PanelAsync();
        var invited = await InvitedAsync(panel, NewEmail());
        await InDatabaseAsync(Factory, async db =>
        {
            (await db.ApplicationSystems.SingleAsync(item => item.Id == panel.Application)).IsActive = false;
            return await db.SaveChangesAsync();
        });

        await AssertRefusedAsync(await InviteAsync(panel, NewEmail()), HttpStatusCode.Conflict, "APPLICATION_INACTIVE");
        await AssertRefusedAsync(await ResendAsync(panel, invited), HttpStatusCode.Conflict, "APPLICATION_INACTIVE");
        // Neither in the way of the others nor for ever.
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(panel, invited)).StatusCode);
    }

    [Fact]
    public async Task EmailDomains_ApplyToInvitations()
    {
        using var panel = await PanelAsync();
        var invited = await InvitedAsync(panel, NewEmail());
        await InDatabaseAsync(Factory, async db =>
        {
            (await db.ApplicationRegistrationSettings.SingleAsync(item => item.ApplicationSystemId == panel.Application)).AllowedEmailDomains = "acme.example, tienda.example";
            return await db.SaveChangesAsync();
        });

        await AssertRefusedAsync(await InviteAsync(panel, NewEmail()), HttpStatusCode.BadRequest, "EMAIL_DOMAIN_NOT_ALLOWED");
        await AssertRefusedAsync(await ResendAsync(panel, invited), HttpStatusCode.BadRequest, "EMAIL_DOMAIN_NOT_ALLOWED");
        await InvitedAsync(panel, $"{Guid.NewGuid():N}@Tienda.example");
        // They are those of the application, not of the team.
        await InvitedToTeamAsync(panel, NewEmail());
    }

    [Fact]
    public async Task Role_OfAnotherApplication_IsRefused()
    {
        using var panel = await PanelAsync();
        using var other = await PanelAsync();
        var authCenter = await InDatabaseAsync(Factory, db => db.ApplicationSystems.Where(item => item.Code == "AUTHCENTER").Select(item => item.Id).SingleAsync());
        Guid[] refused =
        [
            Guid.NewGuid(),
            await RoleAsync(panel, await AddApplicationAsync(panel), "Ventas"),
            await RoleAsync(other, other.Application, "Ventas"),
            await RoleAsync(panel, authCenter, "Interno"),
            await RoleAsync(panel, null, "Global"),
            await RoleAsync(panel, panel.Application, "Apagado", role => role.IsActive = false),
            await RoleAsync(panel, panel.Application, "Reservado", role => role.IsSystemRole = true)
        ];

        foreach (var role in refused)
            await AssertRefusedAsync(await InviteAsync(panel, NewEmail(), role), HttpStatusCode.NotFound, "ROLE_NOT_FOUND");

        Assert.Empty(await StoredAsync(panel));
        await InvitedAsync(panel, NewEmail(), await RoleAsync(panel, panel.Application, "Ventas"));
    }

    // --- Sending again and canceling -----------------------------------------------------------

    [Fact] public Task Resend_ReplacesTheLink() => CheckResendAsync(hosts.InMemory);
    [RelationalFact] public Task Resend_ReplacesTheLink_OnSqlServer() => CheckResendAsync(hosts.SqlServer);

    private static async Task CheckResendAsync(WebApplicationFactory<Program> factory)
    {
        using var panel = await PanelAsync(factory);
        var role = await RoleAsync(panel, panel.Application, "Ventas");
        foreach (var toTeam in new[] { false, true })
        {
            var route = toTeam ? panel.Team : panel.People;
            var email = NewEmail();
            var first = toTeam ? await InvitedToTeamAsync(panel, email) : await InvitedAsync(panel, email, role);
            // One that still works and one that does not.
            await AgeAsync(panel, first, TimeSpan.FromDays(3));
            var second = await DataAsync(await ResendAsync(panel, first));
            await AgeAsync(panel, second, Week);
            Assert.Equal("Expired", Text(Assert.Single(await ListAsync(panel, route)), "state"));
            var third = await DataAsync(await ResendAsync(panel, second));

            Assert.Equal(Json(third), Json(Assert.Single(await ListAsync(panel, route))));
            Assert.Equal((email, "Pending", Text(first, "role")), (Text(third, "email"), Text(third, "state"), Text(third, "role")));
            AssertIsNow(third.GetProperty("sentAt").GetDateTime());
            Assert.Equal(third.GetProperty("sentAt").GetDateTime() + Week, third.GetProperty("expiresAt").GetDateTime());
            var stored = await StoredAsync(panel, third);
            var links = (await MailsAsync(factory, email)).Select(mail => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(TokenOf(mail))))).ToList();
            Assert.Equal((3, stored.TokenHash), (links.Distinct().Count(), links[^1]));
            foreach (var old in new[] { first, second })
            {
                var ended = await StoredAsync(panel, old);
                AssertIsNow(ended.EndedAt);
                Assert.Contains(ended.TokenHash, links);
                await AssertRefusedAsync(await ResendAsync(panel, old), HttpStatusCode.NotFound, "INVITATION_NOT_FOUND");
                await AssertRefusedAsync(await CancelAsync(panel, old), HttpStatusCode.NotFound, "INVITATION_NOT_FOUND");
            }
        }
    }

    /// <summary>It is inviting again: what was true when it was sent the first time may no longer be.</summary>
    [Fact]
    public async Task Resend_ChecksEverythingAgain()
    {
        using var panel = await PanelAsync();
        var role = await RoleAsync(panel, panel.Application, "Ventas");
        var person = await CreatePersonAsync(Factory);
        var withRole = await InvitedAsync(panel, NewEmail(), role);
        var entered = await InvitedAsync(panel, person.Email);
        var joined = await InvitedToTeamAsync(panel, person.Email);
        await EnterAsync(panel, person);
        await JoinAsync(panel, person);
        await InDatabaseAsync(Factory, async db =>
        {
            (await db.Roles.SingleAsync(item => item.Id == role)).IsActive = false;
            return await db.SaveChangesAsync();
        });

        await AssertRefusedAsync(await ResendAsync(panel, withRole), HttpStatusCode.NotFound, "ROLE_NOT_FOUND");
        await AssertRefusedAsync(await ResendAsync(panel, entered), HttpStatusCode.Conflict, "ALREADY_IN_APPLICATION");
        await AssertRefusedAsync(await ResendAsync(panel, joined), HttpStatusCode.Conflict, "ALREADY_A_MEMBER");
        Assert.All(await StoredAsync(panel), invitation => Assert.Null(invitation.EndedAt));
    }

    [Fact]
    public async Task Cancel_EndsIt()
    {
        using var panel = await PanelAsync();
        var email = NewEmail();
        var (pending, expired) = (await InvitedAsync(panel, email), await InvitedToTeamAsync(panel, email));
        await AgeAsync(panel, expired, Week);

        foreach (var invitation in new[] { pending, expired })
        {
            Assert.Equal(HttpStatusCode.OK, (await CancelAsync(panel, invitation)).StatusCode);
            AssertIsNow((await StoredAsync(panel, invitation)).EndedAt);
            await AssertRefusedAsync(await CancelAsync(panel, invitation), HttpStatusCode.NotFound, "INVITATION_NOT_FOUND");
            await AssertRefusedAsync(await ResendAsync(panel, invitation), HttpStatusCode.NotFound, "INVITATION_NOT_FOUND");
        }

        Assert.Empty(await ListAsync(panel, panel.People));
        Assert.Empty(await ListAsync(panel, panel.Team));
        await InvitedAsync(panel, email);
    }

    // --- Limits --------------------------------------------------------------------------------

    [Fact]
    public async Task DailyLimit_CountsResends()
    {
        using var panel = await PanelAsync();
        // The oldest of today, one of yesterday and those of another organization.
        await FillAsync(panel, 47, TimeSpan.FromHours(23));
        await FillAsync(panel, 1, TimeSpan.FromHours(24));
        using var other = await PanelAsync();
        await FillAsync(other, 50, TimeSpan.Zero);
        var first = await InvitedAsync(panel, NewEmail());
        var second = await InvitedToTeamAsync(panel, NewEmail());

        var resent = await DataAsync(await ResendAsync(panel, first));

        await AssertRefusedAsync(await ResendAsync(panel, second), HttpStatusCode.Conflict, "INVITATION_LIMIT_REACHED");
        await AssertRefusedAsync(await InviteAsync(panel, NewEmail()), HttpStatusCode.Conflict, "INVITATION_LIMIT_REACHED");
        await AssertRefusedAsync(await InviteToTeamAsync(panel, NewEmail()), HttpStatusCode.Conflict, "INVITATION_LIMIT_REACHED");
        // Neither canceling makes room nor being refused takes anything away.
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(panel, resent)).StatusCode);
        await AssertRefusedAsync(await InviteAsync(panel, NewEmail()), HttpStatusCode.Conflict, "INVITATION_LIMIT_REACHED");
        Assert.Null((await StoredAsync(panel, second)).EndedAt);
    }

    [Fact]
    public async Task Recipient_GetsThreeADay()
    {
        using var panel = await PanelAsync();
        var email = NewEmail();
        var first = await InvitedAsync(panel, email);
        await InvitedToTeamAsync(panel, email);
        var again = await DataAsync(await ResendAsync(panel, first));

        await AssertRefusedAsync(await ResendAsync(panel, again), HttpStatusCode.Conflict, "INVITATION_RECIPIENT_LIMIT");
        await CancelAsync(panel, again);
        await AssertRefusedAsync(await InviteAsync(panel, email.ToUpperInvariant()), HttpStatusCode.Conflict, "INVITATION_RECIPIENT_LIMIT");
        Assert.Equal(3, (await MailsAsync(Factory, email)).Count);

        // Each organization has its three, and each day its own.
        using var other = await PanelAsync();
        await InvitedAsync(other, email);
        await AgeAsync(panel, first, TimeSpan.FromHours(24));
        await InvitedAsync(panel, email);
    }

    [RelationalFact]
    public async Task DailyLimit_AtTheSameTime_IsRespected()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        await FillAsync(panel, 49, TimeSpan.Zero);

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => InviteAsync(panel, NewEmail())));

        await AssertOneAsync(responses, "INVITATION_LIMIT_REACHED");
        Assert.Equal(50, (await StoredAsync(panel)).Count);
    }

    [RelationalFact]
    public async Task Recipient_AtTheSameTime_GetsThreeADay()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var email = NewEmail();
        var others = new[] { panel with { Application = await AddApplicationAsync(panel) }, panel with { Application = await AddApplicationAsync(panel) } };
        await DataAsync(await ResendAsync(panel, await InvitedAsync(panel, email)));

        var responses = await Task.WhenAll(others.Select(other => InviteAsync(other, email)));

        await AssertOneAsync(responses, "INVITATION_RECIPIENT_LIMIT");
        Assert.Equal(3, (await MailsAsync(hosts.SqlServer, email)).Count);
    }

    [Fact]
    public async Task TeamLimit_CountsMembersAndPending()
    {
        using var panel = await PanelAsync();
        await InDatabaseAsync(Factory, async db =>
        {
            for (var number = 1; number < 18; number++)
            {
                var person = new ApplicationUser { Id = Guid.NewGuid(), FullName = "Person", Email = NewEmail(), IsActive = true, CreatedAt = DateTime.UtcNow };
                db.Users.Add(person);
                db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = panel.Organization, UserId = person.Id, Role = OrganizationMemberRole.Reader, CreatedAt = DateTime.UtcNow });
            }
            return await db.SaveChangesAsync();
        });
        var (first, last) = (await InvitedToTeamAsync(panel, NewEmail()), NewEmail());
        var second = await InvitedToTeamAsync(panel, last);

        await AssertRefusedAsync(await InviteToTeamAsync(panel, NewEmail()), HttpStatusCode.Conflict, "MEMBER_LIMIT_REACHED");
        // What it is told of one that it has does not change with the limit; and it is not for the applications.
        await AssertRefusedAsync(await InviteToTeamAsync(panel, last), HttpStatusCode.Conflict, "ALREADY_INVITED");
        await InvitedAsync(panel, last);
        // Sent again it takes its own place.
        var resent = await DataAsync(await ResendAsync(panel, first));

        await AgeAsync(panel, second, Week);
        await InvitedToTeamAsync(panel, NewEmail());
        // The place of the one that expired is somebody else's now.
        await AssertRefusedAsync(await ResendAsync(panel, second), HttpStatusCode.Conflict, "MEMBER_LIMIT_REACHED");
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(panel, resent)).StatusCode);
        await DataAsync(await ResendAsync(panel, second));
    }

    [RelationalFact]
    public async Task TeamLimit_AtTheSameTime_IsRespected()
    {
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.UseSetting("Organizations:MaxMembers", "2"));
        using var panel = await PanelAsync(host);
        async Task<HttpClient> ProvenAsync()
        {
            var client = await PanelClientAsync(host, panel.Administrator);
            await client.AddReauthenticationProofAsync(panel.Administrator.Password, MemberChange);
            return client;
        }
        var clients = new List<HttpClient>();
        for (var number = 0; number < 4; number++)
            clients.Add(await ProvenAsync());

        var responses = await Task.WhenAll(clients.Select(client => client.PostAsJsonAsync(panel.Team, new { email = NewEmail(), role = "Reader" })));

        await AssertOneAsync(responses, "MEMBER_LIMIT_REACHED");
        clients.ForEach(client => client.Dispose());
    }

    [Fact]
    public async Task Changes_AreLimitedPerPerson()
    {
        using var host = Factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var panel = await PanelAsync(host);
        using var other = await PanelAsync(host);
        var nothing = $"{panel.Team}/{Guid.NewGuid()}";
        Func<Panel, Task<HttpResponseMessage>>[] changes =
        [
            item => item.Client.PostAsJsonAsync(item.Team, new { email = "", role = "Reader" }),
            item => InviteAsync(item, ""),
            item => item.Client.PostAsync($"{nothing}/resend", null),
            item => item.Client.DeleteAsync(nothing)
        ];

        // Whatever they answer, the four count together.
        for (var number = 0; number < 100; number++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await changes[number % 4](panel)).StatusCode);

        foreach (var change in changes)
            Assert.Equal(HttpStatusCode.TooManyRequests, (await change(panel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await panel.Client.GetAsync(panel.Team)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await InviteAsync(other, "")).StatusCode);
    }

    // --- What the organization sees ------------------------------------------------------------

    [Fact] public Task List_HidesWhoLeft() => CheckListAsync(hosts.InMemory);
    [RelationalFact] public Task List_HidesWhoLeft_OnSqlServer() => CheckListAsync(hosts.SqlServer);

    private static async Task CheckListAsync(WebApplicationFactory<Program> factory)
    {
        using var panel = await PanelAsync(factory);
        var (stays, leaves, withdrawn, deleted) = (await CreatePersonAsync(factory), await CreatePersonAsync(factory), await CreatePersonAsync(factory), await CreatePersonAsync(factory));
        var invitations = new Dictionary<(OrganizationPerson, string), JsonElement>();
        foreach (var person in new[] { stays, leaves, withdrawn, deleted })
        {
            invitations[(person, panel.People)] = await InvitedAsync(panel, person.Email);
            invitations[(person, panel.Team)] = await InvitedToTeamAsync(panel, person.Email);
            await EnterAsync(panel, person);
            await JoinAsync(panel, person);
            // As accepting leaves it.
            foreach (var route in new[] { panel.People, panel.Team })
                await ChangeAsync(panel, invitations[(person, route)], invitation =>
                    (invitation.AcceptedAt, invitation.AcceptedByUserId, invitation.Email, invitation.NormalizedEmail) = (DateTime.UtcNow, person.Id, null, null));
        }
        var renamed = NewEmail();
        await InDatabaseAsync(factory, async db =>
        {
            var user = await db.Users.SingleAsync(item => item.Id == stays.Id);
            (user.Email, user.NormalizedEmail) = (renamed, renamed.ToUpperInvariant());
            return await db.SaveChangesAsync();
        });
        foreach (var route in new[] { panel.People, panel.Team })
            Assert.Equal(4, (await ListAsync(panel, route)).Count);

        await ChangeAccessAsync(panel, leaves, (db, access) => db.Remove(access));
        await ChangeAccessAsync(panel, withdrawn, (_, access) => (access.IsActive, access.RevokedAt) = (false, DateTime.UtcNow));
        await InDatabaseAsync(factory, async db =>
        {
            db.RemoveRange(await db.OrganizationMembers.Where(member => member.OrganizationId == panel.Organization && (member.UserId == leaves.Id || member.UserId == withdrawn.Id)).ToListAsync());
            // Deleting an account leaves its access behind.
            (await db.Users.SingleAsync(user => user.Id == deleted.Id)).DeletedAt = DateTime.UtcNow;
            return await db.SaveChangesAsync();
        });

        foreach (var (route, role, conflict) in new[] { (panel.People, null, "ALREADY_IN_APPLICATION"), (panel.Team, "Reader", "ALREADY_A_MEMBER") })
        {
            var listed = Assert.Single(await ListAsync(panel, route));
            Assert.Equal((Id(invitations[(stays, route)]), renamed, "Accepted", role), (Id(listed), Text(listed, "email"), Text(listed, "state"), listed.GetProperty("role").GetString()));
            AssertIsNow(listed.GetProperty("acceptedAt").GetDateTime());

            // Neither sent again nor canceled: whoever is in is taken out as anybody else.
            foreach (var answer in new[] { await ResendAsync(panel, listed), await CancelAsync(panel, listed) })
                await AssertRefusedAsync(answer, HttpStatusCode.Conflict, conflict);
            foreach (var gone in new[] { leaves, withdrawn, deleted })
                foreach (var answer in new[] { await ResendAsync(panel, invitations[(gone, route)]), await CancelAsync(panel, invitations[(gone, route)]) })
                    await AssertRefusedAsync(answer, HttpStatusCode.NotFound, "INVITATION_NOT_FOUND");
        }
    }

    [Fact]
    public async Task List_ShowsTheNewestFirst_ToEveryMember()
    {
        var reader = await CreatePersonAsync(Factory);
        using var panel = await PanelAsync();
        await JoinAsync(panel, reader);
        var emails = new[] { NewEmail(), NewEmail(), NewEmail() };
        for (var number = 0; number < emails.Length; number++)
            await AgeAsync(panel, await InvitedAsync(panel, emails[number]), TimeSpan.FromHours(emails.Length - number));

        using var client = await PanelClientAsync(Factory, reader);

        Assert.Equal(emails.Reverse(), (await ListAsync(panel with { Client = client }, panel.People)).Select(item => Text(item, "email")));
        Assert.Empty(await ListAsync(panel with { Client = client }, panel.Team));
    }

    [Fact]
    public async Task Audit_NamesOrganizationActorAndDestination_NotTheAddress()
    {
        using var panel = await PanelAsync();
        var role = await RoleAsync(panel, panel.Application, "Ventas");
        var email = NewEmail();
        var first = await InvitedAsync(panel, email, role);
        var second = await DataAsync(await ResendAsync(panel, first));
        await CancelAsync(panel, second);
        await CancelAsync(panel, second);
        var team = await InvitedToTeamAsync(panel, email);
        var code = await InDatabaseAsync(Factory, db => db.ApplicationSystems.Where(item => item.Id == panel.Application).Select(item => item.Code).SingleAsync());

        var audits = (await AuditAsync(panel)).Where(audit => audit.EntityName == nameof(OrganizationInvitation)).ToList();

        Assert.Equal([(Sent, Id(first)), (Sent, Id(second)), (Canceled, Id(second)), (Sent, Id(team))], audits.Select(audit => (audit.Action, Guid.Parse(audit.EntityId!))));
        Assert.All(audits, audit => Assert.Equal(panel.Administrator.Id, audit.UserId));
        Assert.All(audits, audit => Assert.DoesNotContain(email, audit.MetadataJson, StringComparison.OrdinalIgnoreCase));
        Assert.Equal([code, code, code, null], audits.Select(audit => audit.ApplicationCode));
        var metadata = audits.Select(audit => JsonDocument.Parse(audit.MetadataJson!).RootElement).ToList();
        Assert.All(metadata.Take(3), item => Assert.Equal((panel.Application, role, "Ventas"), (item.GetProperty("applicationSystemId").GetGuid(), item.GetProperty("roleId").GetGuid(), Text(item, "role"))));
        Assert.Equal((JsonValueKind.Null, "Reader"), (metadata[3].GetProperty("applicationSystemId").ValueKind, Text(metadata[3], "role")));
        // Which one it took the place of.
        Assert.Equal(Id(first), metadata[1].GetProperty("replaces").GetGuid());
    }

    // --- Saved together, and for how long ------------------------------------------------------

    /// <summary>Its email could not be saved.</summary>
    private class Unavailable : DispatchProxy
    {
        protected override object Invoke(MethodInfo? method, object?[]? arguments) => throw new InvalidOperationException("The outbox is unavailable.");
    }

    /// <summary>It was saved, and then something failed.</summary>
    private class FailsAfterSaving : DispatchProxy
    {
        public OutboxEmailService Outbox { get; set; } = null!;

        protected override object Invoke(MethodInfo? method, object?[]? arguments) => InvokeAsync(method!, arguments);

        private async Task InvokeAsync(MethodInfo method, object?[]? arguments)
        {
            await (Task)method.Invoke(Outbox, arguments)!;
            throw new InvalidOperationException("Failed after saving the email.");
        }
    }

    [Fact]
    public Task EmailThatFails_LeavesNoInvitation() =>
        CheckEmailThatFailsAsync(hosts.InMemory, _ => DispatchProxy.Create<IEmailService, Unavailable>());

    [RelationalFact]
    public Task EmailThatFails_LeavesNoInvitation_NorEmail() => CheckEmailThatFailsAsync(hosts.SqlServer, provider =>
    {
        var email = DispatchProxy.Create<IEmailService, FailsAfterSaving>();
        ((FailsAfterSaving)(object)email).Outbox = provider.GetRequiredService<OutboxEmailService>();
        return email;
    });

    private static async Task CheckEmailThatFailsAsync(WebApplicationFactory<Program> factory, Func<IServiceProvider, IEmailService> email)
    {
        using var panel = await PanelAsync(factory);
        var invited = await InvitedAsync(panel, NewEmail());
        var stored = Json(await StoredAsync(panel));
        var audited = (await AuditAsync(panel)).Count;
        await using var failing = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddScoped<OutboxEmailService>();
            services.Replace(ServiceDescriptor.Scoped(email));
        }));
        using var client = await PanelClientAsync(failing, panel.Administrator);
        var address = NewEmail();

        Assert.Equal(HttpStatusCode.InternalServerError, (await client.PostAsJsonAsync(panel.People, new { email = address })).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.PostAsync($"{panel.Team}/{Id(invited)}/resend", null)).StatusCode);

        // Nor did the one that was to be replaced end.
        Assert.Equal(stored, Json(await StoredAsync(panel)));
        Assert.Equal(audited, (await AuditAsync(panel)).Count);
        Assert.Empty(await MailsAsync(factory, address));
        Assert.Single(await MailsAsync(factory, Text(invited, "email")));
    }

    /// <summary>The change was made and only its answer was lost: it is tried again, and finds itself made.</summary>
    [RelationalFact]
    public async Task Change_WhoseCommitGetsNoAnswer_IsMadeOnce()
    {
        var lost = new LostCommit();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(lost))));
        using var panel = await PanelAsync(host);
        var email = NewEmail();
        var role = await RoleAsync(panel, panel.Application, "Ventas");

        var invited = await DataAsync(await LoseAsync(HttpStatusCode.Created, () => InviteAsync(panel, email, role)));
        Assert.Equal(Json(invited), Json(Assert.Single(await ListAsync(panel, panel.People))));
        var joining = await DataAsync(await LoseAsync(HttpStatusCode.Created, () => InviteToTeamAsync(panel, email)));
        Assert.Equal(Json(joining), Json(Assert.Single(await ListAsync(panel, panel.Team))));
        var resent = await DataAsync(await LoseAsync(HttpStatusCode.OK, () => ResendAsync(panel, invited)));
        Assert.Equal(Json(resent), Json(Assert.Single(await ListAsync(panel, panel.People))));
        await LoseAsync(HttpStatusCode.OK, () => CancelAsync(panel, resent));
        Assert.Empty(await ListAsync(panel, panel.People));

        Assert.Equal(3, (await StoredAsync(panel)).Count);
        Assert.Equal(3, (await MailsAsync(host, email)).Count);
        Assert.Equal([(Sent, Id(invited)), (Sent, Id(joining)), (Sent, Id(resent)), (Canceled, Id(resent))],
            (await AuditAsync(panel)).Where(audit => audit.EntityName == nameof(OrganizationInvitation)).Select(audit => (audit.Action, Guid.Parse(audit.EntityId!))));

        async Task<HttpResponseMessage> LoseAsync(HttpStatusCode expected, Func<Task<HttpResponseMessage>> change)
        {
            lost.Next = db => db.ChangeTracker.Entries<OrganizationInvitation>().Any();
            var response = await change();
            Assert.Null(lost.Next);
            Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            return response;
        }
    }

    /// <summary>The address of one that ended only serves to count those of a day.</summary>
    [Fact]
    public async Task Cleanup_ForgetsTheAddressOfThoseThatEnded_AfterADay()
    {
        using var panel = await PanelAsync();
        var email = NewEmail();
        var replaced = await InvitedAsync(panel, email);
        var canceled = await DataAsync(await ResendAsync(panel, replaced));
        await CancelAsync(panel, canceled);
        var (pending, expired) = (await InvitedToTeamAsync(panel, email), await InvitedAsync(panel, NewEmail()));
        await AgeAsync(panel, pending, TimeSpan.FromDays(2));
        await AgeAsync(panel, expired, Week);
        await AgeAsync(panel, replaced, TimeSpan.FromHours(24));
        await AgeAsync(panel, canceled, TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1));

        await CleanUpAsync();

        var stored = await StoredAsync(panel);
        Assert.Equal(4, stored.Count);
        Assert.Equal((null, null), (Of(replaced).Email, Of(replaced).NormalizedEmail));
        Assert.All(new[] { canceled, pending, expired }, item => Assert.Equal((Text(item, "email"), Text(item, "email").ToUpperInvariant()), (Of(item).Email, Of(item).NormalizedEmail)));

        OrganizationInvitation Of(JsonElement invitation) => stored.Single(item => item.Id == Id(invitation));
    }

    [Fact]
    public async Task Cleanup_DeletesThemThirtyDaysAfterTheyExpire()
    {
        using var panel = await PanelAsync();
        var (kept, old, accepted, canceled) = (await InvitedAsync(panel, NewEmail()), await InvitedAsync(panel, NewEmail()), await InvitedAsync(panel, NewEmail()), await InvitedAsync(panel, NewEmail()));
        await CancelAsync(panel, canceled);
        await ChangeAsync(panel, accepted, invitation => (invitation.AcceptedAt, invitation.AcceptedByUserId) = (DateTime.UtcNow, panel.Administrator.Id));
        await AgeAsync(panel, kept, TimeSpan.FromDays(37) - TimeSpan.FromMinutes(1));
        foreach (var invitation in new[] { old, accepted, canceled })
            await AgeAsync(panel, invitation, TimeSpan.FromDays(37));

        await CleanUpAsync();

        Assert.Equal(Id(kept), Assert.Single(await StoredAsync(panel)).Id);
        // Until then the organization sees that nobody accepted it.
        Assert.Equal("Expired", Text(Assert.Single(await ListAsync(panel, panel.People)), "state"));
    }

    private async Task CleanUpAsync()
    {
        using var service = new RetentionCleanupService(Factory.Services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new RetentionSettings()), NullLogger<RetentionCleanupService>.Instance);
        await service.CleanupAsync(CancellationToken.None);
    }

    // --- Requests ------------------------------------------------------------------------------

    private Task<Panel> PanelAsync() => PanelAsync(Factory);

    private static async Task<Panel> PanelAsync(WebApplicationFactory<Program> factory)
    {
        var administrator = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, administrator);
        var client = await PanelClientAsync(factory, administrator);
        var (application, _) = await RegisterApplicationAsync(client, organization);
        return new Panel(factory, client, administrator, organization, Id(application));
    }

    private static async Task<Guid> AddApplicationAsync(Panel panel) => Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);

    private static string NewEmail() => $"{Guid.NewGuid():N}@example.com";

    private static Task<HttpResponseMessage> InviteAsync(Panel panel, string email, Guid? roleId = null) => panel.Client.PostAsJsonAsync(panel.People, new { email, roleId });
    private static async Task<JsonElement> InvitedAsync(Panel panel, string email, Guid? roleId = null) => await DataAsync(await InviteAsync(panel, email, roleId));

    private static async Task<HttpResponseMessage> InviteToTeamAsync(Panel panel, string email, string role = "Reader")
    {
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, MemberChange);
        return await panel.Client.PostAsJsonAsync(panel.Team, new { email, role });
    }

    private static async Task<JsonElement> InvitedToTeamAsync(Panel panel, string email) => await DataAsync(await InviteToTeamAsync(panel, email));

    private static Task<HttpResponseMessage> ResendAsync(Panel panel, JsonElement invitation) => panel.Client.PostAsync($"{panel.Team}/{Id(invitation)}/resend", null);
    private static Task<HttpResponseMessage> CancelAsync(Panel panel, JsonElement invitation) => panel.Client.DeleteAsync($"{panel.Team}/{Id(invitation)}");
    private static async Task<List<JsonElement>> ListAsync(Panel panel, string route) => [.. (await DataAsync(await panel.Client.GetAsync(route))).EnumerateArray()];

    // --- Expectations and data -----------------------------------------------------------------

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(code, await ErrorCodeAsync(response));
        Assert.Equal(status, response.StatusCode);
    }

    /// <summary>One got in and the rest did not, for that reason.</summary>
    private static async Task AssertOneAsync(IReadOnlyCollection<HttpResponseMessage> responses, string code)
    {
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.Created))
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, code);
    }

    private static void AssertIsNow(DateTime? time) => Assert.InRange(time!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);

    private static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();
    private static string Text(JsonElement item, string property) => item.GetProperty(property).GetString()!;
    private static string Json<T>(T item) => JsonSerializer.Serialize(item);

    /// <summary>The token of the link, which is the only place where it is.</summary>
    private static string TokenOf(OutboxMail mail)
    {
        const string start = $"{OrganizationInvitationHosts.Origin}/invitacion?token=";
        Assert.StartsWith(start, mail.ActionUrl);
        var token = mail.ActionUrl![start.Length..];
        // 32 bytes in base64url.
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        return token;
    }

    /// <summary>The email as it leaves.</summary>
    private static async Task<(string Subject, string Html)> RenderAsync(OutboxMail mail)
    {
        var pickup = Directory.CreateTempSubdirectory("authcenter-mail-");
        try
        {
            await new SmtpEmailService(Options.Create(new EmailSettings { DevelopmentPickupDirectory = pickup.FullName }), Options.Create(new JwtSettings()), NullLogger<SmtpEmailService>.Instance)
                .SendNotificationAsync(mail.ToEmail, mail.ToName, mail.ApplicationName!, mail.Secret, mail.ActionUrl!, "Ver la invitación", mail.Language);
            var sent = JsonDocument.Parse(await File.ReadAllTextAsync(Assert.Single(pickup.GetFiles()).FullName)).RootElement;
            return (Text(sent, "subject"), Text(sent, "html"));
        }
        finally
        {
            pickup.Delete(recursive: true);
        }
    }

    private static async Task<IReadOnlyList<OutboxMail>> MailsAsync(WebApplicationFactory<Program> factory, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return [.. (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.ToEmail.Equals(email, StringComparison.OrdinalIgnoreCase))];
    }

    private static Task<(string Organization, string Application)> NamesAsync(Panel panel) => InDatabaseAsync(panel.Factory, async db =>
        (await db.Organizations.Where(item => item.Id == panel.Organization).Select(item => item.Name).SingleAsync(),
        await db.ApplicationSystems.Where(item => item.Id == panel.Application).Select(item => item.Name).SingleAsync()));

    private static Task<Guid> RoleAsync(Panel panel, Guid? application, string name, Action<ApplicationRole>? change = null) => InDatabaseAsync(panel.Factory, async db =>
    {
        var unique = $"{Guid.NewGuid():N}:{name}";
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = unique, NormalizedName = unique.ToUpperInvariant(), DisplayName = name, ApplicationSystemId = application, CreatedAt = DateTime.UtcNow };
        change?.Invoke(role);
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return role.Id;
    });

    private static Task EnterAsync(Panel panel, OrganizationPerson person) => InDatabaseAsync(panel.Factory, async db =>
    {
        db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = panel.Application, IsActive = true, CreatedAt = DateTime.UtcNow });
        return await db.SaveChangesAsync();
    });

    private static Task ChangeAccessAsync(Panel panel, OrganizationPerson person, Action<AuthCenterDbContext, UserApplicationAccess> change) => InDatabaseAsync(panel.Factory, async db =>
    {
        change(db, await db.UserApplicationAccesses.SingleAsync(access => access.UserId == person.Id && access.ApplicationSystemId == panel.Application));
        return await db.SaveChangesAsync();
    });

    private static Task JoinAsync(Panel panel, OrganizationPerson person) => InDatabaseAsync(panel.Factory, async db =>
    {
        db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = panel.Organization, UserId = person.Id, Role = OrganizationMemberRole.Reader, CreatedAt = DateTime.UtcNow });
        return await db.SaveChangesAsync();
    });

    private static Task<List<OrganizationInvitation>> StoredAsync(Panel panel) => InDatabaseAsync(panel.Factory, db =>
        db.OrganizationInvitations.AsNoTracking().Where(item => item.OrganizationId == panel.Organization).OrderBy(item => item.Id).ToListAsync());

    private static async Task<OrganizationInvitation> StoredAsync(Panel panel, JsonElement invitation) =>
        (await StoredAsync(panel)).Single(item => item.Id == Id(invitation));

    private static Task ChangeAsync(Panel panel, JsonElement invitation, Action<OrganizationInvitation> change) => InDatabaseAsync(panel.Factory, async db =>
    {
        change(await db.OrganizationInvitations.SingleAsync(item => item.Id == Id(invitation)));
        return await db.SaveChangesAsync();
    });

    /// <summary>As if it had been sent that long ago.</summary>
    private static Task AgeAsync(Panel panel, JsonElement invitation, TimeSpan age) =>
        ChangeAsync(panel, invitation, item => (item.CreatedAt, item.ExpiresAt) = (item.CreatedAt - age, item.ExpiresAt - age));

    /// <summary>Invitations to different addresses, canceled so that they only count for the day.</summary>
    private static Task FillAsync(Panel panel, int count, TimeSpan age) => InDatabaseAsync(panel.Factory, async db =>
    {
        var sentAt = DateTime.UtcNow - age;
        for (var number = 0; number < count; number++)
        {
            var email = NewEmail();
            db.OrganizationInvitations.Add(new OrganizationInvitation
            {
                Id = Guid.NewGuid(), OrganizationId = panel.Organization, ApplicationSystemId = panel.Application, Email = email, NormalizedEmail = email.ToUpperInvariant(),
                TokenHash = Convert.ToHexString(SHA256.HashData(Guid.NewGuid().ToByteArray())), CreatedAt = sentAt, ExpiresAt = sentAt + Week, InvitedByUserId = panel.Administrator.Id, EndedAt = DateTime.UtcNow
            });
        }
        return await db.SaveChangesAsync();
    });

    private static Task<List<AuditLog>> AuditAsync(Panel panel) => InDatabaseAsync(panel.Factory, db =>
        db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == panel.Organization).OrderBy(item => item.CreatedAt).ToListAsync());
}
