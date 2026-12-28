namespace FinancialAppApi.Services;

/// <summary>
/// The once-a-day clean-up, run inside the scheduler's own request so it has a CPU to itself instead
/// of sharing one with somebody's first load. Each part is retried by the next run if it fails.
/// </summary>
public sealed class DailyMaintenanceService(
    ReceiptScanJobCleanupService receiptScans,
    LedgerRetentionService ledger,
    ILogger<DailyMaintenanceService> logger)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await RunPartAsync("OCR retention", async () => (await receiptScans.PruneExpiredJobsAsync(cancellationToken)).DeletedJobs);
        await RunPartAsync("Ledger retention", async () => (await ledger.PruneAsync(cancellationToken)).Total);

        // A clean-up must never cost the caller its own result, here the day's reminders.
        async Task RunPartAsync(string name, Func<Task<int>> run)
        {
            try
            {
                var deleted = await run();
                if (deleted > 0) logger.LogInformation("{Part} deleted {Deleted} expired records.", name, deleted);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "{Part} failed; it will retry on the next run.", name);
            }
        }
    }
}
