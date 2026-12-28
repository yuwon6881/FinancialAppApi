using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

/// <summary>
/// Runs OCR retention periodically while a Cloud Run instance is alive. The daily scheduler call
/// normally does this work, so it waits first; see <see cref="MaintenanceSchedule"/>.
/// </summary>
public sealed class ReceiptScanCleanupBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ReceiptScanRetentionPolicy _retentionPolicy;
    private readonly ILogger<ReceiptScanCleanupBackgroundService> _logger;
    private readonly TimeProvider _timeProvider;

    public ReceiptScanCleanupBackgroundService(
        IServiceScopeFactory scopeFactory,
        ReceiptScanRetentionPolicy retentionPolicy,
        ILogger<ReceiptScanCleanupBackgroundService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _retentionPolicy = retentionPolicy;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wait = MaintenanceSchedule.FirstRunDelay;
        while (true)
        {
            try
            {
                await Task.Delay(wait, _timeProvider, stoppingToken);
                wait = _retentionPolicy.CleanupInterval;

                using var scope = _scopeFactory.CreateScope();
                var cleanup = scope.ServiceProvider.GetRequiredService<ReceiptScanJobCleanupService>();
                var result = await cleanup.PruneExpiredJobsAsync(stoppingToken);
                if (result.DeletedObjects > 0 || result.DeletedJobs > 0)
                {
                    _logger.LogInformation(
                        "OCR retention deleted {DeletedObjects} Storage objects and {DeletedJobs} expired jobs.",
                        result.DeletedObjects,
                        result.DeletedJobs);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "OCR retention cleanup failed; it will retry on the next interval.");
            }
        }
    }
}
