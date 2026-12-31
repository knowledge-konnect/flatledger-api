using FluentValidation;
using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Application.Validators;
using SocietyLedger.Domain.Constants;
using Xunit;

namespace SocietyLedger.Tests;

public class CommonRulesTests
{
    private sealed record Form(decimal Amount = 1, string? Mobile = null, string? Email = null);

    private sealed class FormValidator : AbstractValidator<Form>
    {
        public FormValidator()
        {
            RuleFor(x => x.Amount).Money();
            RuleFor(x => x.Mobile).Mobile();
            RuleFor(x => x.Email).Email();
        }
    }

    private static bool IsValid(Form form) => new FormValidator().Validate(form).IsValid;

    [Theory]
    [InlineData("10000000", true)]
    [InlineData("10000000.01", false)]
    [InlineData("0.01", true)]
    [InlineData("0.001", false)]
    [InlineData("-300", true)] // advance in the opening balance
    public void Money_HasALimitAndTwoDecimals(string amount, bool expected) =>
        Assert.Equal(expected, IsValid(new Form(decimal.Parse(amount))));

    [Theory]
    [InlineData("9848012345", true)]
    [InlineData("+91 98480 12345", true)]
    [InlineData("", true)]
    [InlineData("0000000000", false)]
    [InlineData("98480", false)]
    public void Mobile_AcceptsIndianNumbers(string mobile, bool expected) =>
        Assert.Equal(expected, IsValid(new Form(Mobile: mobile)));

    [Theory]
    [InlineData("a@b.in", true)]
    [InlineData("a@b", false)]
    public void Email_NeedsADomain(string email, bool expected) =>
        Assert.Equal(expected, IsValid(new Form(Email: email)));

    [Fact]
    public void MobileNumber_IsSavedAsTenDigits() =>
        Assert.Equal("9848012345", MobileNumber.Clean("+91 98480-12345"));

    [Theory]
    [InlineData("2026-12-01", "2026-12")]
    [InlineData("2026-12-31", "2027-01")]
    public void FirstBill_IsForTheStartMonthOnlyWhenItStartsOnTheFirst(string start, string expected) =>
        Assert.Equal(expected, BillingPeriodPolicy.FirstPeriod(DateOnly.Parse(start)));
}
