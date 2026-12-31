using SocietyLedger.Application.DTOs.Billing;
using FluentValidation;
using SocietyLedger.Application.DTOs.MaintenancePayment;

namespace SocietyLedger.Application.Validators.MaintenancePayment
{
    public class MaintenancePaymentRequestValidator : AbstractValidator<MaintenancePaymentRequest>
    {
        public MaintenancePaymentRequestValidator()
        {
            RuleFor(x => x.FlatPublicId)
                .Must(id => id.HasValue && id != Guid.Empty).WithMessage("Choose a flat.")
                .When(x => string.IsNullOrEmpty(x.Category) || x.Category == "maintenance");

            RuleFor(x => x.Amount)
                .GreaterThan(0).WithMessage("Amount must be greater than 0.")
                .Money();

            RuleFor(x => x.PaymentDate)
                .NotEmpty().WithMessage("Payment date is required.")
                // Upper-bound checked here; lower-bound (>= onboarding_date) requires a DB
                // lookup and is enforced in the service layer.
                .Must(date => DateOnly.FromDateTime(date) <= BillingPeriodPolicy.Today())
                    .WithMessage("Payment date cannot be in the future.");

            RuleFor(x => x.PaymentModeCode)
                .NotEmpty().WithMessage("Choose how it was paid.")
                .MaximumLength(50).WithMessage("Payment mode code cannot exceed 50 characters.");

            RuleFor(x => x.ReferenceNumber)
                .MaximumLength(100).WithMessage("Reference number cannot exceed 100 characters.")
                .When(x => !string.IsNullOrEmpty(x.ReferenceNumber));

            RuleFor(x => x.ReceiptUrl)
                .MaximumLength(500).WithMessage("Receipt URL cannot exceed 500 characters.")
                .When(x => !string.IsNullOrEmpty(x.ReceiptUrl));

            RuleFor(x => x.Notes)
                .MaximumLength(500).WithMessage("Notes cannot exceed 500 characters.")
                .When(x => !string.IsNullOrEmpty(x.Notes));

            RuleFor(x => x.Category)
                .MaximumLength(50).WithMessage("Category cannot exceed 50 characters.")
                .When(x => !string.IsNullOrEmpty(x.Category));

            // If category is supplied, ensure it is one of the allowed values.
            var allowed = new[] { "maintenance", "lift_usage_charges", "parking_income", "bank_interest", "other_income" };
            RuleFor(x => x.Category)
                .Must(c => string.IsNullOrEmpty(c) || allowed.Contains(c))
                .WithMessage($"Category must be one of: {string.Join(", ", allowed)}")
                .When(x => !string.IsNullOrEmpty(x.Category));
        }
    }
}
