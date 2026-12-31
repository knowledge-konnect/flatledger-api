using FluentValidation;
using SocietyLedger.Application.DTOs.Flat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SocietyLedger.Application.Validators.Flat
{
    public class CreateFlatDtoValidator : AbstractValidator<CreateFlatDto>
    {
        public CreateFlatDtoValidator()
        {
            RuleFor(x => x.FlatNo)
                .NotEmpty().WithMessage("Flat number is required.")
                .MaximumLength(50).WithMessage("Flat number cannot exceed 50 characters.");

            RuleFor(x => x.OwnerName)
                .MaximumLength(100).WithMessage("Owner name cannot exceed 100 characters.")
                .When(x => !string.IsNullOrWhiteSpace(x.OwnerName));

            RuleFor(x => x.ContactMobile)
                .Mobile().WithMessage("Enter a valid 10-digit mobile number.")
                .When(x => !string.IsNullOrWhiteSpace(x.ContactMobile));

            RuleFor(x => x.ContactEmail)
                .Email().WithMessage("Contact email must be a valid email address.")
                .When(x => !string.IsNullOrWhiteSpace(x.ContactEmail));

            RuleFor(x => x.TenantName)
                .MaximumLength(100).WithMessage("Tenant name cannot exceed 100 characters.")
                .When(x => !string.IsNullOrWhiteSpace(x.TenantName));

            RuleFor(x => x.TenantMobile)
                .Mobile().WithMessage("Enter a valid 10-digit mobile number.")
                .When(x => !string.IsNullOrWhiteSpace(x.TenantMobile));

            RuleFor(x => x.TenantEmail)
                .Email().WithMessage("Tenant email must be a valid email address.")
                .When(x => !string.IsNullOrWhiteSpace(x.TenantEmail));

            RuleFor(x => x.MaintenanceAmount)
                .GreaterThanOrEqualTo(0).WithMessage("Maintenance amount cannot be negative.")
                .Money()
                .When(x => x.MaintenanceAmount.HasValue);

            RuleFor(x => x.OldDues).Money();

            RuleFor(x => x.StatusCode)
                .MaximumLength(20)
                .When(x => !string.IsNullOrWhiteSpace(x.StatusCode))
                .WithMessage("Status code cannot exceed 20 characters.");
        }
    }
}
