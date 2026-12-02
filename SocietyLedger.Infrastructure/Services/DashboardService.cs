using Microsoft.Extensions.Logging;
using SocietyLedger.Application.DTOs.Dashboard;
using SocietyLedger.Infrastructure.Persistence.Repositories;

namespace SocietyLedger.Infrastructure.Services
{
    public interface IDashboardService
    {
        /// <summary>
        /// Gets current dashboard data for a society.
        /// </summary>
        Task<DashboardResponseDto> GetDashboardDataAsync(
            long societyId,
            DateTime? startDate = null,
            DateTime? endDate = null,
            CancellationToken cancellationToken = default);

        void InvalidateDashboardCache(long societyId);
    }

    public class DashboardService : IDashboardService
    {
        private readonly IDashboardRepository _dashboardRepository;
        private readonly ILogger<DashboardService> _logger;

        public DashboardService(
            IDashboardRepository dashboardRepository,
            ILogger<DashboardService> logger)
        {
            _dashboardRepository = dashboardRepository;
            _logger = logger;
        }

        public async Task<DashboardResponseDto> GetDashboardDataAsync(
            long societyId,
            DateTime? startDate = null,
            DateTime? endDate = null,
            CancellationToken cancellationToken = default)
        {
            if (societyId <= 0)
                throw new ArgumentException("Society ID must be greater than 0", nameof(societyId));

            try
            {
                return await _dashboardRepository.GetDashboardDataAsync(
                    societyId, startDate, endDate, cancellationToken);
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error fetching dashboard data for societyId: {SocietyId}",
                    societyId);
                throw;
            }
        }

        public void InvalidateDashboardCache(long societyId)
        {
            // Dashboard is currently query-backed and has no cache to invalidate.
        }
    }
}
