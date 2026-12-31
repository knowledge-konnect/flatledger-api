using FluentValidation;
using SocietyLedger.Application.DTOs.MaintenanceConfig;

namespace SocietyLedger.Application.Validators.MaintenanceConfig
{
    public class SaveMaintenanceConfigRequestValidator : AbstractValidator<SaveMaintenanceConfigRequest>
    {
        public SaveMaintenanceConfigRequestValidator()
        {
            RuleFor(x => x.DefaultMonthlyCharge)
                .GreaterThan(0).WithMessage("Enter the monthly amount.")
                .Money();

            RuleFor(x => x.DueDayOfMonth)
                .InclusiveBetween(1, 28)
                .WithMessage("Choose a day from 1 to 28.");

            RuleFor(x => x.LateFeePerMonth)
                .GreaterThanOrEqualTo(0)
                .WithMessage("Late fee per month must be 0 or greater.")
                .Money();

            RuleFor(x => x.GracePeriodDays)
                .GreaterThanOrEqualTo(0)
                .WithMessage("Grace period days must be 0 or greater.");
        }
    }
}
