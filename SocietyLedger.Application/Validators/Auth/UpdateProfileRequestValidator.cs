using FluentValidation;
using SocietyLedger.Application.DTOs.Auth;

namespace SocietyLedger.Application.Validators.Auth
{
    public class UpdateProfileRequestValidator : AbstractValidator<UpdateProfileRequest>
    {
        public UpdateProfileRequestValidator()
        {
            // Mobile is optional; only validate if provided
            RuleFor(x => x.Mobile)
                .Mobile()
                .When(x => !string.IsNullOrWhiteSpace(x.Mobile))
                .WithMessage("Enter a valid 10-digit mobile number.");
        }
    }
}
