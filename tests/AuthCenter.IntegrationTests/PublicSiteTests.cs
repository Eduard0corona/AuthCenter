using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthCenter.Api.Extensions;
using AuthCenter.Client;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter with organization self-service switched on.</summary>
public sealed class SelfServiceSiteFactory : HttpsAuthCenterFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(ApplicationJoinHosts.SelfService));
    }
}

/// <summary>The public pages and the SDK packages AuthCenter hosts, with self-service off (as it comes) and on.</summary>
public sealed class PublicSiteTests(HttpsAuthCenterFactory factory, SelfServiceSiteFactory selfService)
    : IClassFixture<HttpsAuthCenterFactory>, IClassFixture<SelfServiceSiteFactory>
{
    private const string TwoWays = """
        <p>Always</p>
          <!-- by-request -->
          <p>Write to us</p>
          <!-- /by-request -->
          <!-- self-service -->
          <p>Sign up</p>
          <!-- /self-service -->
        <p>End</p>
        """;

    private const string Feed = HttpsAuthCenterFactory.Authority + "/sdk";
    private const string PackageRoot = "/sdk/nuget/flat/authcenter.client";

    [Theory]
    [InlineData("/")]
    [InlineData("/desarrolladores")]
    [InlineData("/desarrolladores/")]
    public async Task Pages_ArePublicHtmlUnderTheContentSecurityPolicy(string path)
    {
        using var client = factory.CreateAuthCenterClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("default-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("mailto:hola@eduardocorona.org", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    }

    [Theory]
    [InlineData(true, "<p>Always</p>\n  <p>Sign up</p>\n<p>End</p>")]
    [InlineData(false, "<p>Always</p>\n  <p>Write to us</p>\n<p>End</p>")]
    public void Render_KeepsOnlyTheBlocksOfTheSetting(bool on, string expected)
    {
        Assert.Equal(expected, SitePages.Render(TwoWays.ReplaceLineEndings("\n"), on));
        Assert.Equal(expected.ReplaceLineEndings("\r\n"), SitePages.Render(TwoWays.ReplaceLineEndings("\r\n"), on));
    }

    // A block that is not closed would publish what is switched off, so AuthCenter does not start with one.
    [Theory]
    [InlineData("<!-- self-service -->\n<p>Sign up</p>\n")]
    [InlineData("<p>Sign up</p>\n<!-- /self-service -->\n")]
    [InlineData("<!-- self-service -->\n<p>Sign up</p>\n<!-- /by-request -->\n")]
    [InlineData("<!-- by-request -->\n<!-- self-service -->\n<p>Sign up</p>\n<!-- /by-request -->\n")]
    [InlineData("<p><!-- self-service -->Sign up<!-- /self-service --></p>\n")]
    public void Render_FailsOnABlockThatIsNotClosed(string html)
    {
        Assert.Throws<InvalidOperationException>(() => SitePages.Render(html, selfService: true));
        Assert.Throws<InvalidOperationException>(() => SitePages.Render(html, selfService: false));
    }

    [Fact]
    public async Task SwitchedOff_TheSiteDoesNotNameSelfService()
    {
        using var client = factory.CreateAuthCenterClient();

        var landing = await client.GetStringAsync("/");
        var developers = await client.GetStringAsync("/desarrolladores");
        var terms = await client.GetStringAsync("/terminos");
        var data = await client.GetStringAsync("/tratamiento-de-datos");
        using var guide = await client.GetAsync("/guia-empresas");

        Assert.Contains(">Hablemos</a>", landing, StringComparison.Ordinal);
        Assert.Contains("<h3>Nos escribes</h3>", landing, StringComparison.Ordinal);
        Assert.Contains("Quien administra AuthCenter registra tu aplicación y te da un identificador.", developers, StringComparison.Ordinal);
        // The guide is not there, so the terms say how to know the limits.
        Assert.Contains("Para conocer los vigentes, escribe a <a href=\"mailto:hola@eduardocorona.org\">", terms, StringComparison.Ordinal);
        Assert.DoesNotContain("guía para empresas", terms, StringComparison.Ordinal);
        Assert.All([landing, developers, terms, data], page =>
        {
            Assert.DoesNotContain("empresas/", page, StringComparison.Ordinal);
            Assert.DoesNotContain("guia-empresas", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Crear cuenta de empresa", page, StringComparison.Ordinal);
            Assert.DoesNotContain("<!--", page, StringComparison.Ordinal);
        });
        Assert.Equal(HttpStatusCode.NotFound, guide.StatusCode);
    }

    [Fact]
    public async Task SwitchedOn_TheSiteLeadsToThePanel()
    {
        using var client = selfService.CreateAuthCenterClient();

        var landing = await client.GetStringAsync("/");
        var developers = await client.GetStringAsync("/desarrolladores");
        var guide = await client.GetStringAsync("/guia-empresas");
        var terms = await client.GetStringAsync("/terminos");
        var data = await client.GetStringAsync("/tratamiento-de-datos");

        Assert.All([landing, guide], page => Assert.Contains(
            "<a class=\"button light\" href=\"/login?application=AUTHCENTER_ORGANIZATIONS&amp;return_url=%2Fempresas%2F&amp;create_account=1\">Crear cuenta de empresa</a>",
            page, StringComparison.Ordinal));
        Assert.Contains("<h3>Crea tu empresa</h3>", landing, StringComparison.Ordinal);
        Assert.DoesNotContain("<h3>Nos escribes</h3>", landing, StringComparison.Ordinal);
        // What an organization cannot do on its own is not offered as if it could.
        Assert.Equal(2, landing.Split("Escríbenos para activarlo").Length - 1);
        Assert.Contains("Da de alta tu aplicación en el <a href=\"/empresas/\">panel de empresas</a>", developers, StringComparison.Ordinal);
        Assert.DoesNotContain("Quien administra AuthCenter registra tu aplicación", developers, StringComparison.Ordinal);
        Assert.Contains("Los vigentes están en la <a href=\"/guia-empresas\">guía para empresas</a>.", terms, StringComparison.Ordinal);
        Assert.All([landing, developers, guide, terms, data], page =>
        {
            Assert.Contains("href=\"/guia-empresas\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain("<!--", page, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Guide_IsPublicHtmlUnderTheContentSecurityPolicy()
    {
        using var client = selfService.CreateAuthCenterClient();

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            using var response = await client.SendAsync(new HttpRequestMessage(method, "/guia-empresas"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Contains("default-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        }
    }

    // The guide is written by hand: its limits must be those that AuthCenter applies.
    [Fact]
    public async Task Guide_NamesTheLimitsThatApply()
    {
        using var client = selfService.CreateAuthCenterClient();
        var limits = selfService.Services.GetRequiredService<IOptions<OrganizationSettings>>().Value;

        var guide = await client.GetStringAsync("/guia-empresas");

        Assert.All(new (string Name, string Value)[]
        {
            ("Empresas que administra una persona", $"{limits.MaxPerPerson}"),
            ("Aplicaciones por empresa", $"{limits.MaxApplications} activas, y {limits.MaxApplicationsIncludingInactive} contando las desactivadas"),
            ("Personas en una aplicación en pruebas", $"{limits.MaxPeopleInTesting}"),
            ("Dominios por empresa", $"{limits.MaxDomains}"),
            ("Personas en el equipo", $"{limits.MaxMembers}, contando las invitaciones pendientes"),
            ("Invitaciones por empresa", $"{limits.MaxInvitationsPerDay} en 24 horas, contando las reenviadas")
        }, limit => Assert.Contains($"<dt>{limit.Name}</dt><dd>{limit.Value}</dd>", guide, StringComparison.Ordinal));
        Assert.Contains($"hasta {limits.MaxPeopleInTesting} personas", await client.GetStringAsync("/"), StringComparison.Ordinal);
    }

    // An organization accepts them when it is created, so they are readable before it is switched on.
    [Theory]
    [InlineData("/terminos", "Términos del servicio de AuthCenter")]
    [InlineData("/tratamiento-de-datos", "Condiciones de tratamiento de datos de AuthCenter")]
    public async Task LegalPages_ArePublicWithEitherSetting(string path, string title)
    {
        foreach (var site in new[] { factory, selfService })
        {
            using var client = site.CreateAuthCenterClient();
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                using var response = await client.SendAsync(new HttpRequestMessage(method, path));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
                Assert.Contains("default-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
            }

            var page = await client.GetStringAsync(path);
            Assert.Contains($"<h1>{title}</h1>", page, StringComparison.Ordinal);
            Assert.Matches("<strong>Versión:</strong> [0-9]{4}-[0-9]{2} · <strong>En vigor desde:</strong> [0-9]{1,2} de [a-z]+ de [0-9]{4}<", page);
            Assert.Contains("mailto:hola@eduardocorona.org", page, StringComparison.Ordinal);
            Assert.DoesNotContain("PENDIENTE", page, StringComparison.Ordinal);
            Assert.DoesNotContain("<!--", page, StringComparison.Ordinal);
        }
    }

    // Organizations:TermsVersion records one version for both texts.
    [Fact]
    public async Task LegalPages_ShareTheirVersionAndEveryPageLeadsToThem()
    {
        using var client = selfService.CreateAuthCenterClient();
        var version = new Regex("<strong>Versión:</strong> [^<]+<strong>En vigor desde:</strong> [^<]+<");

        var terms = await client.GetStringAsync("/terminos");
        var data = await client.GetStringAsync("/tratamiento-de-datos");

        Assert.NotEmpty(version.Match(terms).Value);
        Assert.Equal(version.Match(terms).Value, version.Match(data).Value);
        foreach (var site in new[] { factory, selfService })
        {
            using var visitor = site.CreateAuthCenterClient();
            foreach (var path in new[] { "/", "/desarrolladores", "/terminos", "/tratamiento-de-datos" })
            {
                var footer = (await visitor.GetStringAsync(path)).Split("<footer")[1];
                Assert.Contains("<a href=\"/terminos\"", footer, StringComparison.Ordinal);
                Assert.Contains("<a href=\"/tratamiento-de-datos\"", footer, StringComparison.Ordinal);
            }
        }
        var guide = (await client.GetStringAsync("/guia-empresas")).Split("<footer")[1];
        Assert.Contains("<a href=\"/terminos\"", guide, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/tratamiento-de-datos\"", guide, StringComparison.Ordinal);
    }

    // The files hold the text of both settings: nobody is given one as it is.
    [Theory]
    [InlineData("/index.html", "/")]
    [InlineData("/INDEX.html", "/")]
    [InlineData("/desarrolladores.html", "/desarrolladores")]
    [InlineData("/guia-empresas.html", "/guia-empresas")]
    [InlineData("/terminos.html", "/terminos")]
    [InlineData("/tratamiento-de-datos.html", "/tratamiento-de-datos")]
    public async Task Files_LeadToTheirPage(string file, string page)
    {
        foreach (var site in new[] { factory, selfService })
        {
            using var client = site.CreateAuthCenterClient();
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                using var response = await client.SendAsync(new HttpRequestMessage(method, file));
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                Assert.Equal(page, response.Headers.Location?.OriginalString);
            }
        }
    }

    // They keep their name between deployments, so a stored copy would not match the new page.
    [Theory]
    [InlineData("/assets/site.css")]
    [InlineData("/assets/site.js")]
    [InlineData("/assets/login.js")]
    public async Task ScriptsAndStyles_AreCheckedOnEveryVisit(string path)
    {
        using var client = factory.CreateAuthCenterClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.NotNull(response.Headers.ETag);
    }

    [Fact]
    public async Task EveryPublishedVersion_IsAnImmutablePackage()
    {
        using var client = factory.CreateAuthCenterClient();

        using var index = await client.GetAsync($"{PackageRoot}/index.json");
        Assert.Equal("public, max-age=300", index.Headers.CacheControl?.ToString());
        var versions = await VersionsAsync(client);
        Assert.NotEmpty(versions);
        foreach (var version in versions)
        {
            foreach (var path in new[] { NuGetPath(version), NpmPath(version) })
            {
                using var package = await client.GetAsync(path);
                Assert.True(package.StatusCode == HttpStatusCode.OK, $"{path} answered {package.StatusCode}.");
                Assert.Equal("public, max-age=31536000, immutable", package.Headers.CacheControl?.ToString());
                Assert.NotEmpty(await package.Content.ReadAsByteArrayAsync());
            }
        }
    }

    // Its debug symbols name the source files: the folders of the computer that built it are nobody's
    // business, and a published package cannot be corrected.
    [Fact]
    public async Task NuGetPackage_NamesItsSourcesByTheirPathInTheRepository()
    {
        using var client = factory.CreateAuthCenterClient();
        var latest = (await VersionsAsync(client))[^1];
        using var package = new ZipArchive(new MemoryStream(await client.GetByteArrayAsync(NuGetPath(latest))));

        var assemblies = package.Entries.Where(entry => entry.Name == "AuthCenter.Client.dll").ToArray();
        Assert.NotEmpty(assemblies);
        foreach (var assembly in assemblies)
        {
            using var content = new MemoryStream();
            await using (var stream = assembly.Open())
                await stream.CopyToAsync(content);
            content.Position = 0;
            using var image = new PEReader(content);
            using var symbols = image.ReadEmbeddedPortablePdbDebugDirectoryData(
                image.ReadDebugDirectory().Single(entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb));
            var reader = symbols.GetMetadataReader();
            Assert.All(reader.Documents, source => Assert.StartsWith("/_/sdk/", reader.GetString(reader.GetDocument(source).Name), StringComparison.Ordinal));
        }
    }

    // NuGet only follows absolute addresses.
    [Fact]
    public async Task NuGetSource_DescribesEveryPublishedVersion()
    {
        using var client = factory.CreateAuthCenterClient();

        using var service = JsonDocument.Parse(await client.GetStringAsync("/sdk/nuget/index.json"));
        var resources = service.RootElement.GetProperty("resources").EnumerateArray()
            .ToDictionary(resource => resource.GetProperty("@type").GetString()!, resource => resource.GetProperty("@id").GetString());
        Assert.Equal($"{Feed}/nuget/flat/", resources["PackageBaseAddress/3.0.0"]);
        var registrations = resources["RegistrationsBaseUrl/3.6.0"];
        Assert.Equal($"{Feed}/nuget/registration/", registrations);

        using var registration = JsonDocument.Parse(await client.GetStringAsync($"{registrations}authcenter.client/index.json"));
        var page = Assert.Single(registration.RootElement.GetProperty("items").EnumerateArray());
        var versions = await VersionsAsync(client);
        Assert.Equal(versions, page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("catalogEntry").GetProperty("version").GetString()));
        Assert.Equal(
            versions.Select(version => HttpsAuthCenterFactory.Authority + NuGetPath(version)),
            page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("packageContent").GetString()));
    }

    [Theory]
    [InlineData("/sdk/npm/@authcenter%2fclient")]
    [InlineData("/sdk/npm/@authcenter/client")]
    public async Task NpmRegistry_DescribesEveryPublishedVersion(string path)
    {
        using var client = factory.CreateAuthCenterClient();

        using var document = JsonDocument.Parse(await client.GetStringAsync(path));

        var versions = await VersionsAsync(client);
        Assert.Equal("@authcenter/client", document.RootElement.GetProperty("name").GetString());
        Assert.Equal(versions[^1], document.RootElement.GetProperty("dist-tags").GetProperty("latest").GetString());
        Assert.Equal(versions, document.RootElement.GetProperty("versions").EnumerateObject().Select(version => version.Name));
        foreach (var version in versions)
        {
            var manifest = document.RootElement.GetProperty("versions").GetProperty(version);
            Assert.Equal(version, manifest.GetProperty("version").GetString());
            // Yarn installs nothing whose date it does not know.
            Assert.True(document.RootElement.GetProperty("time").GetProperty(version).TryGetDateTimeOffset(out _), $"{version} has no date.");
            Assert.Equal(HttpsAuthCenterFactory.Authority + NpmPath(version), manifest.GetProperty("dist").GetProperty("tarball").GetString());
            var archive = await client.GetByteArrayAsync(NpmPath(version));
            Assert.Equal($"sha512-{Convert.ToBase64String(SHA512.HashData(archive))}", manifest.GetProperty("dist").GetProperty("integrity").GetString());
        }
    }

    [Theory]
    [InlineData(PackageRoot + "/0.0.1/authcenter.client.0.0.1.nupkg")]
    [InlineData("/sdk/nuget/flat/microsoft.aspnetcore.app/index.json")]
    [InlineData("/sdk/nuget/registration/microsoft.aspnetcore.app/index.json")]
    [InlineData("/sdk/npm/authcenter-client-0.0.1.tgz")]
    [InlineData("/sdk/npm/@authcenter%2fother")]
    public async Task UnknownPackages_AreNotFound(string path)
    {
        using var client = factory.CreateAuthCenterClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // Without a public origin, as a new installation comes, the indexes would name packages nobody can reach.
    [Theory]
    [InlineData("/sdk/nuget/index.json")]
    [InlineData("/sdk/npm/@authcenter%2fclient")]
    public async Task Indexes_AreUnavailableWithoutAPublicOrigin(string path)
    {
        await using var unconfigured = new AuthCenterWebApplicationFactory();
        using var client = unconfigured.CreateClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    // The versions, dates, sizes and hashes of the page and the guides are written by hand: they must be
    // those of the hosted files, and the latest hosted version must be the version of the source, or a
    // release would be announced but not published.
    [Fact]
    public async Task PageAndGuides_DescribeTheLatestHostedPackages()
    {
        using var client = factory.CreateAuthCenterClient();
        var page = await client.GetStringAsync("/desarrolladores");
        var latest = (await VersionsAsync(client))[^1];
        var install = $"dotnet add package AuthCenter.Client --version {latest}";
        using var registry = JsonDocument.Parse(await client.GetStringAsync("/sdk/npm/@authcenter/client"));
        var date = registry.RootElement.GetProperty("time").GetProperty(latest).GetDateTimeOffset().ToString("d 'de' MMMM 'de' yyyy", CultureInfo.GetCultureInfo("es"));

        Assert.Contains(install, page, StringComparison.Ordinal);
        foreach (var (name, kind, path) in new[] { ("AuthCenter.Client", "NuGet", NuGetPath(latest)), ("@authcenter/client", "npm", NpmPath(latest)) })
        {
            var package = await client.GetByteArrayAsync(path);
            var hash = Convert.ToHexStringLower(SHA256.HashData(package));
            Assert.Contains($"<h3>{name} {latest}</h3>", page, StringComparison.Ordinal);
            Assert.Contains($"Paquete {kind}, {Math.Round(package.Length / 1024d)} KB. Versión del {date}, con licencia MIT.", page, StringComparison.Ordinal);
            Assert.Contains($"href=\"{path}\"", page, StringComparison.Ordinal);
            Assert.True(page.Contains(hash, StringComparison.Ordinal), $"The page does not show the SHA-256 of {path}: {hash}.");
        }

        Assert.Contains(install, await RepositoryFileAsync("docs/integration-quickstarts.md"), StringComparison.Ordinal);
        Assert.Contains(install, await RepositoryFileAsync("sdk/dotnet/AuthCenter.Client/README.md"), StringComparison.Ordinal);
        Assert.Contains($"<Version>{latest}</Version>", await RepositoryFileAsync("sdk/dotnet/AuthCenter.Client/AuthCenter.Client.csproj"), StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(await RepositoryFileAsync("sdk/typescript/package.json"));
        Assert.Equal(latest, manifest.RootElement.GetProperty("version").GetString());
    }

    // The console does not offer offline_access by default: a client registered without it fails on its
    // first sign-in.
    [Fact]
    public async Task DevelopersPage_NamesTheScopesThePackageAsksFor()
    {
        using var client = factory.CreateAuthCenterClient();
        var scopes = new AuthCenterBffOptions { Authority = new Uri(HttpsAuthCenterFactory.Authority), ClientId = "guide", ClientSecret = "guide" }.Scopes;

        var page = await client.GetStringAsync("/desarrolladores");

        var list = $"{string.Join(", ", scopes.SkipLast(1).Select(scope => $"<code>{scope}</code>"))} y <code>{scopes[^1]}</code>";
        Assert.Contains($"Scopes: {list}", page, StringComparison.Ordinal);
    }

    private static string NuGetPath(string version) => $"{PackageRoot}/{version}/authcenter.client.{version}.nupkg";

    private static string NpmPath(string version) => $"/sdk/npm/authcenter-client-{version}.tgz";

    private static async Task<string[]> VersionsAsync(HttpClient client)
    {
        using var index = JsonDocument.Parse(await client.GetStringAsync($"{PackageRoot}/index.json"));
        return [.. index.RootElement.GetProperty("versions").EnumerateArray().Select(version => version.GetString()!)];
    }

    private Task<string> RepositoryFileAsync(string path) =>
        File.ReadAllTextAsync(Path.Combine(factory.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "../..", path));
}
