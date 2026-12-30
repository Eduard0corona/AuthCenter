using AuthCenter.Contracts.Requests.Auth;
using FluentValidation;

namespace AuthCenter.Application.Validators;

public sealed class RegisterInvitedRequestValidator : AbstractValidator<RegisterInvitedRequest>
{
    public RegisterInvitedRequestValidator() => RuleFor(request => request.FullName)
        .NotEmpty().WithMessage("Full name is required.")
        .MaximumLength(200);
}
