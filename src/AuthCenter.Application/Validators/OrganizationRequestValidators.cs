using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using FluentValidation;

namespace AuthCenter.Application.Validators;

public sealed class CreateOrganizationRequestValidator : AbstractValidator<CreateOrganizationRequest>
{
    public CreateOrganizationRequestValidator()
    {
        RuleFor(request => request.Name).IsAllowedName();
    }
}

public sealed class ChangeOrganizationMemberRequestValidator : AbstractValidator<ChangeOrganizationMemberRequest>
{
    public ChangeOrganizationMemberRequestValidator()
    {
        RuleFor(request => request.Role).IsMemberRole();
    }
}

public sealed class InviteToTeamRequestValidator : AbstractValidator<InviteToTeamRequest>
{
    public InviteToTeamRequestValidator()
    {
        RuleFor(request => request.Email).IsInvitedAddress();
        RuleFor(request => request.Role).IsMemberRole();
    }
}

public sealed class InviteToApplicationRequestValidator : AbstractValidator<InviteToApplicationRequest>
{
    public InviteToApplicationRequestValidator() => RuleFor(request => request.Email).IsInvitedAddress();
}

public sealed class SetPersonRolesRequestValidator : AbstractValidator<SetPersonRolesRequest>
{
    public SetPersonRolesRequestValidator()
    {
        RuleFor(request => request.RoleIds).Must(IsList).WithMessage(ListRule("roles"));
        RuleFor(request => request.ExpectedRoleIds).Must(IsList).WithMessage(ListRule("expected roles"));
    }

    private static bool IsList(IReadOnlyList<Guid>? roleIds) => roleIds is { Count: <= OrganizationRoleNames.MaxPerApplication };

    private static string ListRule(string roles) => $"The {roles} are required, even if there are none, and are at most {OrganizationRoleNames.MaxPerApplication}.";
}

public sealed class CreateOrganizationRoleRequestValidator : AbstractValidator<CreateOrganizationRoleRequest>
{
    public CreateOrganizationRoleRequestValidator() => RuleFor(request => request.Name)
        .Must(name => OrganizationRoleNames.Normalize(name) is not null)
        .WithMessage($"The name must have 1 to {OrganizationRoleNames.MaxLength} letters, digits, spaces, - or _, without repeated spaces.");
}

public sealed class CreateOrganizationApplicationRequestValidator : AbstractValidator<CreateOrganizationApplicationRequest>
{
    /// <summary>What is proposed from the address is longer, and has to fit where it is stored.</summary>
    private const int MaxUrlLength = 200;

    public CreateOrganizationApplicationRequestValidator()
    {
        RuleFor(request => request.Name).IsAllowedName();
        RuleFor(request => request.Type)
            .Must(type => type is "Web" or "Browser")
            .WithMessage("The type must be Web or Browser.");
        RuleFor(request => request.Url)
            .Must(url => OrganizationAddressRules.IsAddress(url) && new Uri(url).AbsoluteUri.Length <= MaxUrlLength)
            .WithMessage($"The address must use HTTPS, or HTTP on localhost, without user info or fragment, and have at most {MaxUrlLength} characters.");
    }
}

public sealed class UpdateApplicationAccessRequestValidator : AbstractValidator<UpdateApplicationAccessRequest>
{
    private const int MaxDomains = 20;

    // What fits in their column, where they are stored one after the other.
    private const int MaxStoredDomains = 1000;

    public UpdateApplicationAccessRequestValidator()
    {
        RuleFor(request => request.Entry).IsEntry();
        RuleFor(request => request.AllowPassword)
            .Must((request, allowsPassword) => allowsPassword || request.AllowEmailLink)
            .WithMessage("People need a way to sign in: the password, the emailed link or both.");
        RuleFor(request => request.EmailDomains)
            .Must(domains => domains is { Count: <= MaxDomains } && domains.All(domain => DomainNames.Normalize(domain) is not null) && EmailDomains.Join(domains).Length <= MaxStoredDomains)
            .WithMessage($"The domains must be at most {MaxDomains}, such as acme.com, and not be too long together.");
    }
}

public sealed class UpdateApplicationAppearanceRequestValidator : AbstractValidator<UpdateApplicationAppearanceRequest>
{
    private const int MaxStoredAddress = 500;

    public UpdateApplicationAppearanceRequestValidator()
    {
        RuleFor(request => request.Name).IsAllowedName();
        RuleFor(request => request.PrimaryColor)
            .Must((request, primary) => BrandColors.AreReadable(primary, request.BackgroundColor))
            .WithMessage("The colours must be #RRGGBB and let people read white text on the primary one, and the text and the links of the pages on the background, at 4.5:1.");
        RuleFor(request => request.LogoUrl).Must(IsPublished).WithMessage(AddressRule("logo"));
        RuleFor(request => request.SupportUrl).Must(IsPublished).WithMessage(AddressRule("support page"));
        RuleFor(request => request.PrivacyUrl).Must(IsPublished).WithMessage(AddressRule("privacy page"));
        RuleFor(request => request.TermsUrl).Must(IsPublished).WithMessage(AddressRule("terms page"));
    }

    /// <summary>Only links: unlike the addresses of the connection, they may point to a part of a page.</summary>
    private static bool IsPublished(string? address) => string.IsNullOrWhiteSpace(address) ||
        (WebAddresses.IsWellFormed(address) && new Uri(address) is { Scheme: "https", UserInfo: "" } && WebAddresses.WithAsciiHost(address).Length <= MaxStoredAddress);

    private static string AddressRule(string what) => $"The address of the {what} must use HTTPS, without user info, and have at most {MaxStoredAddress} characters.";
}

public sealed class UpdateApplicationConnectionRequestValidator : AbstractValidator<UpdateApplicationConnectionRequest>
{
    private const int MaxAddresses = 20;

    // What fits in their columns, where the lists are stored as JSON.
    private const int MaxStoredAddresses = 4000;
    private const int MaxStoredOrigins = 2000;
    private const int MaxStoredNotice = 500;

    public UpdateApplicationConnectionRequestValidator()
    {
        const string addressRule = "'{PropertyValue}' must be an address with HTTPS, or HTTP on localhost, without user info, fragment, surrounding spaces or control characters.";

        RuleFor(request => request.RedirectUris).NotEmpty().WithMessage("At least one redirect URI is required.");
        RuleFor(request => request.RedirectUris).Must(uris => IsList(uris, MaxStoredAddresses)).WithMessage(ListRule("redirect URIs"));
        RuleForEach(request => request.RedirectUris).Must(OrganizationAddressRules.IsAddress).WithMessage(addressRule);

        RuleFor(request => request.PostLogoutRedirectUris).Must(uris => IsList(uris, MaxStoredAddresses)).WithMessage(ListRule("post-logout redirect URIs"));
        RuleForEach(request => request.PostLogoutRedirectUris).Must(OrganizationAddressRules.IsAddress).WithMessage(addressRule);

        RuleFor(request => request.AllowedOrigins).Must(origins => IsList(origins, MaxStoredOrigins)).WithMessage(ListRule("origins"));
        RuleForEach(request => request.AllowedOrigins).Must(origin => OrganizationAddressRules.IsAddress(origin) && OAuthClientValidationRules.IsSecureOrigin(WebAddresses.WithAsciiHost(origin)))
            .WithMessage("'{PropertyValue}' must be scheme://host[:port] only, using HTTPS, or HTTP on localhost.");

        RuleFor(request => request.BackchannelLogoutUri)
            // AuthCenter calls it: neither the computer of whoever is developing nor a private network.
            .Must(uri => OrganizationAddressRules.IsAddress(uri!) && WebAddresses.WithAsciiHost(uri!).Length <= MaxStoredNotice &&
                new Uri(uri!) is { Scheme: "https" } parsed && WebAddresses.MayBePublic(parsed))
            .When(request => !string.IsNullOrWhiteSpace(request.BackchannelLogoutUri))
            .WithMessage($"The back-channel logout URI must use HTTPS on a public host, without user info or fragment, and have at most {MaxStoredNotice} characters.");
    }

    private static bool IsList(IReadOnlyList<string> values, int maxStored)
    {
        // As they are stored; the rule of each address answers for those that cannot be.
        var stored = values.Select(value => value is null ? "" : WebAddresses.WithAsciiHost(value)).ToList();
        return stored.Count <= MaxAddresses && OAuthClientValidationRules.HasUniqueValues(stored) && JsonSerializer.Serialize(stored).Length <= maxStored;
    }

    private static string ListRule(string values) => $"At most {MaxAddresses} {values}, without repeating any nor being too long together.";
}

public sealed class PromoteApplicationRequestValidator : AbstractValidator<PromoteApplicationRequest>
{
    public PromoteApplicationRequestValidator()
    {
        RuleFor(request => request.ConnectionVersion).NotNull();
        RuleFor(request => request.Version).NotNull();
    }
}

public sealed class AddOrganizationDomainRequestValidator : AbstractValidator<AddOrganizationDomainRequest>
{
    public AddOrganizationDomainRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => DomainNames.Normalize(name) is not null)
            .WithMessage($"The name must be a domain such as acme.com, without scheme, port or path, and have at most {DomainNames.MaxLength} characters.");
    }
}

/// <summary>What can be told without knowing whose provider it is, nor what was stored.</summary>
public sealed class SaveSignOnConnectionRequestValidator : AbstractValidator<SaveSignOnConnectionRequest>
{
    private const string Invalid = "INVALID_SIGN_ON_CONNECTION";
    private const string Oidc = nameof(FederationProtocol.Oidc);
    private const string Saml = nameof(FederationProtocol.Saml2);

    // What fits in their columns. The secret is stored encrypted, which takes more.
    private const int MaxIssuer = 500;
    private const int MaxClientId = 300;
    private const int MaxSecret = 500;
    private const int MaxSingleSignOnUrl = 1000;
    private const int MaxCertificate = 10000;

    public SaveSignOnConnectionRequestValidator()
    {
        // By name: a number that parses as the enum is not a protocol.
        RuleFor(request => request.Protocol).Must(protocol => protocol is Oidc or Saml).WithErrorCode(Invalid).WithMessage($"The protocol must be {Oidc} or {Saml}.");

        When(request => request.Protocol == Oidc, () =>
        {
            RuleFor(request => request.Issuer).Must(IsIssuer).WithErrorCode(Invalid)
                .WithMessage($"The issuer must use HTTPS on a public host, without user info, query or fragment, and have at most {MaxIssuer} characters.");
            RuleFor(request => request.ClientId).Must(id => id?.Trim().Length is > 0 and <= MaxClientId).WithErrorCode(Invalid)
                .WithMessage($"The client ID is required, and has at most {MaxClientId} characters.");
            RuleFor(request => request.ClientSecret).MaximumLength(MaxSecret).WithErrorCode(Invalid).WithMessage($"The client secret has at most {MaxSecret} characters.");
        });
        When(request => request.Protocol == Saml, () =>
        {
            RuleFor(request => request.Issuer).Must(IsEntityId).WithErrorCode(Invalid).WithMessage($"The entity ID must be an absolute URI of at most {MaxIssuer} characters.");
            RuleFor(request => request.SamlSingleSignOnUrl).Must(IsSingleSignOnUrl).WithErrorCode(Invalid)
                .WithMessage($"The single sign-on address must use HTTPS, without user info or fragment, and have at most {MaxSingleSignOnUrl} characters.");
            RuleFor(request => request.SamlSigningCertificatePem).MaximumLength(MaxCertificate).WithErrorCode(Invalid).WithMessage($"The certificate has at most {MaxCertificate} characters.");
        });
    }

    /// <summary>AuthCenter visits it.</summary>
    private static bool IsIssuer(string? value) => value?.Trim() is { Length: <= MaxIssuer } issuer && WebAddresses.IsWellFormed(issuer) &&
        new Uri(issuer) is { Scheme: "https", UserInfo: "", Query: "", Fragment: "" } uri && WebAddresses.MayBePublic(uri);

    /// <summary>A name that nobody visits: an address or any other URI.</summary>
    private static bool IsEntityId(string? value) => value?.Trim() is { Length: > 0 and <= MaxIssuer } id && !id.Any(char.IsControl) &&
        Uri.TryCreate(id, UriKind.Absolute, out var uri) && (uri.Scheme is not ("http" or "https") || WebAddresses.IsWellFormed(id));

    /// <summary>Only the browsers of its people visit it, so it may be in their own network.</summary>
    private static bool IsSingleSignOnUrl(string? value) => value?.Trim() is { Length: <= MaxSingleSignOnUrl } address && WebAddresses.IsWellFormed(address) &&
        new Uri(address) is { Scheme: "https", UserInfo: "", Fragment: "" };
}

public sealed class SignOnOptionsRequestValidator : AbstractValidator<SignOnOptionsRequest>
{
    /// <summary>More than the applications that an organization may have, whatever the settings say.</summary>
    private const int MaxApplications = 1000;

    public SignOnOptionsRequestValidator() => RuleFor(request => request.AdmittingApplicationIds)
        .Must(ids => ids is { Count: <= MaxApplications })
        .WithMessage($"The applications are required, even if there are none, and are at most {MaxApplications}.");
}

public sealed class ChangeOrganizationStatusRequestValidator : AbstractValidator<ChangeOrganizationStatusRequest>
{
    public ChangeOrganizationStatusRequestValidator() => RuleFor(request => request.Reason).IsReason();
}

public sealed class AppointOrganizationAdministratorRequestValidator : AbstractValidator<AppointOrganizationAdministratorRequest>
{
    public AppointOrganizationAdministratorRequestValidator()
    {
        RuleFor(request => request.Email).NotEmpty().EmailAddress();
        RuleFor(request => request.Reason).IsReason();
    }
}

internal static partial class OrganizationMemberRules
{
    /// <summary>By name: a number that parses as the enum is not a role.</summary>
    public static void IsMemberRole<T>(this IRuleBuilder<T, string> rule) => rule
        .Must(role => Enum.GetNames<OrganizationMemberRole>().Contains(role, StringComparer.Ordinal))
        .WithMessage("The role must be Administrator or Reader.");

    /// <summary>One address, without a name before it, that whoever gets the invitation can have an account with.</summary>
    public static void IsInvitedAddress<T>(this IRuleBuilder<T, string> rule) => rule
        .Must(email => email?.Trim() is { Length: <= OrganizationInvitation.EmailMaxLength } address && PlainAddress().IsMatch(address) && MailAddress.TryCreate(address, out _))
        .WithMessage($"The email must be one address, such as ana@acme.com, with only letters without accents, digits and -._+ before the @, and have at most {OrganizationInvitation.EmailMaxLength} characters.");

    /// <summary>
    /// What an account admits: the address is also its user name, where Identity accepts only these
    /// characters (its default AllowedUserNameCharacters). None of them can be read as something else.
    /// </summary>
    [GeneratedRegex(@"\A[A-Za-z0-9._+-]+@[A-Za-z0-9.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainAddress();
}

internal static class ApplicationEntryRules
{
    public static void IsEntry<T>(this IRuleBuilder<T, string> rule) => rule
        .Must(entry => entry is nameof(ApplicationRegistrationMode.Open) or nameof(ApplicationRegistrationMode.InviteOnly))
        .WithMessage("Who enters must be Open or InviteOnly.");
}

internal static class OrganizationAddressRules
{
    /// <summary>What any OAuth client may register, if browsers can also open it.</summary>
    public static bool IsAddress(string value) => WebAddresses.IsWellFormed(value) && OAuthClientValidationRules.IsSecureBrowserUri(value);
}

internal static class OrganizationNameValidation
{
    public static void IsAllowedName<T>(this IRuleBuilder<T, string> rule) => rule
        .Must(OrganizationNameRules.IsAllowed)
        .WithMessage($"The name must have {OrganizationNameRules.MinLength} to {OrganizationNameRules.MaxLength} characters, without links or the word AuthCenter.");
}

internal static class OrganizationReasonRules
{
    private const int MaxLength = 500;

    public static void IsReason<T>(this IRuleBuilder<T, string> rule) => rule
        .Must(reason => reason?.Trim().Length is >= 1 and <= MaxLength)
        .WithMessage($"A reason of 1 to {MaxLength} characters is required.");
}
