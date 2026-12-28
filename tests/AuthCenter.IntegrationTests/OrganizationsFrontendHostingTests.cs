using Microsoft.AspNetCore.Mvc.Testing;

namespace AuthCenter.IntegrationTests;

/// <summary>The organizations panel is hosted like the console, next to it and without changing it.</summary>
public sealed class OrganizationsFrontendHostingTests(AuthCenterWebApplicationFactory factory) : IClassFixture<AuthCenterWebApplicationFactory>
{
    [Fact]
    public async Task Panel_Redirects_To_Trailing_Slash()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/empresas");

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/empresas/", response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("/empresas/", "/empresas/assets/", "/admin-v2/assets/")]
    [InlineData("/empresas/5f0f5a3c-6a0e-4a53-9a55-0d8f4f4f4f4f", "/empresas/assets/", "/admin-v2/assets/")]
    [InlineData("/empresas/5f0f5a3c-6a0e-4a53-9a55-0d8f4f4f4f4f/equipo", "/empresas/assets/", "/admin-v2/assets/")]
    [InlineData("/admin-v2/", "/admin-v2/assets/", "/empresas/assets/")]
    [InlineData("/admin-v2/users", "/admin-v2/assets/", "/empresas/assets/")]
    public async Task Each_Frontend_Serves_Its_Own_Document_Without_Caching_It(string path, string ownAssets, string otherAssets)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();

        response.EnsureSuccessStatusCode();
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("<div id=\"root\"></div>", body, StringComparison.Ordinal);
        Assert.Contains(ownAssets, body, StringComparison.Ordinal);
        Assert.DoesNotContain(otherAssets, body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/empresas/")]
    [InlineData("/admin-v2/")]
    public async Task Hashed_Assets_Are_Immutable_And_Compressed(string prefix)
    {
        using var client = factory.CreateClient();
        var html = await client.GetStringAsync(prefix);
        // The browser runs only what these documents name, so the policy needs no inline exception.
        var scripts = System.Text.RegularExpressions.Regex.Matches(html, "<script[^>]*>[^<]*</script>");
        Assert.All(scripts, script => Assert.Matches("^<script [^>]*src=\"[^\"]+\"[^>]*></script>$", script.Value));
        var assets = System.Text.RegularExpressions.Regex.Matches(html, $"\"({prefix}assets/[^\"]+)\"");
        Assert.NotEmpty(assets);

        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
        foreach (System.Text.RegularExpressions.Match asset in assets)
        {
            using var response = await client.GetAsync(asset.Groups[1].Value);
            response.EnsureSuccessStatusCode();
            Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
            Assert.Contains("gzip", response.Content.Headers.ContentEncoding);
        }
    }

    [Theory]
    [InlineData("/empresas/assets/missing-00000000.js")]
    [InlineData("/admin-v2/assets/missing-00000000.js")]
    public async Task A_Missing_Asset_Is_Not_Answered_With_The_Document(string path)
    {
        using var client = factory.CreateClient();

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }
}
