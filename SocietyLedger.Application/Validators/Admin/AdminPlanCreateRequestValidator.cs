using FluentValidation;
using SocietyLedger.Application.DTOs.Admin;

namespace SocietyLedger.Application.Validators.Admin
{
    public class AdminPlanCreateRequestValidator : AbstractValidator<AdminPlanCreateRequest>
    {
        public AdminPlanCreateRequestValidator()
        {
            RuleFor(x => x.Name)
                .NotEmpty().WithMessage("Plan name is required.")
                .MaximumLength(100);
            RuleFor(x => x.Price)
                .GreaterThan(0).WithMessage("Price must be greater than zero.");
            RuleFor(x => x.Currency)
                .NotEmpty().WithMessage("Currency is required.")
                .Length(3).WithMessage("Currency must be a 3-letter code.");
            RuleFor(x => x.DurationMonths)
                .GreaterThan(0).WithMessage("Duration must be at least 1 month.");
        }
    }
}
