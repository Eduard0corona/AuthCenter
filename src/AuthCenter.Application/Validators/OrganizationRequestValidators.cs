using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Enums;
using FluentValidation;

namespace AuthCenter.Application.Validators;

public sealed class CreateOrganizationRequestValidator : AbstractValidator<CreateOrganizationRequest>
{
    public CreateOrganizationRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(OrganizationNameRules.IsAllowed)
            .WithMessage($"The name must have {OrganizationNameRules.MinLength} to {OrganizationNameRules.MaxLength} characters, without links or the word AuthCenter.");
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

internal static class OrganizationReasonRules
{
    private const int MaxLength = 500;

    public static void IsReason<T>(this IRuleBuilder<T, string> rule) => rule
        .Must(reason => reason?.Trim().Length is >= 1 and <= MaxLength)
        .WithMessage($"A reason of 1 to {MaxLength} characters is required.");
}
