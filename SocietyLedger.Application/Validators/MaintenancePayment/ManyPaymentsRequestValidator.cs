using FluentValidation;
using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Application.DTOs.MaintenancePayment;

namespace SocietyLedger.Application.Validators.MaintenancePayment
{
    public class ManyPaymentsRequestValidator : AbstractValidator<ManyPaymentsRequest>
    {
        public const int MaxFlats = 100;

        public ManyPaymentsRequestValidator()
        {
            RuleFor(x => x.PaymentDate)
                .NotEmpty().WithMessage("Payment date is required.")
                .Must(date => DateOnly.FromDateTime(date) <= BillingPeriodPolicy.Today())
                    .WithMessage("Payment date cannot be in the future.");

            RuleFor(x => x.PaymentModeCode)
                .NotEmpty().WithMessage("Choose how it was paid.");

            RuleFor(x => x.Flats)
                .Cascade(CascadeMode.Stop)
                .NotEmpty().WithMessage("Choose at least one flat.")
                .Must(flats => flats.Count <= MaxFlats).WithMessage($"Add up to {MaxFlats} flats at a time.")
                .Must(flats => flats.DistinctBy(f => f.FlatPublicId).Count() == flats.Count).WithMessage("A flat may appear only once.");

            RuleForEach(x => x.Flats).ChildRules(flat => flat.RuleFor(f => f.Amount)
                .GreaterThan(0).WithMessage("Amount must be greater than 0.")
                .Money());
        }
    }

    public class UndoManyPaymentsRequestValidator : AbstractValidator<UndoManyPaymentsRequest>
    {
        public UndoManyPaymentsRequestValidator()
        {
            RuleFor(x => x.ReceiptIds)
                .Cascade(CascadeMode.Stop)
                .NotEmpty().WithMessage("Choose at least one payment.")
                .Must(ids => ids.Count <= ManyPaymentsRequestValidator.MaxFlats)
                    .WithMessage($"Undo up to {ManyPaymentsRequestValidator.MaxFlats} payments at a time.");
        }
    }
}
