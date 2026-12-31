using FluentValidation;
using SocietyLedger.Application.DTOs.Auth;

namespace SocietyLedger.Application.Validators.Auth
{
    public class RegisterRequestValidator : AbstractValidator<RegisterRequest>
    {
        public RegisterRequestValidator()
        {
            RuleFor(x => x.Name)
                .NotEmpty().WithMessage("Full name is required.")
                .MaximumLength(100).WithMessage("Name cannot exceed 100 characters.");

            RuleFor(x => x.Email)
                .NotEmpty().WithMessage("Email is required.")
                .Email().WithMessage("Invalid email address.")
                .MaximumLength(200);

            RuleFor(x => x.Password)
                .NotEmpty().WithMessage("Password is required.")
                .MinimumLength(8).WithMessage("Password must be at least 8 characters.")
                .MaximumLength(128).WithMessage("Password cannot exceed 128 characters.")
                .Matches("[A-Z]").WithMessage("Password must contain at least one uppercase letter.")
                .Matches("[a-z]").WithMessage("Password must contain at least one lowercase letter.")
                .Matches("[0-9]").WithMessage("Password must contain at least one number.");

            RuleFor(x => x.SocietyName)
                .NotEmpty().WithMessage("Society name is required.")
                .MaximumLength(100).WithMessage("Society name cannot exceed 100 characters.");

            RuleFor(x => x.SocietyAddress)
                .NotEmpty().WithMessage("Society address is required.")
                .MaximumLength(500);

            RuleFor(x => x.PlanId)
                .Must(id => !id.HasValue || id.Value != Guid.Empty)
                .WithMessage("Selected plan is invalid.");
        }
    }
}
