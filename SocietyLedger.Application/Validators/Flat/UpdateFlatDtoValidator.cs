using FluentValidation;
using SocietyLedger.Application.DTOs.Flat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SocietyLedger.Application.Validators.Flat
{
    public class UpdateFlatDtoValidator : AbstractValidator<UpdateFlatDto>
    {
        public UpdateFlatDtoValidator()
        {
            RuleFor(x => x.PublicId)
                .NotEmpty()
                .WithMessage("PublicId is required for updating a flat.");

            RuleFor(x => x.FlatNo)
                .NotEmpty().WithMessage("Flat number is required.")
                .MaximumLength(50).WithMessage("Flat number cannot exceed 50 characters.")
                .When(x => x.FlatNo != null);

            RuleFor(x => x.OwnerName)
                .MaximumLength(100)
                .When(x => !string.IsNullOrWhiteSpace(x.OwnerName))
                .WithMessage("Owner name cannot exceed 100 characters.");

            RuleFor(x => x.ContactMobile)
                .Mobile()
                .When(x => !string.IsNullOrWhiteSpace(x.ContactMobile))
                .WithMessage("Enter a valid 10-digit mobile number.");

            RuleFor(x => x.ContactEmail)
                .Email()
                .When(x => !string.IsNullOrWhiteSpace(x.ContactEmail))
                .WithMessage("Contact email must be valid.");

            RuleFor(x => x.TenantName)
                .MaximumLength(100)
                .When(x => !string.IsNullOrWhiteSpace(x.TenantName))
                .WithMessage("Tenant name cannot exceed 100 characters.");

            RuleFor(x => x.TenantMobile)
                .Mobile()
                .When(x => !string.IsNullOrWhiteSpace(x.TenantMobile))
                .WithMessage("Enter a valid 10-digit mobile number.");

            RuleFor(x => x.TenantEmail)
                .Email()
                .When(x => !string.IsNullOrWhiteSpace(x.TenantEmail))
                .WithMessage("Tenant email must be valid.");

            RuleFor(x => x.MaintenanceAmount)
                .GreaterThanOrEqualTo(0).WithMessage("Maintenance amount cannot be negative.")
                .Money()
                .When(x => x.MaintenanceAmount.HasValue);

            RuleFor(x => x.StatusCode)
               .MaximumLength(20)
               .When(x => !string.IsNullOrWhiteSpace(x.StatusCode))
               .WithMessage("Status code cannot exceed 20 characters.");
        }
    }
}
