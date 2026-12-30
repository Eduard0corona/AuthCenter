using System.Text.Json;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>The rules that every application of an organization shares.</summary>
public static class ExternalApplications
{
    /// <summary>The only place that decides it: an application of an organization, until it goes to production.</summary>
    public static bool IsInTesting(ApplicationSystem application) => application is { OrganizationId: not null, ProductionAt: null };

    /// <summary>
    /// The logo of any application for whoever signs in to it or has it in their portal, and the only place
    /// that decides it: none in testing, when nobody has checked whose the application is.
    /// </summary>
    /// <param name="branding">Apart from the application, so that a query gives it without loading more.</param>
    public static string? ShownLogo(ApplicationSystem application, ApplicationBrandingSettings? branding) => IsInTesting(application) ? null : branding?.LogoUrl;

    /// <summary>
    /// The access of the people who are in the applications: what the organization reads and the limit
    /// counts. An account that was deleted leaves its access behind, but not its place.
    /// </summary>
    public static IQueryable<UserApplicationAccess> People(AuthCenterDbContext db) =>
        db.UserApplicationAccesses.Where(access => access.IsActive && access.User.DeletedAt == null);

    public static IReadOnlyList<string> GrantTypes(OAuthClientType type) => type == OAuthClientType.Confidential
        ? [DomainConstants.OAuthGrantTypes.AuthorizationCode, DomainConstants.OAuthGrantTypes.RefreshToken]
        : [DomainConstants.OAuthGrantTypes.AuthorizationCode];

    public static IReadOnlyList<string> Scopes(OAuthClientType type) => type == OAuthClientType.Confidential
        ? [DomainConstants.OAuthScopes.OpenId, DomainConstants.OAuthScopes.Profile, DomainConstants.OAuthScopes.Email, DomainConstants.OAuthScopes.OfflineAccess]
        : [DomainConstants.OAuthScopes.OpenId, DomainConstants.OAuthScopes.Profile, DomainConstants.OAuthScopes.Email];

    /// <summary>The addresses that the SDKs use by default in an application at this one.</summary>
    public static ProposedConnection Propose(OAuthClientType type, Uri url)
    {
        // The host as browsers send it, in ASCII: the addresses are compared character by character.
        var host = url.HostNameType == UriHostNameType.Dns ? url.IdnHost : url.Host;
        var origin = url.IsDefaultPort ? $"{url.Scheme}://{host}" : $"{url.Scheme}://{host}:{url.Port}";
        var address = origin + url.AbsolutePath.TrimEnd('/');
        return type == OAuthClientType.Confidential
            // AuthCenter cannot reach the computer or the network of whoever is developing.
            ? new([$"{address}/signin-authcenter"], [$"{address}/signout-callback-authcenter"], [], WebAddresses.MayBePublic(url) ? $"{address}/auth/backchannel-logout" : null)
            : new([$"{address}/callback"], [$"{address}/"], [origin], null);
    }

    /// <summary>
    /// Where a person goes to use the application: its first return address without what the SDKs add to
    /// it (see <see cref="Propose"/>), or only its server if it ends in something else.
    /// </summary>
    public static string? EntryAddress(OAuthClient client)
    {
        if (ReturnAddress(client) is not { } returnAddress)
            return null;
        var added = new[] { "/signin-authcenter", "/callback" }.FirstOrDefault(ending => returnAddress.EndsWith(ending, StringComparison.Ordinal));
        return added is null ? new Uri(returnAddress).GetLeftPart(UriPartial.Authority) : returnAddress[..^added.Length];
    }

    /// <summary>The first address that it sends people back to.</summary>
    public static string? ReturnAddress(OAuthClient client) => JsonSerializer.Deserialize<List<string>>(client.RedirectUrisJson)?.FirstOrDefault();
}

public sealed record ProposedConnection(string[] RedirectUris, string[] PostLogoutRedirectUris, string[] Origins, string? BackchannelLogoutUri);
