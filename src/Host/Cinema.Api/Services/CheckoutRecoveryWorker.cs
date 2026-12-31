using Cinema.Application.Common.Interfaces;

namespace Cinema.Api.Services;

public sealed class CheckoutRecoveryWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<CheckoutRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                var orchestrator = scope.ServiceProvider.GetRequiredService<IOrderCheckoutOrchestrator>();
                await orchestrator.RecoverPendingPaymentsAsync(stoppingToken);
                await orchestrator.RecoverTechnicalRefundsAsync(stoppingToken);
                await orchestrator.RecoverGoldCheckoutsAsync(stoppingToken);
                await orchestrator.RecoverPendingCompensationsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Checkout recovery scan failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
