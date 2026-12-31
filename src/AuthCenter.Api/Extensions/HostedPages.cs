namespace AuthCenter.Api.Extensions;

/// <summary>
/// Hosted pages that the links in AuthCenter's emails open when <c>ActionLinks</c> points at
/// AuthCenter itself (the default paths of <c>ActionLinkSettings</c>), and always for the invitation of
/// an organization.
/// </summary>
public static class HostedPages
{
    public const string MagicLinkPath = "/magic-link";
    public const string OrganizationInvitationPath = "/invitacion";

    public static readonly string[] ActionPaths =
    [
        "/reset-password", "/accept-invitation", "/confirm-email", "/confirm-email-change", MagicLinkPath, OrganizationInvitationPath
    ];

    public const string GuidePath = "/guia-empresas";

    /// <summary>The public site: each page and its file. The guide is only there with self-service on.</summary>
    public static readonly (string Path, string File)[] SitePages =
    [
        ("/", "index.html"), ("/desarrolladores", "desarrolladores.html"), (GuidePath, "guia-empresas.html"),
        ("/terminos", "terminos.html"), ("/tratamiento-de-datos", "tratamiento-de-datos.html")
    ];

    public const string ConsolePrefix = "/admin-v2";
    public const string OrganizationsPrefix = "/empresas";

    /// <summary>The single-page applications built from src/AuthCenter.Admin.</summary>
    public static readonly string[] FrontendPrefixes = [ConsolePrefix, OrganizationsPrefix];

    /// <summary>Link previews and monitors ask for the public site with HEAD.</summary>
    public static readonly string[] ReadMethods = ["GET", "HEAD"];

    /// <summary>Paths answered with data for a program, not with a page of the hosted interface.</summary>
    public static readonly string[] ApiPrefixes = ["/api", "/ui-api", "/oauth", "/saml", "/scim"];
}
