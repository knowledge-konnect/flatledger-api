using FluentValidation;
using SocietyLedger.Application.DTOs.User;
using SocietyLedger.Domain.Constants;

namespace SocietyLedger.Application.Validators.User
{
    public class UpdateUserDtoValidator : AbstractValidator<UpdateUserDto>
    {
        public UpdateUserDtoValidator()
        {
            RuleFor(x => x.PublicId)
                .NotEmpty()
                .WithMessage("PublicId is required.");

            RuleFor(x => x.Name)
                .NotEmpty()
                .WithMessage("User name is required.")
                .MaximumLength(100)
                .WithMessage("User name cannot exceed 100 characters.");

            RuleFor(x => x.Email)
                .NotEmpty()
                .WithMessage("Email is required.")
                .Email()
                .WithMessage("Email must be a valid email address.")
                .MaximumLength(255)
                .WithMessage("Email cannot exceed 255 characters.");

            RuleFor(x => x.Mobile)
                .Mobile()
                .When(x => !string.IsNullOrWhiteSpace(x.Mobile))
                .WithMessage("Enter a valid 10-digit mobile number.");

            RuleFor(x => x.RoleCode)
                .NotEmpty()
                .WithMessage("Role code is required.")
                .Must(code => code == RoleCodes.SocietyAdmin || code == RoleCodes.Viewer)
                .WithMessage($"Role code must be '{RoleCodes.SocietyAdmin}' or '{RoleCodes.Viewer}'.");
        }
    }
}
