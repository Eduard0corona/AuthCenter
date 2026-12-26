using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>The landing page, the developers' page and the SDK packages AuthCenter hosts.</summary>
public sealed class PublicSiteTests(AuthCenterWebApplicationFactory factory) : IClassFixture<AuthCenterWebApplicationFactory>
{
    private const string PackageRoot = "/sdk/nuget/flat/authcenter.client";

    private HttpClient Client() => factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    [Theory]
    [InlineData("/")]
    [InlineData("/desarrolladores")]
    public async Task Pages_ArePublicHtmlUnderTheContentSecurityPolicy(string path)
    {
        using var client = Client();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("default-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Contains("mailto:hola@eduardocorona.org", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    }

    [Fact]
    public async Task NuGetSource_OffersEveryPublishedVersionAsAnImmutablePackage()
    {
        using var client = Client();

        using var service = JsonDocument.Parse(await client.GetStringAsync("/sdk/nuget/index.json"));
        var packages = Assert.Single(service.RootElement.GetProperty("resources").EnumerateArray());
        Assert.Equal("PackageBaseAddress/3.0.0", packages.GetProperty("@type").GetString());
        var address = new Uri(packages.GetProperty("@id").GetString()!, UriKind.Absolute);
        Assert.Equal("/sdk/nuget/flat/", address.AbsolutePath);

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

    [Theory]
    [InlineData(PackageRoot + "/0.0.1/authcenter.client.0.0.1.nupkg")]
    [InlineData("/sdk/nuget/flat/microsoft.aspnetcore.app/index.json")]
    [InlineData("/sdk/npm/authcenter-client-0.0.1.tgz")]
    public async Task UnknownPackages_AreNotFound(string path)
    {
        using var client = Client();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // The page gives commands and hashes by hand: they must be those of the hosted files, and the latest
    // hosted version must be the version of the source, or a release would be announced but not published.
    [Fact]
    public async Task DevelopersPage_DescribesTheHostedPackages()
    {
        using var client = Client();
        var page = await client.GetStringAsync("/desarrolladores");
        var latest = (await VersionsAsync(client))[^1];

        Assert.Contains($"dotnet add package AuthCenter.Client --version {latest}", page, StringComparison.Ordinal);
        Assert.Contains($"npm install https://authcenter.info{NpmPath(latest)}", page, StringComparison.Ordinal);
        foreach (var path in new[] { NuGetPath(latest), NpmPath(latest) })
        {
            Assert.Contains($"href=\"{path}\"", page, StringComparison.Ordinal);
            var hash = Convert.ToHexStringLower(SHA256.HashData(await client.GetByteArrayAsync(path)));
            Assert.True(page.Contains(hash, StringComparison.Ordinal), $"The page does not show the SHA-256 of {path}: {hash}.");
        }

        var source = factory.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        var project = await File.ReadAllTextAsync(Path.Combine(source, "../../sdk/dotnet/AuthCenter.Client/AuthCenter.Client.csproj"));
        Assert.Contains($"<Version>{latest}</Version>", project, StringComparison.Ordinal);
    }

    private static string NuGetPath(string version) => $"{PackageRoot}/{version}/authcenter.client.{version}.nupkg";

    private static string NpmPath(string version) => $"/sdk/npm/authcenter-client-{version}.tgz";

    private static async Task<string[]> VersionsAsync(HttpClient client)
    {
        using var index = JsonDocument.Parse(await client.GetStringAsync($"{PackageRoot}/index.json"));
        return [.. index.RootElement.GetProperty("versions").EnumerateArray().Select(version => version.GetString()!)];
    }
}
