using AuthCenter.Domain.Common;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>The rules that every application of an organization shares.</summary>
public static class ExternalApplications
{
    /// <summary>The only place that decides it: every application of an organization, for now.</summary>
    public static bool IsInTesting(ApplicationSystem application) => application.OrganizationId is not null;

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
}

public sealed record ProposedConnection(string[] RedirectUris, string[] PostLogoutRedirectUris, string[] Origins, string? BackchannelLogoutUri);
