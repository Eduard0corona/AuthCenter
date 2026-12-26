using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace AuthCenter.Api.Extensions;

/// <summary>
/// The SDK packages AuthCenter hosts under <c>/sdk</c>: a NuGet v3 source and the npm registry of the
/// <c>@authcenter</c> scope. The packages live in <c>wwwroot/sdk</c>, written once per version by
/// <c>scripts/release-sdk.sh</c>; the indexes that name them by absolute address are made here.
/// </summary>
public static class SdkFeed
{
    public const string Prefix = "/sdk";
    private const string NuGetId = "AuthCenter.Client";
    private const string NuGetPath = "authcenter.client";
    private const string NpmName = "@authcenter/client";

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

    public static void MapSdkFeed(this IEndpointRouteBuilder endpoints)
    {
        Map("nuget/index.json", NuGetService);
        Map($"nuget/registration/{NuGetPath}/index.json", NuGetRegistration);
        // npm escapes the slash of a scoped name; a server or a client on the way may not.
        Map($"npm/{NpmName.Replace("/", "%2f", StringComparison.Ordinal)}", NpmPackage);
        Map($"npm/{NpmName}", NpmPackage);

        void Map(string path, Func<string, IFileProvider, JsonObject> index) =>
            endpoints.MapMethods($"{Prefix}/{path}", HostedPages.ReadMethods, (HttpContext context, IWebHostEnvironment environment, IOptions<OidcSettings> oidc) =>
            {
                if (oidc.Value.NormalizedPublicOrigin is not { } origin)
                    return Results.Problem("The public origin is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
                context.Response.Headers.CacheControl = CacheControl(context.Request.Path);
                return Results.Json(index(origin + Prefix, environment.WebRootFileProvider));
            });
    }

    private static JsonObject NuGetService(string feed, IFileProvider files) => new()
    {
        ["version"] = "3.0.0",
        // NuGet asks every source of a solution about every package: without registrations, commands
        // such as "dotnet list package --vulnerable" fail for all of them.
        ["resources"] = new JsonArray(
            new JsonObject { ["@id"] = $"{feed}/nuget/flat/", ["@type"] = "PackageBaseAddress/3.0.0" },
            new JsonObject { ["@id"] = $"{feed}/nuget/registration/", ["@type"] = "RegistrationsBaseUrl/3.6.0" })
    };

    private static JsonObject NuGetRegistration(string feed, IFileProvider files)
    {
        var address = $"{feed}/nuget/registration/{NuGetPath}/index.json";
        var versions = Versions(files);
        return new JsonObject
        {
            ["@id"] = address,
            ["count"] = 1,
            ["items"] = new JsonArray(new JsonObject
            {
                ["@id"] = $"{address}#page",
                ["count"] = versions.Length,
                ["lower"] = versions[0].Number,
                ["upper"] = versions[^1].Number,
                ["items"] = new JsonArray([.. versions.Select(version => new JsonObject
                {
                    ["@id"] = $"{address}#{version.Number}",
                    ["catalogEntry"] = new JsonObject
                    {
                        ["@id"] = $"{address}#{version.Number}",
                        ["id"] = NuGetId,
                        ["version"] = version.Number,
                        ["published"] = version.Published
                    },
                    ["packageContent"] = $"{feed}/nuget/flat/{NuGetPath}/{version.Number}/{NuGetPath}.{version.Number}.nupkg"
                })])
            })
        };
    }

    private static JsonObject NpmPackage(string feed, IFileProvider files)
    {
        var latest = "";
        var manifests = new JsonObject();
        var time = new JsonObject();
        foreach (var version in Versions(files))
        {
            var name = $"/npm/authcenter-client-{version.Number}.tgz";
            var archive = Read(files, name);
            var manifest = NpmManifest(archive);
            manifest["dist"] = new JsonObject
            {
                ["tarball"] = feed + name,
                ["integrity"] = $"sha512-{Convert.ToBase64String(SHA512.HashData(archive))}"
            };
            manifests[version.Number] = manifest;
            time[version.Number] = version.Published;
            latest = version.Number;
        }

        return new JsonObject
        {
            ["name"] = NpmName,
            ["dist-tags"] = new JsonObject { ["latest"] = latest },
            ["versions"] = manifests,
            // Without it, Yarn takes every version for a new one, which it does not install for a day.
            ["time"] = time
        };
    }

    /// <summary>The package.json inside an npm archive.</summary>
    private static JsonObject NpmManifest(byte[] archive)
    {
        using var tar = new TarReader(new GZipStream(new MemoryStream(archive), CompressionMode.Decompress));
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry is { Name: "package/package.json", DataStream: { } content })
                return JsonNode.Parse(content)!.AsObject();
        }

        throw new InvalidDataException("The npm archive has no package.json.");
    }

    /// <summary>The published versions of both SDKs, from the oldest to the latest, with their dates.</summary>
    private static (string Number, string Published)[] Versions(IFileProvider files)
    {
        using var index = JsonDocument.Parse(Read(files, $"/nuget/flat/{NuGetPath}/index.json"));
        return [.. index.RootElement.GetProperty("published").EnumerateObject().Select(version => (version.Name, version.Value.GetString()!))];
    }

    private static byte[] Read(IFileProvider files, string path)
    {
        using var file = files.GetFileInfo(Prefix + path).CreateReadStream();
        using var content = new MemoryStream();
        file.CopyTo(content);
        return content.ToArray();
    }
}
