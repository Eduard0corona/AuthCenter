using Microsoft.AspNetCore.StaticFiles;

namespace AuthCenter.Api.Extensions;

/// <summary>
/// The SDK packages AuthCenter hosts under <c>/sdk</c>: a static NuGet v3 source and the npm archives.
/// The files live in <c>wwwroot/sdk</c>, written once per version by <c>scripts/release-sdk.sh</c>.
/// </summary>
public static class SdkFeed
{
    public const string Prefix = "/sdk";

    /// <summary>The default types plus NuGet packages, which the static files would otherwise answer with 404.</summary>
    public static readonly FileExtensionContentTypeProvider ContentTypes = new()
    {
        Mappings = { [".nupkg"] = "application/octet-stream" }
    };

    /// <summary>
    /// A published package never changes, because installers keep its hash; the indexes gain versions.
    /// </summary>
    public static string CacheControl(PathString path) =>
        path.Value!.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) || path.Value.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            ? "public,max-age=31536000,immutable"
            : "public,max-age=300";

    /// <summary>The NuGet service index, generated because NuGet requires absolute addresses in it.</summary>
    public static void MapSdkFeed(this IEndpointRouteBuilder endpoints, string? publicOrigin)
    {
        var index = new Dictionary<string, object>
        {
            ["version"] = "3.0.0",
            ["resources"] = new[]
            {
                new Dictionary<string, string>
                {
                    ["@id"] = $"{publicOrigin?.TrimEnd('/')}{Prefix}/nuget/flat/",
                    ["@type"] = "PackageBaseAddress/3.0.0"
                }
            }
        };
        endpoints.MapMethods($"{Prefix}/nuget/index.json", HostedPages.ReadMethods, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = CacheControl(context.Request.Path);
            return Results.Json(index);
        });
    }
}
