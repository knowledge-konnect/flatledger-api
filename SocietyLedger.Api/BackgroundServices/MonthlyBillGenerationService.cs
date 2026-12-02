using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SocietyLedger.Api.BackgroundServices
{
    /// <summary>
    /// Checks daily and reconciles the current India billing period. Re-running is safe.
    /// </summary>
    public class MonthlyBillGenerationService : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<MonthlyBillGenerationService> _logger;
        private readonly IConfiguration _configuration;
        private readonly int _maxRetryAttempts;
        private readonly TimeSpan _retryDelay;

        public MonthlyBillGenerationService(IServiceProvider serviceProvider, ILogger<MonthlyBillGenerationService> logger, IConfiguration configuration)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
            _configuration = configuration;
            _maxRetryAttempts = _configuration.GetValue<int>("BackgroundServices:MonthlyBillMaxRetryAttempts", 3);
            _retryDelay = TimeSpan.FromMinutes(_configuration.GetValue<int>("BackgroundServices:MonthlyBillRetryMinutes", 5));
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                try
                {
                    int attempt = 0;
                    bool success = false;
                    Exception? lastException = null;
                    while (attempt < _maxRetryAttempts && !success && !stoppingToken.IsCancellationRequested)
                    {
                        attempt++;
                        try
                        {
                            using (var scope = _serviceProvider.CreateScope())
                            {
                                // Use IBillingService to generate bills for all societies for the current month
                                var billingService = scope.ServiceProvider.GetRequiredService<SocietyLedger.Application.Interfaces.Services.IBillingService>();
                                var period = SocietyLedger.Infrastructure.Services.BillingService.GetCurrentIndiaPeriod();
                                var billingMonth = DateTime.ParseExact(period, "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
                                var result = await billingService.GenerateMonthlyBillsAsync(billingMonth);
                                if (!result.Success)
                                    throw new InvalidOperationException(result.ErrorMessage ?? "Monthly billing had partial failures.");
                            }
                            _logger.LogInformation("Monthly billing reconciliation succeeded on attempt {Attempt} at {UtcNow}", attempt, DateTimeOffset.UtcNow);
                            success = true;
                        }
                        catch (Exception ex)
                        {
                            lastException = ex;
                            _logger.LogError(ex, "Attempt {Attempt} failed to generate monthly bills.", attempt);
                            if (attempt < _maxRetryAttempts)
                            {
                                _logger.LogInformation("Retrying in {RetryDelay} minutes...", _retryDelay.TotalMinutes);
                                try
                                {
                                    await Task.Delay(_retryDelay, stoppingToken);
                                }
                                catch (OperationCanceledException)
                                {
                                    // Service is stopping
                                    break;
                                }
                            }
                        }
                    }
                    if (!success && lastException != null)
                    {
                        _logger.LogCritical(lastException, "Monthly bill generation failed after {MaxRetryAttempts} attempts.", _maxRetryAttempts);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { _logger.LogError(ex, "Unexpected error during daily billing reconciliation."); }
                await Task.Delay(TimeSpan.FromHours(24), stoppingToken);
            }
        }
    }

}
