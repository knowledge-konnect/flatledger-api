using FluentValidation;
using SocietyLedger.Application.DTOs.Society;

namespace SocietyLedger.Application.Validators.Society
{
    public class UpdateSocietyRequestValidator : AbstractValidator<UpdateSocietyRequest>
    {
        public UpdateSocietyRequestValidator()
        {
            RuleFor(x => x.Name)
                .NotEmpty().WithMessage("Society name is required.")
                .MaximumLength(100).WithMessage("Society name cannot exceed 100 characters.");
            RuleFor(x => x.Address).MaximumLength(500).WithMessage("Address cannot exceed 500 characters.");
            RuleFor(x => x.City).MaximumLength(100).WithMessage("City cannot exceed 100 characters.");
            RuleFor(x => x.State).MaximumLength(100).WithMessage("State cannot exceed 100 characters.");
            RuleFor(x => x.Country).MaximumLength(100).WithMessage("Country cannot exceed 100 characters.");
            RuleFor(x => x.Pincode)
                .Matches("^[1-9][0-9]{5}$").WithMessage("Enter a valid 6-digit pincode.")
                .When(x => !string.IsNullOrWhiteSpace(x.Pincode));
        }
    }
}
