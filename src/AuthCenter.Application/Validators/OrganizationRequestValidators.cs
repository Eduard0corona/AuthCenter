using System.Text.Json;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Domain.Common;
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
        // By name: a number that parses as the enum is not a role.
        RuleFor(request => request.Role)
            .Must(role => Enum.GetNames<OrganizationMemberRole>().Contains(role, StringComparer.Ordinal))
            .WithMessage("The role must be Administrator or Reader.");
    }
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
            .Must(url => OAuthClientValidationRules.IsSecureBrowserUri(url) && new Uri(url).AbsoluteUri.Length <= MaxUrlLength)
            .WithMessage($"The address must use HTTPS, or HTTP on localhost, without user info or fragment, and have at most {MaxUrlLength} characters.");
    }
}

public sealed class UpdateOrganizationApplicationRequestValidator : AbstractValidator<UpdateOrganizationApplicationRequest>
{
    public UpdateOrganizationApplicationRequestValidator()
    {
        RuleFor(request => request.Name).IsAllowedName();
        RuleFor(request => request.Entry)
            .Must(entry => entry is nameof(ApplicationRegistrationMode.Open) or nameof(ApplicationRegistrationMode.InviteOnly))
            .WithMessage("Who enters must be Open or InviteOnly.");
    }
}

public sealed class UpdateApplicationConnectionRequestValidator : AbstractValidator<UpdateApplicationConnectionRequest>
{
    private const int MaxAddresses = 20;

    // The lists are stored as JSON, in columns of this length.
    private const int MaxStoredAddresses = 4000;
    private const int MaxStoredOrigins = 2000;

    public UpdateApplicationConnectionRequestValidator()
    {
        const string addressRule = "'{PropertyValue}' must use HTTPS, or HTTP on localhost, without user info or fragment.";

        RuleFor(request => request.RedirectUris).NotEmpty().WithMessage("At least one redirect URI is required.");
        RuleFor(request => request.RedirectUris).Must(uris => IsList(uris, MaxStoredAddresses)).WithMessage(ListRule("redirect URIs"));
        RuleForEach(request => request.RedirectUris).Must(OAuthClientValidationRules.IsSecureBrowserUri).WithMessage(addressRule);

        RuleFor(request => request.PostLogoutRedirectUris).Must(uris => IsList(uris, MaxStoredAddresses)).WithMessage(ListRule("post-logout redirect URIs"));
        RuleForEach(request => request.PostLogoutRedirectUris).Must(OAuthClientValidationRules.IsSecureBrowserUri).WithMessage(addressRule);

        RuleFor(request => request.AllowedOrigins).Must(origins => IsList(origins, MaxStoredOrigins)).WithMessage(ListRule("origins"));
        RuleForEach(request => request.AllowedOrigins).Must(OAuthClientValidationRules.IsSecureOrigin)
            .WithMessage("'{PropertyValue}' must be scheme://host[:port] only, using HTTPS, or HTTP on localhost.");

        RuleFor(request => request.BackchannelLogoutUri)
            .MaximumLength(500)
            // AuthCenter calls it, and cannot reach the computer of whoever is developing.
            .Must(uri => OAuthClientValidationRules.IsSecureBrowserUri(uri!) && new Uri(uri!) is { Scheme: "https", IsLoopback: false })
            .When(request => !string.IsNullOrWhiteSpace(request.BackchannelLogoutUri))
            .WithMessage("The back-channel logout URI must use HTTPS, not on localhost, without user info or fragment.");
    }

    private static bool IsList(IReadOnlyList<string> values, int maxStored) =>
        values.Count <= MaxAddresses && OAuthClientValidationRules.HasUniqueValues(values) && JsonSerializer.Serialize(values).Length <= maxStored;

    private static string ListRule(string values) => $"At most {MaxAddresses} {values}, without repeating any nor being too long together.";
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
