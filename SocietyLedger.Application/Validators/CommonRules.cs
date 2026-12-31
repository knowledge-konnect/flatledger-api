using System.Text.RegularExpressions;
using FluentValidation;
using SocietyLedger.Domain.Constants;

namespace SocietyLedger.Application.Validators
{
    /// <summary>Rules shared by all forms, so the website and the mobile app get the same answer everywhere.</summary>
    public static class CommonRules
    {
        public const decimal MaxAmount = 10_000_000m; // ₹1 crore

        private const string MoneyMessage = "Enter an amount up to ₹1,00,00,000, with not more than 2 decimals.";

        public static IRuleBuilderOptions<T, decimal> Money<T>(this IRuleBuilder<T, decimal> rule) =>
            rule.Must(IsMoney).WithMessage(MoneyMessage);

        public static IRuleBuilderOptions<T, decimal?> Money<T>(this IRuleBuilder<T, decimal?> rule) =>
            rule.Must(amount => amount is null || IsMoney(amount.Value)).WithMessage(MoneyMessage);

        /// <summary>An Indian mobile number. Spaces and +91 are fine; they are removed before saving.</summary>
        public static IRuleBuilderOptions<T, string?> Mobile<T>(this IRuleBuilder<T, string?> rule) =>
            rule.Must(value => MobileNumber.Clean(value) is not { } mobile || Regex.IsMatch(mobile, "^[6-9][0-9]{9}$"))
                .WithMessage("Enter a valid 10-digit mobile number.");

        public static IRuleBuilderOptions<T, string?> Email<T>(this IRuleBuilder<T, string?> rule) =>
            rule.Must(value => string.IsNullOrWhiteSpace(value) || Regex.IsMatch(value.Trim(), @"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$"))
                .WithMessage("Enter a valid email address.");

        private static bool IsMoney(decimal amount) =>
            Math.Abs(amount) <= MaxAmount && decimal.Round(amount, 2) == amount;
    }
}
