using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SocietyLedger.Application.DTOs.Invoice;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Entities;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Entities;
using SocietyLedger.Infrastructure.Services;
using SocietyLedger.Infrastructure.Services.Common;
using Xunit;
using System.Linq;
using System.Text;

namespace SocietyLedger.Tests.Services;

public class InvoiceServiceTests
{
    private static InvoiceService BuildService(
        Mock<IInvoiceRepository>? invoiceRepo = null,
        Mock<IUserContext>? userContext = null)
    {
        return new InvoiceService(
            invoiceRepo?.Object ?? new Mock<IInvoiceRepository>().Object,
            userContext?.Object ?? new Mock<IUserContext>().Object,
            NullLogger<InvoiceService>.Instance);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // GetUserInvoicesAsync
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetUserInvoicesAsync_ReturnsAllInvoicesMappedToResponse()
    {
        // Arrange
        var invoices = new List<Invoice>
        {
            new()
            {
                Id = Guid.NewGuid(),
                UserId = 1,
                InvoiceNumber = "INV-001",
                InvoiceType = PaymentTypeCodes.Subscription,
                Amount = 499,
                TotalAmount = 499,
                Currency = "INR",
                Status = InvoiceStatusCodes.Paid,
                DueDate = DateOnly.FromDateTime(DateTime.UtcNow)
            },
            new()
            {
                Id = Guid.NewGuid(),
                UserId = 1,
                InvoiceNumber = "INV-002",
                InvoiceType = PaymentTypeCodes.Subscription,
                Amount = 999,
                TotalAmount = 999,
                Currency = "INR",
                Status = InvoiceStatusCodes.Pending,
                DueDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30))
            }
        };

        var invoiceRepo = new Mock<IInvoiceRepository>();
        invoiceRepo.Setup(r => r.GetByUserIdAsync(1)).ReturnsAsync(invoices);

        var svc = BuildService(invoiceRepo: invoiceRepo);

        // Act
        var result = (await svc.GetUserInvoicesAsync(1)).ToList();

        // Assert
        result.Should().HaveCount(2);
        result[0].InvoiceNumber.Should().Be("INV-001");
        result[1].Status.Should().Be(InvoiceStatusCodes.Pending);
    }

    [Fact]
    public async Task GetUserInvoicesAsync_NoInvoices_ReturnsEmpty()
    {
        // Arrange
        var invoiceRepo = new Mock<IInvoiceRepository>();
        invoiceRepo.Setup(r => r.GetByUserIdAsync(1)).ReturnsAsync(Enumerable.Empty<Invoice>());

        var svc = BuildService(invoiceRepo: invoiceRepo);

        // Act
        var result = await svc.GetUserInvoicesAsync(1);

        // Assert
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GenerateInvoicePdfAsync_ReturnsPdfBytesAndFilename()
    {
        // Arrange
        var invoiceId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            UserId = 2,
            InvoiceNumber = "INV-1001",
            InvoiceType = PaymentTypeCodes.Subscription,
            Amount = 499,
            TotalAmount = 499,
            Currency = "INR",
            Status = InvoiceStatusCodes.Paid,
            DueDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30)),
            Description = "Subscription to Pro plan"
        };

        var invoiceRepo = new Mock<IInvoiceRepository>();
        invoiceRepo.Setup(r => r.GetByIdAsync(invoiceId)).ReturnsAsync(invoice);

        var userContext = new Mock<IUserContext>();
        userContext.Setup(c => c.GetSocietyIdAsync(1)).ReturnsAsync(10L);
        userContext.Setup(c => c.GetSocietyIdAsync(2)).ReturnsAsync(10L);

        var svc = BuildService(invoiceRepo: invoiceRepo, userContext: userContext);

        // Act
        var (bytes, fileName) = await svc.GenerateInvoicePdfAsync(invoiceId, 1);

        // Assert
        bytes.Should().NotBeEmpty();
        fileName.Should().Contain("INV-1001");
        fileName.Should().EndWith(".pdf");
        Encoding.ASCII.GetString(bytes.Take(5).ToArray()).Should().Be("%PDF-");
    }
}
