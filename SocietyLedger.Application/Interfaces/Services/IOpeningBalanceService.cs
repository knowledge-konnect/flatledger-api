using SocietyLedger.Application.DTOs.OpeningBalance;

namespace SocietyLedger.Application.Interfaces.Services
{
    public interface IOpeningBalanceService
    {
        /// <summary>
        /// Apply opening balance for a society. Can only be executed once per society.
        /// </summary>
        Task ApplyOpeningBalanceAsync(OpeningBalanceRequest request, long societyId, long userId);

        /// <summary>
        /// Get opening balance status for a society.
        /// </summary>
        Task<OpeningBalanceStatusResponse> GetStatusAsync(long societyId);

        /// <summary>Records that the society has no prior opening balances.</summary>
        Task ConfirmNoBalancesAsync(long societyId);

        /// <summary>Removes the no-balances confirmation before opening balances are applied.</summary>
        Task UndoNoBalancesConfirmationAsync(long societyId);

        /// <summary>
        /// Get opening balance summary for a society.
        /// </summary>
        Task<OpeningBalanceSummaryResponse?> GetSummaryAsync(long societyId);
    }
}
