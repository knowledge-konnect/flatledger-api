using SocietyLedger.Application.DTOs.Subscription;

namespace SocietyLedger.Application.Interfaces.Services
{
    public interface ISubscriptionService
    {
        Task<SubscriptionStatusResponse> GetSubscriptionStatusAsync(long userId);
        Task ActivatePaidPlanAsync(long societyId, Guid planId, decimal amount, string paymentReference);
        Task CancelSubscriptionAsync(long userId, CancelSubscriptionRequest request);
        /// <summary>Length of the free trial for a society that signs up now.</summary>
        Task<int> GetTrialDaysAsync();
        /// <summary>Throws if the society has more flats than the plan allows.</summary>
        Task EnsurePlanFitsAsync(long societyId, int maxFlats);
        Task CreateTrialSubscriptionAsync(long userId, Guid? planId = null);
        Task<(bool valid, string? message)> ValidateSubscriptionAsync(long userId);
        Task<(bool allowed, string? message)> CanAddFlatsAsync(long userId, int countToAdd);
    }
}
