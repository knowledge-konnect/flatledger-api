namespace SocietyLedger.Application.Interfaces.Services
{
    /// <summary>
    /// Deletes a society with all its accounts and members, 30 days after an admin asks for it.
    /// Until then any admin can stop it.
    /// </summary>
    public interface IAccountDeletionService
    {
        /// <summary>The day everything is deleted. Null when no one asked for it.</summary>
        Task<DateOnly?> GetDateAsync(long societyId);

        Task<DateOnly> RequestAsync(Guid societyPublicId, string? password, long userId);

        Task CancelAsync(Guid societyPublicId, long userId);

        /// <summary>Deletes the societies whose 30 days are over. Returns how many.</summary>
        Task<int> DeleteDueAsync(CancellationToken ct = default);
    }
}
