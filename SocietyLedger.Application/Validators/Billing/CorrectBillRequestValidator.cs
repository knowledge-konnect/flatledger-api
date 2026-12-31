using FluentValidation;
using SocietyLedger.Application.DTOs.Billing;

namespace SocietyLedger.Application.Validators.Billing
{
    public class CorrectBillRequestValidator : AbstractValidator<CorrectBillRequest>
    {
        public CorrectBillRequestValidator()
        {
            RuleFor(x => x.Amount)
                .GreaterThanOrEqualTo(0).WithMessage("Enter the right amount, or 0 to cancel the bill.")
                .Money();
            RuleFor(x => x.Reason)
                .NotEmpty().WithMessage("Write a short reason.")
                .MaximumLength(200).WithMessage("Reason cannot exceed 200 characters.");
        }
    }
}
