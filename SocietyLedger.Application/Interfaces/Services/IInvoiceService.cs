using SocietyLedger.Application.DTOs.Invoice;

namespace SocietyLedger.Application.Interfaces.Services
{
    public interface IInvoiceService
    {
        Task<IEnumerable<InvoiceResponse>> GetUserInvoicesAsync(long userId);
        Task<(byte[] Bytes, string FileName)> GenerateInvoicePdfAsync(Guid invoiceId, long userId);
    }
}