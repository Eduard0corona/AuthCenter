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
