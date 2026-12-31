using SocietyLedger.Application.DTOs.Billing;
using FluentValidation;
using SocietyLedger.Application.DTOs.MaintenancePayment;

namespace SocietyLedger.Application.Validators.MaintenancePayment
{
    public class UpdateMaintenancePaymentRequestValidator : AbstractValidator<UpdateMaintenancePaymentRequest>
    {
        public UpdateMaintenancePaymentRequestValidator()
        {
            RuleFor(x => x.Amount)
                .GreaterThan(0).When(x => x.Amount.HasValue)
                .WithMessage("Amount must be greater than 0.");

            RuleFor(x => x.PaymentDate)
                .Must(date => DateOnly.FromDateTime(date!.Value) <= BillingPeriodPolicy.Today())
                    .WithMessage("Payment date cannot be in the future.")
                .When(x => x.PaymentDate.HasValue);

            RuleFor(x => x.PaymentModeCode)
                .NotEmpty().When(x => x.PaymentModeCode != null)
                .WithMessage("Payment mode code cannot be empty when provided.")
                .MaximumLength(50).When(x => x.PaymentModeCode != null)
                .WithMessage("Payment mode code cannot exceed 50 characters.");

            RuleFor(x => x.ReferenceNumber)
                .MaximumLength(100).WithMessage("Reference number cannot exceed 100 characters.");

            RuleFor(x => x.Notes)
                .MaximumLength(500).WithMessage("Notes cannot exceed 500 characters.");
        }
    }
}
