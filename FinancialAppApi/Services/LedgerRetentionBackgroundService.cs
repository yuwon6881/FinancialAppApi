namespace FinancialAppApi.Services;

/// <summary>
/// Runs ledger retention periodically while a Cloud Run instance is alive, mirroring
/// <see cref="ReceiptScanCleanupBackgroundService"/>. The daily scheduler call normally does this
/// work, so it waits first; see <see cref="MaintenanceSchedule"/>.
/// </summary>
public sealed class LedgerRetentionBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly LedgerRetentionPolicy _policy;
    private readonly ILogger<LedgerRetentionBackgroundService> _logger;
    private readonly TimeProvider _timeProvider;

    public LedgerRetentionBackgroundService(
        IServiceScopeFactory scopeFactory,
        LedgerRetentionPolicy policy,
        ILogger<LedgerRetentionBackgroundService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _policy = policy;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_policy.Enabled) return;

        var wait = MaintenanceSchedule.FirstRunDelay;
        while (true)
        {
            try
            {
                await Task.Delay(wait, _timeProvider, stoppingToken);
                wait = _policy.CleanupInterval;

                // A scope per work item: this service is a singleton and must never hold a
                // scoped AppDbContext of its own.
                using var scope = _scopeFactory.CreateScope();
                var retention = scope.ServiceProvider.GetRequiredService<LedgerRetentionService>();
                var result = await retention.PruneAsync(stoppingToken);
                if (result.Total > 0)
                {
                    _logger.LogInformation(
                        "Ledger retention deleted {PriceBars} price bars and {Other} other expired records.",
                        result.PriceBars,
                        result.Total - result.PriceBars);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Ledger retention failed; it will retry on the next interval.");
            }
        }
    }
}
