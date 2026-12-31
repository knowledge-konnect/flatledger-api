using SocietyLedger.Application.Interfaces.Services;

namespace SocietyLedger.Api.BackgroundServices
{
    /// <summary>Once a day, and when the server starts, deletes the societies whose 30 days are over.</summary>
    public class AccountDeletionJob(IServiceProvider services, ILogger<AccountDeletionJob> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
            do
            {
                try
                {
                    using var scope = services.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IAccountDeletionService>().DeleteDueAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Could not check for societies to delete");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
