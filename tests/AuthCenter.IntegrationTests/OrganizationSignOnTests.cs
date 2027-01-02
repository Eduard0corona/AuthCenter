using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Services.Federation;
using AuthCenter.Infrastructure.Services.Organizations;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter with fake identity providers, where organizations may have their own, or not.</summary>
public sealed class OrganizationSignOnHosts : IDisposable
{
    private readonly FederationAuthCenterFactory _root = new();
    private readonly SqlServerWebApplicationFactory _sqlServerRoot = new(new Dictionary<string, string>
    {
        ["Organizations:SignOnEnabled"] = "true",
        ["Jwt:Issuer"] = HttpsAuthCenterFactory.Authority,
        ["Oidc:PublicOrigin"] = HttpsAuthCenterFactory.Authority
    });
    private readonly Lazy<WebApplicationFactory<Program>> _sqlServer;

    public OrganizationSignOnHosts()
    {
        SwitchedOn = _root.WithWebHostBuilder(builder => builder.UseSetting("Organizations:SignOnEnabled", "true"));
        // One after the other: both seed the same database.
        _ = SwitchedOn.Services;
        _ = SwitchedOff.Services;
        _sqlServer = new(() => _sqlServerRoot.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddIdentityProviders(IdentityProviders))));
    }

    public FakeIdentityProviders IdentityProviders => _root.IdentityProviders;
    public WebApplicationFactory<Program> SwitchedOn { get; }

    /// <summary>The same database without the switch, as it comes.</summary>
    public WebApplicationFactory<Program> SwitchedOff => _root;
    public WebApplicationFactory<Program> SqlServer => _sqlServer.Value;

    public void Dispose()
    {
        if (_sqlServer.IsValueCreated)
            _sqlServerRoot.Dispose();
        SwitchedOn.Dispose();
        _root.Dispose();
    }
}

/// <summary>
/// How an organization sets up its own identity provider and tries it. Who may reach which one is
/// <see cref="OrganizationIsolationTests"/>.
/// </summary>
public sealed class OrganizationSignOnTests(OrganizationSignOnHosts hosts) : IClassFixture<OrganizationSignOnHosts>
{
    private const string Invalid = "INVALID_SIGN_ON_CONNECTION";
    private const string ResultInvalid = "FEDERATION_RESULT_INVALID";
    private const string StateInvalidPath = "/login?federation_error=FEDERATION_STATE_INVALID";
    private const string Google = "accounts.google.com";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    /// <summary>An organization with a verified domain, whoever administers it and their browser, signed in to the panel.</summary>
    private sealed record Panel(WebApplicationFactory<Program> Factory, HttpClient Client, OrganizationPerson Administrator, Guid Organization, string Domain) : IDisposable
    {
        public string Route => $"/api/organizations/{Organization}/sign-on";
        public string Employee => $"ana@{Domain}";
        public void Dispose() => Client.Dispose();
    }

    // --- Saving --------------------------------------------------------------------------------

    [Fact]
    public async Task Save_KeepsTheSecret_AndNeverShowsIt()
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();

        var answers = new List<string> { Json(await SavedAsync(panel, Oidc(idp))) };
        var stored = await DraftAsync(panel);
        answers.Add(Json(await SavedAsync(panel, Oidc(idp, secret: ""))));
        answers.Add(Json(await ReadAsync(panel)));

        var draft = (await ReadAsync(panel)).GetProperty("draft");
        Assert.Equal(("Oidc", idp.Issuer, idp.ClientId, true), (Text(draft, "protocol"), Text(draft, "issuer"), Text(draft, "clientId"), draft.GetProperty("hasClientSecret").GetBoolean()));
        var again = await DraftAsync(panel);
        Assert.NotEqual(stored.Id, again.Id);
        Assert.Equal(idp.ClientSecret, Unprotected(again));
        Assert.DoesNotContain(idp.ClientSecret, stored.ProtectedClientSecret);
        Assert.All(answers, answer => AssertNoSecret(answer, idp, again));
        var audits = await AuditAsync(panel);
        Assert.Equal(["ORGANIZATION_SIGN_ON_SAVED", "ORGANIZATION_SIGN_ON_SAVED"], audits.Select(audit => audit.Action));
        Assert.All(audits, audit => AssertNoSecret(audit.MetadataJson!, idp, again));

        static void AssertNoSecret(string text, FakeOidcProvider idp, OrganizationSignOnConnection connection)
        {
            Assert.DoesNotContain(idp.ClientSecret, text);
            Assert.DoesNotContain(connection.ProtectedClientSecret!, text);
        }
    }

    /// <summary>A secret that is kept goes only where it was going: otherwise saving another address would send it there.</summary>
    [Fact]
    public async Task Save_AsksForTheSecretAgain_ForAnotherProviderOrClient()
    {
        using var panel = await PanelAsync();
        var (idp, other) = (hosts.IdentityProviders.CreateOidc(), hosts.IdentityProviders.CreateOidc());
        await ActivatedAsync(panel, idp);

        // From the live one while there is no draft.
        await AssertRefusedAsync(await SaveAsync(panel, Oidc(other, secret: null)), HttpStatusCode.BadRequest, Invalid);
        await AssertRefusedAsync(await SaveAsync(panel, Oidc(idp, secret: null, clientId: "another")), HttpStatusCode.BadRequest, Invalid);
        await SavedAsync(panel, Oidc(idp, secret: null));
        Assert.Equal(idp.ClientSecret, Unprotected(await DraftAsync(panel)));

        // From the draft, and no other, once there is one.
        await SavedAsync(panel, Oidc(other, secret: "the secret of the other"));
        await AssertRefusedAsync(await SaveAsync(panel, Oidc(idp, secret: null)), HttpStatusCode.BadRequest, Invalid);
        await SavedAsync(panel, Oidc(other, secret: " "));
        Assert.Equal("the secret of the other", Unprotected(await DraftAsync(panel)));
    }

    [Fact]
    public async Task Save_KeepsTheCertificate_OfTheSameIssuer()
    {
        using var panel = await PanelAsync();
        var (saml, other) = (NewSaml(), NewSaml());
        await SavedAsync(panel, Saml(saml));

        await SavedAsync(panel, Saml(saml, certificate: "") with { SamlSingleSignOnUrl = "https://moved.example/sso" });
        var kept = await DraftAsync(panel);
        Assert.Equal((saml.CertificatePem.Trim(), "https://moved.example/sso", null, null), (kept.SamlSigningCertificatePem!.Trim(), kept.SamlSingleSignOnUrl, kept.ClientId, kept.ProtectedClientSecret));

        await AssertRefusedAsync(await SaveAsync(panel, Saml(other, certificate: null)), HttpStatusCode.BadRequest, Invalid);
        // Nor does one protocol keep anything of the other.
        await AssertRefusedAsync(await SaveAsync(panel, Oidc(hosts.IdentityProviders.CreateOidc(), secret: null) with { Issuer = saml.EntityId }), HttpStatusCode.BadRequest, Invalid);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("query")]
    [InlineData("private")]
    [InlineData("without secret")]
    [InlineData("without client")]
    [InlineData("itself")]
    [InlineData("itself, written otherwise")]
    [InlineData("personal Microsoft accounts")]
    [InlineData("unknown protocol")]
    [InlineData("SAML: no certificate")]
    [InlineData("SAML: weak key")]
    [InlineData("SAML: http")]
    [InlineData("SAML: itself")]
    [InlineData("SAML: itself by its address")]
    [InlineData("SAML: not a URI")]
    public async Task Save_Refuses(string connection)
    {
        using var panel = await PanelAsync();
        var (oidc, saml) = (Oidc(hosts.IdentityProviders.CreateOidc()), Saml(NewSaml()));
        using var weak = TestCertificates.Create("CN=Weak", keySize: 1024);

        await AssertRefusedAsync(await SaveAsync(panel, connection switch
        {
            "http" => oidc with { Issuer = oidc.Issuer.Replace("https", "http") },
            "query" => oidc with { Issuer = $"{oidc.Issuer}/?a=b" },
            "private" => oidc with { Issuer = "https://10.0.0.1" },
            "without secret" => oidc with { ClientSecret = " " },
            "without client" => oidc with { ClientId = null },
            "itself" => oidc with { Issuer = HttpsAuthCenterFactory.Authority },
            "itself, written otherwise" => oidc with { Issuer = $"{HttpsAuthCenterFactory.Authority.ToUpperInvariant().Replace("HTTPS", "https")}:443/" },
            "personal Microsoft accounts" => oidc with { Issuer = "https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0" },
            "unknown protocol" => oidc with { Protocol = "0" },
            "SAML: no certificate" => saml with { SamlSigningCertificatePem = "-----BEGIN CERTIFICATE-----\nbm90IG9uZQ==\n-----END CERTIFICATE-----" },
            "SAML: weak key" => saml with { SamlSigningCertificatePem = weak.ExportCertificatePem() },
            "SAML: http" => saml with { SamlSingleSignOnUrl = "http://idp.example/sso" },
            "SAML: itself" => saml with { Issuer = $"{HttpsAuthCenterFactory.Authority}/saml/idp/metadata" },
            "SAML: itself by its address" => saml with { SamlSingleSignOnUrl = $"{HttpsAuthCenterFactory.Authority}/saml/idp/sso" },
            _ => saml with { Issuer = "acme" }
        }), HttpStatusCode.BadRequest, Invalid);

        Assert.Equal(JsonValueKind.Null, (await ReadAsync(panel)).GetProperty("draft").ValueKind);
        Assert.Empty(await AuditAsync(panel));
    }

    /// <summary>What is pasted may have more than the certificate.</summary>
    [Fact]
    public async Task Save_StoresOnlyTheCertificate()
    {
        using var panel = await PanelAsync();
        var saml = NewSaml();
        using var key = saml.Certificate.GetRSAPrivateKey()!;

        await SavedAsync(panel, Saml(saml, certificate: $"{key.ExportPkcs8PrivateKeyPem()}\n{saml.CertificatePem}"));

        Assert.Equal(saml.CertificatePem.Trim(), (await DraftAsync(panel)).SamlSigningCertificatePem!.Trim());
    }

    [Fact]
    public async Task CertificateExpiry_IsShown()
    {
        using var panel = await PanelAsync();
        var saml = NewSaml();

        await SavedAsync(panel, Saml(saml));

        var draft = (await ReadAsync(panel)).GetProperty("draft");
        Assert.Equal(saml.Certificate.NotAfter.ToUniversalTime(), draft.GetProperty("certificateExpiresAt").GetDateTime());
        Assert.Equal((saml.EntityId, saml.SingleSignOnUrl, false), (Text(draft, "issuer"), Text(draft, "samlSingleSignOnUrl"), draft.GetProperty("hasClientSecret").GetBoolean()));
    }

    [Fact]
    public async Task Get_SaysWhatToCopyAtTheProvider()
    {
        var reader = await CreatePersonAsync(On);
        using var panel = await PanelAsync(reader: reader);
        var application = await ApplicationAsync(panel);
        await SavedAsync(panel, Oidc(hosts.IdentityProviders.CreateOidc()));

        // A reader sees the same.
        using var client = await PanelClientAsync(On, reader);
        var seen = await DataAsync(await client.GetAsync(panel.Route));

        Assert.Equal(Json(await ReadAsync(panel)), Json(seen));
        Assert.Equal((true, true, false), (Is(seen, "isAvailable"), Is(seen, "samlAvailable"), Is(seen, "isActive")));
        Assert.Equal($"{FederationAuthCenterFactory.OidcCallbackUrl}/{panel.Organization}", Text(seen, "callbackUrl"));
        Assert.Equal((FederationAuthCenterFactory.SamlEntityId, FederationAuthCenterFactory.AcsUrl), (Text(seen, "samlEntityId"), Text(seen, "samlAcsUrl")));
        Assert.Equal([panel.Domain], seen.GetProperty("verifiedDomains").EnumerateArray().Select(item => item.GetString()));
        var listed = Assert.Single(seen.GetProperty("applications").EnumerateArray());
        Assert.Equal((application, true), (listed.GetProperty("id").GetGuid(), Is(listed, "admitsOrganizationPeople")));
    }

    [Theory]
    [InlineData("PUT", "connection")]
    [InlineData("DELETE", "draft")]
    [InlineData("POST", "activate")]
    [InlineData("PUT", "options")]
    [InlineData("POST", "deactivate")]
    public async Task Changes_AskWhoItIs(string method, string action)
    {
        using var panel = await PanelAsync();
        object body = action == "connection" ? Oidc(hosts.IdentityProviders.CreateOidc()) : Options();

        await AssertRefusedAsync(
            await panel.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), $"{panel.Route}/{action}") { Content = JsonContent.Create(body) }),
            HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");

        Assert.Empty(await AuditAsync(panel));
    }

    [Fact]
    public async Task Changes_OfWhatSomebodyElseChanged_AreRefused()
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        var loaded = Version(await ReadAsync(panel));
        var first = Version(await SavedAsync(panel, Oidc(idp) with { Version = loaded }));

        // Neither somebody who saw nothing set up, nor somebody who saw the first.
        await AssertRefusedAsync(await SaveAsync(panel, Oidc(idp) with { Version = loaded }), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");
        var second = Version(await SavedAsync(panel, Oidc(idp) with { Version = first }));
        await TestedAsync(panel, idp);
        await AssertRefusedAsync(await ActivateAsync(panel, Options() with { Version = first }), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");
        // Trying it changes nothing that the page shows as its own.
        var active = Version(await DataAsync(await ActivateAsync(panel, Options() with { Version = second })));
        await AssertRefusedAsync(await ChangeAsync(panel, HttpMethod.Put, "options", Options() with { Version = second }), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");
        await DataAsync(await ChangeAsync(panel, HttpMethod.Put, "options", Options() with { Version = active }));
    }

    // --- Trying it -----------------------------------------------------------------------------

    [Theory]
    [InlineData("Oidc")]
    [InlineData("Saml2")]
    public async Task Test_ShowsWhoCame_AndSignsNobodyIn(string protocol)
    {
        using var panel = await PanelAsync();
        var (idp, saml) = (hosts.IdentityProviders.CreateOidc(), NewSaml());
        await SavedAsync(panel, protocol == "Oidc" ? Oidc(idp) : Saml(saml));
        var before = await PeopleAsync();

        var start = await StartedAsync(panel);
        var callback = protocol == "Oidc" ? await AnswerAsync(panel, idp.SignIn(start, Employee(panel))) : await AnswerAsync(panel, saml, start, panel.Employee);
        var tested = await DataAsync(await CompleteAsync(panel, Handle(panel, callback)));

        Assert.Equal((true, panel.Employee, protocol == "Oidc" ? "Ana Ruiz" : "SAML User"), (Is(tested, "succeeded"), Text(tested, "email"), Text(tested, "name")));
        Assert.Equal(JsonValueKind.Null, tested.GetProperty("errorCode").ValueKind);
        Assert.Equal(before, await PeopleAsync());
        var draft = (await ReadAsync(panel)).GetProperty("draft");
        Assert.Equal(panel.Employee, Text(draft, "testedEmail"));
        Assert.InRange(draft.GetProperty("testedAt").GetDateTime(), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        Assert.False(Is(await ReadAsync(panel), "isActive"));

        Task<string> PeopleAsync() => InDatabaseAsync(On, async db => Json(new
        {
            Users = await db.Users.IgnoreQueryFilters().CountAsync(), Sessions = await db.RefreshTokens.CountAsync(),
            Identities = await db.ExternalIdentityProviders.IgnoreQueryFilters().CountAsync(), Accesses = await db.UserApplicationAccesses.CountAsync()
        }));
    }

    [Fact]
    public async Task Test_FromAnotherBrowser_OrAdministrator_IsRefused()
    {
        var colleague = await CreatePersonAsync(On);
        using var panel = await PanelAsync(administrator: colleague);
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        var handle = Handle(panel, await AnswerAsync(panel, idp.SignIn(await StartedAsync(panel), Employee(panel))));

        using var elsewhere = await BrowserAsync(On, panel.Administrator);
        await AssertRefusedAsync(await elsewhere.PostAsJsonAsync($"{panel.Route}/test/complete", new { handle }), HttpStatusCode.BadRequest, "INTERACTION_BINDING_MISMATCH");
        // Even with that of the one who started it: another test of their own gives it to them, and then it is of this browser.
        await StartedAsync(panel with { Client = elsewhere });
        await AssertRefusedAsync(await elsewhere.PostAsJsonAsync($"{panel.Route}/test/complete", new { handle }), HttpStatusCode.BadRequest, "INTERACTION_BINDING_MISMATCH");

        var session = panel.Client.DefaultRequestHeaders.Authorization;
        using (var theirs = await BrowserAsync(On, colleague))
            panel.Client.DefaultRequestHeaders.Authorization = theirs.DefaultRequestHeaders.Authorization;
        await AssertRefusedAsync(await CompleteAsync(panel, handle), HttpStatusCode.BadRequest, ResultInvalid);
        Assert.Null((await DraftAsync(panel)).TestedAt);
        Assert.Equal(2, await InDatabaseAsync(On, db => db.AuditLogs.CountAsync(item => item.Action == "FEDERATION_BINDING_MISMATCH" && item.EntityId == panel.Organization.ToString())));

        // None of it spent it, and it serves once.
        panel.Client.DefaultRequestHeaders.Authorization = session;
        Assert.True(Is(await DataAsync(await CompleteAsync(panel, handle)), "succeeded"));
        await AssertRefusedAsync(await CompleteAsync(panel, handle), HttpStatusCode.BadRequest, ResultInvalid);
        await AssertRefusedAsync(await CompleteAsync(panel, ""), HttpStatusCode.BadRequest, ResultInvalid);
    }

    /// <summary>The same person administers both: the result says of which one it is.</summary>
    [Fact]
    public async Task Test_OfAnotherOrganization_IsRefused()
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        var other = panel with { Organization = await CreateOrganizationAsync(On, panel.Administrator) };
        await SavedAsync(other, Oidc(idp));
        var handle = Handle(panel, await AnswerAsync(panel, idp.SignIn(await StartedAsync(panel), Employee(panel))));

        await AssertRefusedAsync(await CompleteAsync(other, handle), HttpStatusCode.BadRequest, ResultInvalid);

        Assert.Null((await DraftAsync(other)).TestedAt);
        Assert.True(Is(await DataAsync(await CompleteAsync(panel, handle)), "succeeded"));
    }

    [Theory]
    [InlineData("no email", "ORGANIZATION_EMAIL_MISSING")]
    [InlineData("name that is no address", "ORGANIZATION_EMAIL_MISSING")]
    [InlineData("another domain", "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    [InlineData("domain that ends like it", "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    [InlineData("personal Google account", "ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED")]
    [InlineData("Google account of another company", "ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED")]
    public async Task Test_SaysWhy(string identity, string code)
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc(identity.Contains("Google") ? Google : null);
        await SavedAsync(panel, Oidc(idp));
        var employee = Employee(panel);
        var user = identity switch
        {
            "no email" => employee with { Email = null },
            "name that is no address" => employee with { Email = null, PreferredUserName = "ana" },
            "another domain" => employee with { Email = "ana@another.example" },
            "domain that ends like it" => employee with { Email = $"ana@not{panel.Domain}" },
            "personal Google account" => employee,
            _ => employee with { HostedDomain = "another.example" }
        };

        var tested = await TestAsync(panel, idp, user);

        // It is the address that arrived, so that it can be put right.
        Assert.Equal((false, code, user.Email ?? user.PreferredUserName, "Ana Ruiz"), (Is(tested, "succeeded"), Text(tested, "errorCode"), tested.GetProperty("email").GetString(), Text(tested, "name")));
        Assert.Null((await DraftAsync(panel)).TestedAt);
        await AssertRefusedAsync(await ActivateAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_TESTED");
        var audit = (await AuditAsync(panel)).Single(item => item.Action == "ORGANIZATION_SIGN_ON_TESTED");
        Assert.Equal((false, code), (Is(Parsed(audit.MetadataJson!), "succeeded"), Text(Parsed(audit.MetadataJson!), "errorCode")));
    }

    [Fact]
    public async Task Test_AcceptsAWorkspaceAccount_AndAUserNameThatIsAnAddress()
    {
        using var panel = await PanelAsync();
        var google = hosts.IdentityProviders.CreateOidc(Google);
        await SavedAsync(panel, Oidc(google));
        Assert.True(Is(await TestAsync(panel, google, Employee(panel) with { HostedDomain = panel.Domain }), "succeeded"));

        // As Entra does with an account without a mailbox.
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        var tested = await TestAsync(panel, idp, Employee(panel) with { Email = null, EmailVerified = null, PreferredUserName = $"Ana@MX.{panel.Domain.ToUpperInvariant()}" });
        Assert.Equal((true, $"Ana@MX.{panel.Domain.ToUpperInvariant()}"), (Is(tested, "succeeded"), Text(tested, "email")));
    }

    [Theory]
    [InlineData("access_denied", "FEDERATION_CANCELLED")]
    [InlineData("server_error", "FEDERATION_UPSTREAM_ERROR")]
    [InlineData(null, "OIDC_CODE_REJECTED")]
    public async Task Test_ThatFailsAtTheProvider_SaysWhyInThePanel(string? error, string code)
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        var state = QueryHelpers.ParseQuery(new Uri(await StartedAsync(panel)).Query)["state"].ToString();

        var callback = await AnswerAsync(panel, QueryHelpers.AddQueryString($"{FederationAuthCenterFactory.OidcCallbackUrl}/{panel.Organization}", new Dictionary<string, string?>
        {
            ["state"] = state, ["error"] = error, ["code"] = error is null ? "made-up" : null
        }));
        var tested = await DataAsync(await CompleteAsync(panel, Handle(panel, callback)));

        Assert.Equal((false, code), (Is(tested, "succeeded"), Text(tested, "errorCode")));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (tested.GetProperty("email").ValueKind, tested.GetProperty("name").ValueKind));
    }

    [Fact]
    public async Task Test_WithTheCertificateOfAnother_SaysWhyInThePanel()
    {
        using var panel = await PanelAsync();
        var saml = NewSaml();
        await SavedAsync(panel, Saml(saml, certificate: NewSaml().CertificatePem));

        var tested = await DataAsync(await CompleteAsync(panel, Handle(panel, await AnswerAsync(panel, saml, await StartedAsync(panel), panel.Employee))));

        Assert.Equal((false, "INVALID_SAML_SIGNATURE"), (Is(tested, "succeeded"), Text(tested, "errorCode")));
    }

    /// <summary>What was tried is what was saved then, not what somebody saved meanwhile.</summary>
    [Theory]
    [InlineData("before the answer")]
    [InlineData("after the answer")]
    public async Task Test_OfWhatWasSavedBefore_DoesNotCount(string when)
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        var answer = idp.SignIn(await StartedAsync(panel), Employee(panel));
        if (when == "before the answer")
            await SavedAsync(panel, Oidc(idp));
        var handle = Handle(panel, await AnswerAsync(panel, answer));
        if (when == "after the answer")
            await SavedAsync(panel, Oidc(idp));

        var tested = await DataAsync(await CompleteAsync(panel, handle));

        Assert.Equal((false, "FEDERATION_PROVIDER_NOT_FOUND"), (Is(tested, "succeeded"), Text(tested, "errorCode")));
        Assert.Equal(when == "before the answer" ? 0 : 1, idp.TokenRequests);
        Assert.Null((await DraftAsync(panel)).TestedAt);
    }

    /// <summary>A test signs nobody in and links nothing, and no sign-in counts as a test.</summary>
    [Fact]
    public async Task Results_ServeOnlyForWhatTheyAre()
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        var ofATest = Handle(panel, await AnswerAsync(panel, idp.SignIn(await StartedAsync(panel), Employee(panel))));
        var ours = hosts.IdentityProviders.CreateOidc();
        var provider = await InternalProviderAsync(ours);
        var signIn = await AnswerAsync(panel, ours.SignIn(await StartInternalAsync(panel, provider), Employee(panel)));
        var ofASignIn = QueryHelpers.ParseQuery(signIn.Headers.Location!.OriginalString.Split('?')[1])["federation_result"].ToString();
        Assert.NotEmpty(ofASignIn);

        var redeemed = await panel.Client.PostAsJsonAsync("/ui-api/session/federation/complete", new { handle = ofATest });
        Assert.Equal((HttpStatusCode.Unauthorized, ResultInvalid), (redeemed.StatusCode, await ErrorCodeAsync(redeemed)));
        await AssertRefusedAsync(await panel.Client.PostAsJsonAsync("/ui-api/session/federation/link", new { handle = ofATest }), HttpStatusCode.BadRequest, ResultInvalid);
        await AssertRefusedAsync(await CompleteAsync(panel, ofASignIn), HttpStatusCode.BadRequest, ResultInvalid);

        // And each one does serve for its own.
        Assert.True(Is(await DataAsync(await CompleteAsync(panel, ofATest)), "succeeded"));
        Assert.Equal(HttpStatusCode.OK, (await panel.Client.PostAsJsonAsync("/ui-api/session/federation/complete", new { handle = ofASignIn })).StatusCode);
    }

    /// <summary>Only that client keeps to public addresses whatever the operator allows: see <see cref="PrivateAddress_IsNeverVisited"/>.</summary>
    [Fact]
    public async Task ProviderOfAnOrganization_IsVisitedOnlyThroughItsOwnClient()
    {
        using var panel = await PanelAsync();
        var (idp, ours) = (hosts.IdentityProviders.CreateOidc(), hosts.IdentityProviders.CreateOidc());
        await SavedAsync(panel, Oidc(idp));

        await TestedAsync(panel, idp);
        await AnswerAsync(panel, ours.SignIn(await StartInternalAsync(panel, await InternalProviderAsync(ours)), Employee(panel)));

        string[] everything = ["/.well-known/openid-configuration", "/jwks", "/token"];
        Assert.Equal(everything.Select(path => (FederationMetadataCache.OrganizationHttpClientName, path)), idp.Visits);
        Assert.Equal(everything.Select(path => (FederationMetadataCache.HttpClientName, path)), ours.Visits);
    }

    [Fact]
    public async Task Callback_OfAnotherOrganization_IsRefused()
    {
        using var panel = await PanelAsync();
        using var other = await PanelAsync();
        var (idp, ours) = (hosts.IdentityProviders.CreateOidc(), hosts.IdentityProviders.CreateOidc());
        await SavedAsync(panel, Oidc(idp));
        var provider = await InternalProviderAsync(ours);
        var ourCallback = FederationAuthCenterFactory.OidcCallbackUrl;

        var theirs = idp.SignIn(await StartedAsync(panel), Employee(panel));
        Assert.StartsWith($"{ourCallback}/{panel.Organization}?", theirs);
        Assert.Equal(StateInvalidPath, Location(await AnswerAsync(panel, theirs.Replace(panel.Organization.ToString(), other.Organization.ToString()))));
        // It was spent: nor does it serve where it was for.
        Assert.Equal(StateInvalidPath, Location(await AnswerAsync(panel, theirs)));
        Assert.Equal(StateInvalidPath, Location(await AnswerAsync(panel, idp.SignIn(await StartedAsync(panel), Employee(panel)).Replace($"/{panel.Organization}?", "?"))));
        var internalOne = ours.SignIn(await StartInternalAsync(panel, provider), Employee(panel));
        Assert.StartsWith($"{ourCallback}?", internalOne);
        Assert.Equal(StateInvalidPath, Location(await AnswerAsync(panel, internalOne.Replace("?", $"/{panel.Organization}?"))));

        Assert.Equal((0, 0), (idp.TokenRequests, ours.TokenRequests));
    }

    [Theory]
    [InlineData("switched off")]
    [InlineData("suspended")]
    public async Task Callback_WhenItNoLongerServes_VisitsNobody(string why)
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        var answer = idp.SignIn(await StartedAsync(panel), Employee(panel));
        if (why == "suspended")
            await SetStatusAsync(On, panel.Organization, OrganizationStatus.Suspended);

        Handle(panel, await AnswerAsync(why == "switched off" ? panel with { Factory = hosts.SwitchedOff } : panel, answer));

        Assert.Equal(0, idp.TokenRequests);
    }

    [Fact]
    public async Task Test_OfNothing_OrOfAProviderThatDoesNotAnswer_DoesNotStart()
    {
        using var panel = await PanelAsync();
        await AssertRefusedAsync(await panel.Client.PostAsync($"{panel.Route}/test", null), HttpStatusCode.Conflict, "SIGN_ON_NOT_CONFIGURED");

        await SavedAsync(panel, Oidc(hosts.IdentityProviders.CreateOidc()) with { Issuer = $"https://{Guid.NewGuid():N}.example" });
        await AssertRefusedAsync(await panel.Client.PostAsync($"{panel.Route}/test", null), HttpStatusCode.BadRequest, "OIDC_DISCOVERY_FAILED");
    }

    // --- Turning it on and off -----------------------------------------------------------------

    [Fact]
    public async Task Activate_NeedsADomain_AndATest()
    {
        using var panel = await PanelAsync(withDomain: false);
        var idp = hosts.IdentityProviders.CreateOidc();
        await AssertRefusedAsync(await ActivateAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_CONFIGURED");
        await SavedAsync(panel, Oidc(idp));

        await AssertRefusedAsync(await ActivateAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NEEDS_DOMAIN");
        await AddDomainAsync(panel, panel.Domain);
        await AssertRefusedAsync(await ActivateAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_TESTED");
        await TestedAsync(panel, idp);
        await SavedAsync(panel, Oidc(idp));
        await AssertRefusedAsync(await ActivateAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_TESTED");
        Assert.Null(await LiveAsync(panel));

        await TestedAsync(panel, idp);
        var active = await DataAsync(await ActivateAsync(panel, Options() with { IsRequired = true, CountsAsSecondFactor = true }));

        Assert.Equal((true, true, true), (Is(active, "isActive"), Is(active, "isRequired"), Is(active, "countsAsSecondFactor")));
        Assert.Equal((idp.Issuer, JsonValueKind.Null), (Text(active.GetProperty("live"), "issuer"), active.GetProperty("draft").ValueKind));
        Assert.Equal(idp.Issuer, (await LiveAsync(panel))!.Issuer);
    }

    [Fact] public Task Draft_LeavesTheLiveOneAlone() => CheckDraftAsync(On);
    /// <summary>Where only one row of each kind fits, and the swap has to respect it at every moment.</summary>
    [RelationalFact] public Task Draft_LeavesTheLiveOneAlone_OnSqlServer() => CheckDraftAsync(hosts.SqlServer);

    private async Task CheckDraftAsync(WebApplicationFactory<Program> factory)
    {
        using var panel = await PanelAsync(factory);
        var (idp, other) = (hosts.IdentityProviders.CreateOidc(), hosts.IdentityProviders.CreateOidc());
        await ActivatedAsync(panel, idp);
        var live = await LiveAsync(panel);

        await SavedAsync(panel, Oidc(other, secret: "a mistake"));
        await SavedAsync(panel, Oidc(other));
        Assert.Equal(Json(live), Json(await LiveAsync(panel)));
        // What is tried is the draft.
        await TestedAsync(panel, other);
        Assert.Equal(Json(live), Json(await LiveAsync(panel)));
        var draft = await DraftAsync(panel);

        var active = await DataAsync(await ActivateAsync(panel));

        Assert.Equal((other.Issuer, JsonValueKind.Null), (Text(active.GetProperty("live"), "issuer"), active.GetProperty("draft").ValueKind));
        var left = Assert.Single(await ConnectionsAsync(panel));
        Assert.Equal((draft.Id, true, other.Issuer), (left.Id, left.IsLive, left.Issuer));
        Assert.Equal(left.Id, (await LiveAsync(panel))!.Id);
        // With no draft, the one that works can be tried too.
        await TestedAsync(panel, other);
    }

    [Fact]
    public async Task Activate_OpensOnlyTheChosenApplications()
    {
        using var panel = await PanelAsync();
        using var elsewhere = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        var (shop, payroll, foreign) = (await ApplicationAsync(panel), await ApplicationAsync(panel), await ApplicationAsync(elsewhere));
        await SavedAsync(panel, Oidc(idp));
        await TestedAsync(panel, idp);
        var before = await ApplicationsAsync();

        await AssertRefusedAsync(await ActivateAsync(panel, Options(shop, foreign)), HttpStatusCode.NotFound, "APPLICATION_NOT_FOUND");
        Assert.Equal(before, await ApplicationsAsync());
        Assert.Null(await LiveAsync(panel));

        await DataAsync(await ActivateAsync(panel, Options(shop)));
        Assert.Equal((true, false, true), (await AdmitsAsync(shop), await AdmitsAsync(payroll), await AdmitsAsync(foreign)));
        // Whoever has the page of that application open does not put back what it says.
        Assert.NotEqual(before, await ApplicationsAsync());

        await AssertRefusedAsync(await ChangeAsync(panel, HttpMethod.Put, "options", Options(payroll, foreign)), HttpStatusCode.NotFound, "APPLICATION_NOT_FOUND");
        var changed = await DataAsync(await ChangeAsync(panel, HttpMethod.Put, "options", Options(payroll) with { IsRequired = true }));
        Assert.Equal((false, true, true), (await AdmitsAsync(shop), await AdmitsAsync(payroll), await AdmitsAsync(foreign)));
        Assert.Equal((true, true, false), (Is(changed, "isActive"), Is(changed, "isRequired"), Is(changed, "countsAsSecondFactor")));
        Assert.Equal([(shop, false), (payroll, true)], changed.GetProperty("applications").EnumerateArray()
            .Select(item => (item.GetProperty("id").GetGuid(), Is(item, "admitsOrganizationPeople"))).OrderBy(item => item.Item2));

        Task<bool> AdmitsAsync(Guid application) => InDatabaseAsync(On, db =>
            db.ApplicationRegistrationSettings.Where(item => item.ApplicationSystemId == application).Select(item => item.AdmitsOrganizationPeople).SingleAsync());
        Task<string> ApplicationsAsync() => InDatabaseAsync(On, async db => Json(await db.ApplicationSystems.Where(item => item.OrganizationId == panel.Organization)
            .OrderBy(item => item.Id).Select(item => new { item.Id, item.Version, item.RegistrationSettings!.AdmitsOrganizationPeople }).ToListAsync()));
    }

    [Fact]
    public async Task Options_NeedItToBeActive()
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));
        await AssertRefusedAsync(await ChangeAsync(panel, HttpMethod.Put, "options", Options()), HttpStatusCode.Conflict, "SIGN_ON_NOT_CONFIGURED");
    }

    [Fact]
    public async Task Deactivate_StopsIt_AndItCanBeTurnedOnAgain()
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        // Nothing to turn off: there is nothing to tell either.
        await DataAsync(await DeactivateAsync(panel));
        Assert.Empty(await AuditAsync(panel));
        await ActivatedAsync(panel, idp);

        var off = await DataAsync(await DeactivateAsync(panel));
        Assert.Equal((false, idp.Issuer), (Is(off, "isActive"), Text(off.GetProperty("live"), "issuer")));
        Assert.Null(await LiveAsync(panel));
        await DataAsync(await DeactivateAsync(panel));

        // It was tried already, and it is the same.
        await DataAsync(await ActivateAsync(panel));
        Assert.Equal(idp.Issuer, (await LiveAsync(panel))!.Issuer);
        Assert.Equal(
            ["ORGANIZATION_SIGN_ON_SAVED", "ORGANIZATION_SIGN_ON_TESTED", "ORGANIZATION_SIGN_ON_ACTIVATED", "ORGANIZATION_SIGN_ON_DEACTIVATED", "ORGANIZATION_SIGN_ON_ACTIVATED"],
            (await AuditAsync(panel)).Select(audit => audit.Action));
    }

    /// <summary>The provider fails while somebody was preparing another one, and recovers: what worked comes back as it was.</summary>
    [Fact]
    public async Task DiscardedDraft_LetsTheOneThatWorkedComeBack()
    {
        using var panel = await PanelAsync();
        var (idp, other) = (hosts.IdentityProviders.CreateOidc(), hosts.IdentityProviders.CreateOidc());
        await ActivatedAsync(panel, idp);
        var live = await LiveAsync(panel);
        await SavedAsync(panel, Oidc(other));
        await DataAsync(await DeactivateAsync(panel));
        await AssertRefusedAsync(await ActivateAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_TESTED");

        var before = Version(await ReadAsync(panel));
        var discarded = await DataAsync(await DiscardAsync(panel));

        Assert.Equal((false, idp.Issuer, JsonValueKind.Null, before + 1),
            (Is(discarded, "isActive"), Text(discarded.GetProperty("live"), "issuer"), discarded.GetProperty("draft").ValueKind, Version(discarded)));
        await DataAsync(await ActivateAsync(panel, Options() with { Version = Version(discarded) }));
        Assert.Equal(Json(live), Json(await LiveAsync(panel)));
        Assert.Single(await AuditAsync(panel), audit => audit.Action == "ORGANIZATION_SIGN_ON_TESTED");
    }

    [Fact]
    public async Task DiscardedDraft_LeavesTheActiveOneOn_AndTellsNobody()
    {
        using var panel = await PanelAsync();
        await ActivatedAsync(panel, hosts.IdentityProviders.CreateOidc());
        var live = await LiveAsync(panel);
        await SavedAsync(panel, Oidc(hosts.IdentityProviders.CreateOidc()));
        var told = await ToldAsync();

        Assert.True(Is(await DataAsync(await DiscardAsync(panel)), "isActive"));

        Assert.Equal(Json(live), Json(await LiveAsync(panel)));
        Assert.Equal(told, await ToldAsync());
        var activity = await DataAsync(await panel.Client.GetAsync($"/api/organizations/{panel.Organization}/activity"));
        Assert.Equal("SignOnDraftDiscarded", Text(activity.GetProperty("events")[0], "kind"));
        // Nothing else to discard, and the one that works is not a draft.
        await AssertRefusedAsync(await DiscardAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_CONFIGURED");
        Assert.Equal(Json(live), Json(await LiveAsync(panel)));

        async Task<int> ToldAsync() => (await MailAsync(On)).Count(item => item.ActionUrl?.Contains(panel.Organization.ToString()) == true);
    }

    [Fact]
    public async Task DiscardedDraft_OfWhoHadNothingElse_LeavesNothing()
    {
        using var panel = await PanelAsync();
        var nothing = await ReadAsync(panel);
        await AssertRefusedAsync(await DiscardAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_CONFIGURED");
        var idp = hosts.IdentityProviders.CreateOidc();
        await SavedAsync(panel, Oidc(idp));

        var discarded = await DataAsync(await DiscardAsync(panel));

        // All but the version, which goes on, so that no page from before overwrites what comes next.
        Assert.Equal(Json(nothing).Replace("\"version\":0", "\"version\":2"), Json(discarded));
        Assert.Empty(await ConnectionsAsync(panel));
        await AssertRefusedAsync(await ActivateAsync(panel), HttpStatusCode.Conflict, "SIGN_ON_NOT_CONFIGURED");
        await AssertRefusedAsync(await panel.Client.PostAsync($"{panel.Route}/test", null), HttpStatusCode.Conflict, "SIGN_ON_NOT_CONFIGURED");
        // Nor does its secret stay anywhere to go on from.
        await AssertRefusedAsync(await SaveAsync(panel, Oidc(idp, secret: null)), HttpStatusCode.BadRequest, Invalid);
    }

    [Theory]
    [InlineData("before the answer")]
    [InlineData("after the answer")]
    public async Task DiscardedDraft_WithATestUnderWay_WritesNothing(string when)
    {
        using var panel = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await ActivatedAsync(panel, idp);
        await SavedAsync(panel, Oidc(idp));
        var answer = idp.SignIn(await StartedAsync(panel), Employee(panel));
        if (when == "before the answer")
            await DataAsync(await DiscardAsync(panel));
        var handle = Handle(panel, await AnswerAsync(panel, answer));
        if (when == "after the answer")
            await DataAsync(await DiscardAsync(panel));
        var before = await StoredAsync();

        var tested = await DataAsync(await CompleteAsync(panel, handle));

        Assert.Equal((false, "FEDERATION_PROVIDER_NOT_FOUND"), (Is(tested, "succeeded"), Text(tested, "errorCode")));
        Assert.Equal(before, await StoredAsync());

        async Task<string> StoredAsync() => Json(new { Connections = await ConnectionsAsync(panel), Audits = (await AuditAsync(panel)).Count });
    }

    [Fact]
    public async Task Live_IsOfAnActiveOrganization_WithTheSwitchOn()
    {
        using var panel = await PanelAsync();
        await ActivatedAsync(panel, hosts.IdentityProviders.CreateOidc());

        Assert.NotNull(await LiveAsync(panel));
        Assert.Null(await LiveAsync(panel with { Factory = hosts.SwitchedOff }));
        await SetStatusAsync(On, panel.Organization, OrganizationStatus.Suspended);
        Assert.Null(await LiveAsync(panel));
    }

    [Fact]
    public async Task LastVerifiedDomain_StaysWhileActive()
    {
        using var panel = await PanelAsync();
        var first = await InDatabaseAsync(On, db => db.OrganizationDomains.Where(domain => domain.OrganizationId == panel.Organization).Select(domain => domain.Id).SingleAsync());
        var pending = await AddDomainAsync(panel, $"{Guid.NewGuid():N}.example", verified: false);
        await ActivatedAsync(panel, hosts.IdentityProviders.CreateOidc());

        await AssertRefusedAsync(await RemoveAsync(first), HttpStatusCode.Conflict, "SIGN_ON_IN_USE");
        // One that proves nothing holds nothing.
        await DataOrNothingAsync(await RemoveAsync(pending));
        var second = await AddDomainAsync(panel, $"{Guid.NewGuid():N}.example");
        await DataOrNothingAsync(await RemoveAsync(first));

        await AssertRefusedAsync(await RemoveAsync(second), HttpStatusCode.Conflict, "SIGN_ON_IN_USE");
        await DataAsync(await DeactivateAsync(panel));
        await DataOrNothingAsync(await RemoveAsync(second));

        Task<HttpResponseMessage> RemoveAsync(Guid domain) => panel.Client.DeleteAsync($"/api/organizations/{panel.Organization}/domains/{domain}");
        static async Task DataOrNothingAsync(HttpResponseMessage response) => Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SwitchedOff_SavesNothing()
    {
        using var on = await PanelAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        await ActivatedAsync(on, idp);
        await SavedAsync(on, Oidc(idp));
        var handle = Handle(on, await AnswerAsync(on, idp.SignIn(await StartedAsync(on), Employee(on))));
        var before = await StoredAsync();
        using var browser = await BrowserAsync(hosts.SwitchedOff, on.Administrator);
        var off = on with { Factory = hosts.SwitchedOff, Client = browser };

        var seen = await ReadAsync(off);
        Assert.Equal((false, false, false), (Is(seen, "isAvailable"), Is(seen, "samlAvailable"), Is(seen, "isActive")));
        Assert.All(new[] { "live", "draft", "callbackUrl", "samlEntityId", "samlAcsUrl" }, name => Assert.Equal(JsonValueKind.Null, seen.GetProperty(name).ValueKind));
        Assert.All(new[] { "verifiedDomains", "applications" }, name => Assert.Empty(seen.GetProperty(name).EnumerateArray()));
        foreach (var refused in new[]
        {
            await SaveAsync(off, Oidc(idp)), await off.Client.PostAsync($"{off.Route}/test", null), await CompleteAsync(off, handle),
            await ActivateAsync(off), await ChangeAsync(off, HttpMethod.Put, "options", Options())
        })
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "SIGN_ON_NOT_AVAILABLE");
        Assert.Equal(before, await StoredAsync());

        // Stopping is still possible, for when the switch comes back.
        Assert.Equal(HttpStatusCode.OK, (await DiscardAsync(off)).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(on)).GetProperty("draft").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await DeactivateAsync(off)).StatusCode);
        Assert.False(Is(await ReadAsync(on), "isActive"));

        async Task<string> StoredAsync() => Json(new { Connections = await ConnectionsAsync(on), Audits = (await AuditAsync(on)).Count });
    }

    // --- Who hears of it -----------------------------------------------------------------------

    [Fact]
    public async Task EveryChange_IsToldToTheAdministrators()
    {
        var (colleague, reader) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        using var panel = await PanelAsync(reader: reader, administrator: colleague);
        var idp = hosts.IdentityProviders.CreateOidc();
        var name = await InDatabaseAsync(On, db => db.Organizations.Where(item => item.Id == panel.Organization).Select(item => item.Name).SingleAsync());

        await ActivatedAsync(panel, idp);
        await DataAsync(await ChangeAsync(panel, HttpMethod.Put, "options", Options() with { IsRequired = true }));
        await AssertRefusedAsync(await SaveAsync(panel, Oidc(idp) with { Issuer = "https://10.0.0.1" }), HttpStatusCode.BadRequest, Invalid);
        await DataAsync(await DeactivateAsync(panel));

        var mail = (await MailAsync(On)).Where(item => item.ActionUrl == $"{HttpsAuthCenterFactory.Authority}/empresas/{panel.Organization}/inicio-de-sesion").ToList();
        foreach (var person in new[] { panel.Administrator, colleague })
        {
            var received = mail.Where(item => item.ToEmail == person.Email).ToList();
            Assert.Equal(4, received.Count);
            Assert.Equal(4, received.Select(item => item.ApplicationName).Distinct().Count());
            Assert.All(received, item => Assert.Contains(name, item.Secret));
            Assert.All(received, item => Assert.Contains(panel.Administrator.Email, item.Secret));
            Assert.All(received, item => Assert.DoesNotContain(idp.ClientSecret, item.Secret));
        }
        Assert.Equal(8, mail.Count);
        Assert.Contains(mail, item => item.Secret == $"{panel.Administrator.Email} guardó un proveedor de identidad en la empresa «{name}». Sirve para que sus personas entren con él a las " +
            "aplicaciones de la empresa. Todavía no cambia nada: antes hay que probarlo y activarlo. Si no esperabas este cambio, revísalo en «Inicio de sesión».");

        // And it is in the activity, by who did it.
        var activity = await DataAsync(await panel.Client.GetAsync($"/api/organizations/{panel.Organization}/activity"));
        Assert.Equal(["SignOnDeactivated", "SignOnChanged", "SignOnActivated", "SignOnTested", "SignOnSaved"], activity.GetProperty("events").EnumerateArray().Select(item => Text(item, "kind")));
        Assert.All(activity.GetProperty("events").EnumerateArray(), item => Assert.Equal(panel.Administrator.Email, Text(item.GetProperty("actor"), "email")));
    }

    [Fact]
    public async Task AnEmailThatFails_DoesNotUndoTheChange()
    {
        await using var host = On.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IEmailService>(_ => DispatchProxy.Create<IEmailService, OrganizationAdministrationTests.Unavailable>()))));
        using var panel = await PanelAsync(host);

        await ActivatedAsync(panel, hosts.IdentityProviders.CreateOidc());

        Assert.NotNull(await LiveAsync(panel));
    }

    /// <summary>The change is repeated and finds itself made: it is still the one that has to tell, and is no conflict with itself.</summary>
    [RelationalFact]
    public async Task ACommitWhoseAnswerIsLost_IsMadeOnce_AndTold()
    {
        var lost = new LostCommit();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(lost))));
        using var panel = await PanelAsync(host);
        var idp = hosts.IdentityProviders.CreateOidc();
        var version = Version(await SavedAsync(panel, Oidc(idp)));
        // The test too, which is recorded once.
        lost.Next = db => db.ChangeTracker.Entries<OrganizationSignOnConnection>().Any(entry => entry.Entity.TestedAt is not null);
        await TestedAsync(panel, idp);
        Assert.Null(lost.Next);
        Assert.Single(await AuditAsync(panel), audit => audit.Action == "ORGANIZATION_SIGN_ON_TESTED");
        lost.Next = db => db.ChangeTracker.Entries<OrganizationSignOn>().Any(entry => entry.Entity.IsActive);

        var active = await DataAsync(await ActivateAsync(panel, Options() with { Version = version }));

        Assert.Null(lost.Next);
        Assert.Equal((true, version + 1), (Is(active, "isActive"), Version(active)));
        Assert.Single(await AuditAsync(panel), audit => audit.Action == "ORGANIZATION_SIGN_ON_ACTIVATED");
        Assert.Equal(2, (await MailAsync(host)).Count(item => item.ToEmail == panel.Administrator.Email && item.ActionUrl!.Contains(panel.Organization.ToString())));

        // Once more, without anybody to tell: the draft that is not there any more is not one that never was.
        await SavedAsync(panel, Oidc(idp));
        lost.Next = db => db.ChangeTracker.Entries<AuditLog>().Any(entry => entry.Entity.Action == "ORGANIZATION_SIGN_ON_DRAFT_DISCARDED");
        Assert.Equal(JsonValueKind.Null, (await DataAsync(await DiscardAsync(panel))).GetProperty("draft").ValueKind);
        Assert.Null(lost.Next);
        Assert.Single(await AuditAsync(panel), audit => audit.Action == "ORGANIZATION_SIGN_ON_DRAFT_DISCARDED");
    }

    [Fact]
    public async Task Changes_AreLimitedPerPerson()
    {
        using var host = On.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var panel = await PanelAsync(host);
        using var other = await PanelAsync(host);
        (HttpMethod Method, string Action)[] changes =
            [(HttpMethod.Put, "connection"), (HttpMethod.Post, "test"), (HttpMethod.Post, "test/complete"), (HttpMethod.Post, "activate"), (HttpMethod.Put, "options")];
        (HttpMethod Method, string Action)[] stops = [(HttpMethod.Post, "deactivate"), (HttpMethod.Delete, "draft")];

        // Whatever they answer, they all count together.
        for (var number = 0; number < 30; number++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await SendAsync(panel, changes[number % changes.Length]));

        foreach (var change in changes)
            Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(panel, change));
        // Whoever spent them trying to put a provider right can still turn it off. That has a limit of its own.
        await DataAsync(await DeactivateAsync(panel));
        for (var number = 1; number < 30; number++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await SendAsync(panel, stops[number % stops.Length]));
        foreach (var stop in stops)
            Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(panel, stop));
        Assert.Equal(HttpStatusCode.OK, (await panel.Client.GetAsync(panel.Route)).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await SendAsync(other, changes[0]));

        static async Task<HttpStatusCode> SendAsync(Panel panel, (HttpMethod Method, string Action) change) =>
            (await panel.Client.SendAsync(new HttpRequestMessage(change.Method, $"{panel.Route}/{change.Action}") { Content = JsonContent.Create(new { }) })).StatusCode;
    }

    // --- The rules -----------------------------------------------------------------------------

    [Theory]
    [InlineData("Ana@MX.Acme.com", null, null)]
    [InlineData(" ana@acme.com ", null, null)]
    [InlineData("ana@falsoacme.com", null, "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    [InlineData("ana@acme.com.evil.com", null, "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    [InlineData("ana@evil.com@acme.com", null, "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    [InlineData("Ana <ana@acme.com>", null, "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    // The address that the provider gives is the one that counts, good or bad.
    [InlineData("ana@evil.com", "ana@acme.com", "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    [InlineData("ana", "ana@acme.com", "ORGANIZATION_EMAIL_NOT_ALLOWED")]
    [InlineData(null, "ana@acme.com", null)]
    [InlineData(null, "ana", "ORGANIZATION_EMAIL_MISSING")]
    [InlineData(null, null, "ORGANIZATION_EMAIL_MISSING")]
    public void Accept_LooksOnlyAtTheDomain(string? email, string? preferred, string? code)
    {
        var connection = new OrganizationSignOnConnection { Protocol = FederationProtocol.Oidc, Issuer = "https://idp.acme.com" };

        var accepted = OrganizationSignOnRules.Accept(connection, new UpstreamIdentity("1", email, preferred, null, EmailVerified: false, null, false, null), ["other.com", "acme.com"]);

        Assert.Equal((code is null ? (email ?? preferred)!.Trim() : null, code), accepted);
    }

    [Theory]
    [InlineData("https://accounts.google.com", FederationProtocol.Oidc, null, false)]
    [InlineData("https://accounts.google.com/", FederationProtocol.Oidc, null, false)]
    [InlineData("https://ACCOUNTS.google.com", FederationProtocol.Oidc, "gmail.com", false)]
    [InlineData("https://accounts.google.com", FederationProtocol.Oidc, "falsoacme.com", false)]
    [InlineData("https://accounts.google.com", FederationProtocol.Oidc, "Acme.com", true)]
    [InlineData("https://accounts.google.com", FederationProtocol.Oidc, "mx.acme.com", true)]
    // That of a Workspace, which signs only for its own accounts and says nothing of them.
    [InlineData("https://accounts.google.com/o/saml2?idpid=C01", FederationProtocol.Saml2, null, true)]
    [InlineData("https://idp.acme.com", FederationProtocol.Oidc, null, true)]
    public void Accept_AsksGoogleForACompanyAccount(string issuer, FederationProtocol protocol, string? hostedDomain, bool accepted)
    {
        var connection = new OrganizationSignOnConnection { Protocol = protocol, Issuer = issuer };

        var (email, code) = OrganizationSignOnRules.Accept(connection, new UpstreamIdentity("1", "ana@acme.com", null, null, true, hostedDomain, false, null), ["acme.com"]);

        Assert.Equal(accepted ? ("ana@acme.com", null) : (null, "ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED"), (email, code));
    }

    /// <summary>An operator's own providers may live in the private network. Those of an organization never do.</summary>
    [Fact]
    public async Task PrivateAddress_IsNeverVisited()
    {
        using var factory = new AuthCenterWebApplicationFactory();
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("OutboundRequests:AllowPrivateNetworks", "true"));
        var clients = host.Services.GetRequiredService<IHttpClientFactory>();

        foreach (var address in new[] { "https://10.0.0.1", "https://127.0.0.1:9" })
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => clients.CreateClient(FederationMetadataCache.OrganizationHttpClientName).GetAsync(address));
            Assert.Contains("does not resolve only to public addresses", failure.ToString());
        }
        // The setting was on: that of the operator goes through, and finds nobody there.
        var internalOne = await Assert.ThrowsAsync<HttpRequestException>(() => clients.CreateClient(FederationMetadataCache.HttpClientName).GetAsync("https://127.0.0.1:9"));
        Assert.DoesNotContain("public addresses", internalOne.ToString());

        // Nor through a redirect.
        var handler = host.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(FederationMetadataCache.OrganizationHttpClientName);
        while (handler is DelegatingHandler { InnerHandler: { } inner })
            handler = inner;
        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }

    // --- Requests ------------------------------------------------------------------------------

    private sealed record Connection(string Protocol, string Issuer, string? ClientId = null, string? ClientSecret = null, string? SamlSingleSignOnUrl = null, string? SamlSigningCertificatePem = null, long? Version = null);

    private sealed record SignOnOptions(bool IsRequired, bool CountsAsSecondFactor, Guid[] AdmittingApplicationIds, long? Version = null);

    private static Connection Oidc(FakeOidcProvider idp) => Oidc(idp, idp.ClientSecret);
    private static Connection Oidc(FakeOidcProvider idp, string? secret, string? clientId = null) => new("Oidc", idp.Issuer, clientId ?? idp.ClientId, secret);
    private static Connection Saml(FakeSamlProvider saml) => Saml(saml, saml.CertificatePem);
    private static Connection Saml(FakeSamlProvider saml, string? certificate) => new("Saml2", saml.EntityId, SamlSingleSignOnUrl: saml.SingleSignOnUrl, SamlSigningCertificatePem: certificate);
    private static SignOnOptions Options(params Guid[] applications) => new(false, false, applications);
    private static FakeSamlProvider NewSaml() => new($"https://saml-{Guid.NewGuid():N}.example/metadata");
    private static FakeUpstreamUser Employee(Panel panel) => new(Guid.NewGuid().ToString("N"), panel.Employee, "Ana Ruiz");

    private Task<Panel> PanelAsync(OrganizationPerson? reader = null, OrganizationPerson? administrator = null, bool withDomain = true) => PanelAsync(On, reader, administrator, withDomain);

    /// <param name="administrator">Another one, besides whoever has the panel open.</param>
    private static async Task<Panel> PanelAsync(WebApplicationFactory<Program> factory, OrganizationPerson? reader = null, OrganizationPerson? administrator = null, bool withDomain = true)
    {
        var person = await CreatePersonAsync(factory);
        var members = new[] { (Person: reader, Role: OrganizationMemberRole.Reader), (Person: administrator, Role: OrganizationMemberRole.Administrator) };
        var organization = await CreateOrganizationAsync(factory, person, members.Where(member => member.Person is not null).Select(member => (member.Person!, member.Role)).ToArray());
        var panel = new Panel(factory, await BrowserAsync(factory, person), person, organization, $"{Guid.NewGuid():N}.example");
        if (withDomain)
            await AddDomainAsync(panel, panel.Domain);
        return panel;
    }

    /// <summary>With cookies, as the test of a provider needs.</summary>
    private static async Task<HttpClient> BrowserAsync(WebApplicationFactory<Program> factory, OrganizationPerson person)
    {
        var browser = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(HttpsAuthCenterFactory.Authority), AllowAutoRedirect = false });
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await IssueSessionAsync(factory, person, DomainConstants.SystemCodes.Organizations)).AccessToken);
        return browser;
    }

    private static Task<Guid> AddDomainAsync(Panel panel, string name, bool verified = true) => InDatabaseAsync(panel.Factory, async db =>
    {
        var now = DateTime.UtcNow;
        var domain = new OrganizationDomain { Id = Guid.NewGuid(), OrganizationId = panel.Organization, Name = name, Token = new string('a', OrganizationDomain.TokenLength), CreatedAt = now };
        if (verified)
            (domain.VerifiedAt, domain.AnsweredAt, domain.NextCheckAt) = (now, now, now.AddDays(7));
        db.OrganizationDomains.Add(domain);
        await db.SaveChangesAsync();
        return domain.Id;
    });

    private static async Task<Guid> ApplicationAsync(Panel panel) => (await RegisterApplicationAsync(panel.Client, panel.Organization)).Application.GetProperty("id").GetGuid();

    /// <summary>With the proof of who it is.</summary>
    private static async Task<HttpResponseMessage> ChangeAsync(Panel panel, HttpMethod method, string action, object? body = null)
    {
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, "organization.sign-on.change");
        return await panel.Client.SendAsync(new HttpRequestMessage(method, $"{panel.Route}/{action}") { Content = body is null ? null : JsonContent.Create(body, body.GetType()) });
    }

    private static Task<HttpResponseMessage> SaveAsync(Panel panel, Connection connection) => ChangeAsync(panel, HttpMethod.Put, "connection", connection);
    private static async Task<JsonElement> SavedAsync(Panel panel, Connection connection) => await DataAsync(await SaveAsync(panel, connection));
    private static Task<HttpResponseMessage> ActivateAsync(Panel panel, SignOnOptions? options = null) => ChangeAsync(panel, HttpMethod.Post, "activate", options ?? Options());
    private static Task<HttpResponseMessage> DeactivateAsync(Panel panel) => ChangeAsync(panel, HttpMethod.Post, "deactivate");
    private static Task<HttpResponseMessage> DiscardAsync(Panel panel) => ChangeAsync(panel, HttpMethod.Delete, "draft");
    private static async Task<JsonElement> ReadAsync(Panel panel) => await DataAsync(await panel.Client.GetAsync(panel.Route));

    private static async Task ActivatedAsync(Panel panel, FakeOidcProvider idp)
    {
        await SavedAsync(panel, Oidc(idp));
        await TestedAsync(panel, idp);
        await DataAsync(await ActivateAsync(panel));
    }

    private static async Task TestedAsync(Panel panel, FakeOidcProvider idp) => Assert.True(Is(await TestAsync(panel, idp, Employee(panel)), "succeeded"));

    private static async Task<JsonElement> TestAsync(Panel panel, FakeOidcProvider idp, FakeUpstreamUser user) =>
        await DataAsync(await CompleteAsync(panel, Handle(panel, await AnswerAsync(panel, idp.SignIn(await StartedAsync(panel), user)))));

    private static async Task<string> StartedAsync(Panel panel) => Text(await DataAsync(await panel.Client.PostAsync($"{panel.Route}/test", null)), "redirectUrl");
    private static Task<HttpResponseMessage> CompleteAsync(Panel panel, string handle) => panel.Client.PostAsJsonAsync($"{panel.Route}/test/complete", new { handle });

    /// <summary>The answer of the provider, which arrives without the cookies of the browser.</summary>
    private static async Task<HttpResponseMessage> AnswerAsync(Panel panel, string callbackUrl)
    {
        using var anybody = Anybody(panel);
        return await anybody.GetAsync(new Uri(callbackUrl).PathAndQuery);
    }

    private static async Task<HttpResponseMessage> AnswerAsync(Panel panel, FakeSamlProvider saml, string start, string email)
    {
        var (requestId, relayState, _) = FakeSamlProvider.ReadRequest(start);
        using var anybody = Anybody(panel);
        return await anybody.PostAsync("/api/federation/saml/acs", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["SAMLResponse"] = saml.CreateResponse(requestId, Guid.NewGuid().ToString("N"), email), ["RelayState"] = relayState
        }));
    }

    private static HttpClient Anybody(Panel panel) =>
        panel.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(HttpsAuthCenterFactory.Authority), AllowAutoRedirect = false, HandleCookies = false });

    /// <summary>The browser goes back to the panel (303) with the handle of the result.</summary>
    private static string Handle(Panel panel, HttpResponseMessage callback)
    {
        var location = Location(callback);
        Assert.StartsWith($"/empresas/{panel.Organization}/inicio-de-sesion?prueba=", location);
        return location.Split("prueba=")[1];
    }

    private static string Location(HttpResponseMessage callback)
    {
        Assert.Equal(HttpStatusCode.SeeOther, callback.StatusCode);
        return callback.Headers.Location!.OriginalString;
    }

    /// <summary>A provider of AuthCenter's own administration console.</summary>
    private Task<Guid> InternalProviderAsync(FakeOidcProvider idp) => InDatabaseAsync(On, async db =>
    {
        var provider = new FederationProvider
        {
            Id = Guid.NewGuid(), Name = $"Internal-{Guid.NewGuid():N}", Protocol = FederationProtocol.Oidc, Issuer = idp.Issuer, ClientId = idp.ClientId,
            OidcCallbackUrl = FederationAuthCenterFactory.OidcCallbackUrl, ProtectedClientSecret = Secrets(On).Protect(idp.ClientSecret), JitProvisioningEnabled = true,
            ApplicationSystemId = await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter).Select(item => item.Id).SingleAsync(), CreatedAt = DateTime.UtcNow
        };
        db.FederationProviders.Add(provider);
        await db.SaveChangesAsync();
        return provider.Id;
    });

    private static async Task<string> StartInternalAsync(Panel panel, Guid providerId) => Text(await DataAsync(
        await panel.Client.PostAsJsonAsync("/ui-api/session/federation/start", new { providerId, applicationCode = DomainConstants.SystemCodes.AuthCenter })), "redirectUrl");

    // --- Expectations and data -----------------------------------------------------------------

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(code, await ErrorCodeAsync(response));
        Assert.Equal(status, response.StatusCode);
    }

    private static string Text(JsonElement item, string property) => item.GetProperty(property).GetString()!;
    private static bool Is(JsonElement item, string property) => item.GetProperty(property).GetBoolean();
    private static long Version(JsonElement item) => item.GetProperty("version").GetInt64();
    private static string Json<T>(T item) => JsonSerializer.Serialize(item);
    private static JsonElement Parsed(string json) => JsonDocument.Parse(json).RootElement;

    private static IDataProtector Secrets(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(OidcUpstream.SecretPurpose);
    private string Unprotected(OrganizationSignOnConnection connection) => Secrets(On).Unprotect(connection.ProtectedClientSecret!);

    private static Task<OrganizationSignOnConnection?> LiveAsync(Panel panel) => InDatabaseAsync(panel.Factory, db =>
        OrganizationSignOnRules.LiveAsync(db, panel.Factory.Services.GetRequiredService<IOptions<OrganizationSettings>>().Value, panel.Organization, CancellationToken.None));

    private static Task<List<OrganizationSignOnConnection>> ConnectionsAsync(Panel panel) => InDatabaseAsync(panel.Factory, db =>
        db.OrganizationSignOnConnections.AsNoTracking().Where(item => item.OrganizationId == panel.Organization).OrderBy(item => item.IsLive).ToListAsync());

    private static async Task<OrganizationSignOnConnection> DraftAsync(Panel panel) => Assert.Single(await ConnectionsAsync(panel), item => !item.IsLive);

    private static Task<List<AuditLog>> AuditAsync(Panel panel) => InDatabaseAsync(panel.Factory, db =>
        db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == panel.Organization && item.Action.StartsWith("ORGANIZATION_SIGN_ON_")).OrderBy(item => item.CreatedAt).ToListAsync());

    private static async Task<IReadOnlyList<OutboxMail>> MailAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await OutboxMail.ReadAsync(scope.ServiceProvider);
    }
}
