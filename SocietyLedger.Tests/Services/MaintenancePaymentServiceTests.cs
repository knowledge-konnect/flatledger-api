using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using SocietyLedger.Application.DTOs.MaintenancePayment;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Application.Validators.MaintenancePayment;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Services;
using SocietyLedger.Infrastructure.Services.Common;
using Xunit;

namespace SocietyLedger.Tests.Services;

public class MaintenancePaymentServiceTests
{
    private const long UserId = 1L;
    private const long SocietyId = 10L;

    private static MaintenancePaymentService Build(
        Mock<IUserContext>? userContext = null,
        Mock<IDapperService>? dapper = null)
    {
        userContext ??= new Mock<IUserContext>();
        dapper ??= new Mock<IDapperService>();

        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        return new MaintenancePaymentService(
            Mock.Of<IMaintenancePaymentRepository>(),
            Mock.Of<IPaymentModeRepository>(),
            userContext.Object,
            new AppDbContext(opts),
            dapper.Object);
    }

    [Fact]
    public async Task ProcessPaymentAsync_ZeroAmount_ThrowsValidationException()
    {
        var userContext = new Mock<IUserContext>();
        userContext.Setup(x => x.GetSocietyIdAsync(UserId)).ReturnsAsync(SocietyId);

        var service = Build(userContext);
        var request = new MaintenancePaymentRequest(
            FlatPublicId: Guid.NewGuid(),
            Amount: 0m,
            PaymentDate: DateTime.UtcNow,
            PaymentModeCode: "CASH",
            ReferenceNumber: null,
            ReceiptUrl: null,
            Notes: null,
            Category: null,
            IdempotencyKey: null);

        var act = () => service.ProcessPaymentAsync(request, UserId);

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*positive*");
    }

    [Fact]
    public async Task ProcessPaymentAsync_NegativeAmount_ThrowsValidationException()
    {
        var userContext = new Mock<IUserContext>();
        userContext.Setup(x => x.GetSocietyIdAsync(UserId)).ReturnsAsync(SocietyId);

        var service = Build(userContext);
        var request = new MaintenancePaymentRequest(
            FlatPublicId: Guid.NewGuid(),
            Amount: -100m,
            PaymentDate: DateTime.UtcNow,
            PaymentModeCode: "CASH",
            ReferenceNumber: null,
            ReceiptUrl: null,
            Notes: null,
            Category: null,
            IdempotencyKey: null);

        var act = () => service.ProcessPaymentAsync(request, UserId);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public void CreateMaintenancePaymentRequestValidator_AllowsMinimalIncomeCategories()
    {
        var validator = new CreateMaintenancePaymentRequestValidator();

        foreach (var category in new[]
                 {
                     "lift_usage_charges",
                     "parking_income",
                     "bank_interest",
                     "other_income"
                 })
        {
            var request = new CreateMaintenancePaymentRequest(
                FlatPublicId: Guid.NewGuid(),
                Amount: 100m,
                PaymentDate: DateTime.UtcNow,
                PaymentModeCode: "CASH",
                ReferenceNumber: null,
                ReceiptUrl: null,
                Notes: null,
                Category: category);

            validator.Validate(request).IsValid.Should().BeTrue($"'{category}' should be accepted as an income category.");
        }

        var legacyRequest = new CreateMaintenancePaymentRequest(
            FlatPublicId: Guid.NewGuid(),
            Amount: 100m,
            PaymentDate: DateTime.UtcNow,
            PaymentModeCode: "CASH",
            ReferenceNumber: null,
            ReceiptUrl: null,
            Notes: null,
            Category: "lift_shift_fee");

        validator.Validate(legacyRequest).IsValid.Should().BeFalse("legacy income categories should no longer be accepted.");
    }

    [Theory]
    [InlineData(SqlQueries.LockUnpaidBillsByFlat)]
    [InlineData(SqlQueries.LockSelectedBillsByPublicIds)]
    public void BillLockQueries_ReturnPaidAmountColumn_ThatTheServiceReads(string sql)
    {
        // Dapper matches this name to the service's bill row. If it changes in one place only,
        // part payments are ignored and money goes to the wrong month.
        sql.Should().Contain("AS paid_amount");
        typeof(MaintenancePaymentService)
            .GetNestedType("BillRow", System.Reflection.BindingFlags.NonPublic)!
            .GetProperty("paid_amount").Should().NotBeNull();
    }

    [Fact]
    public void LockUnpaidBillsByFlat_OrdersOldestOutstandingBillsFirst()
    {
        SqlQueries.LockUnpaidBillsByFlat.Should().Contain("ORDER  BY b.period ASC");
    }
}
