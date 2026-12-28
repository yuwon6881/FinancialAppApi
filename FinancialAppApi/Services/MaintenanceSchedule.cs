namespace FinancialAppApi.Services;

/// <summary>
/// When the clean-up workers may run. The daily scheduler call (<c>POST /api/push/dispatch</c>) does
/// the work; the workers are the fallback for an instance that stays up, or a missing scheduler.
/// </summary>
public static class MaintenanceSchedule
{
    /// <summary>
    /// Cloud Run starts an instance because somebody is waiting for it, on one CPU. Clean-up has to
    /// stay clear of that first load, and an instance this old has long since served it.
    /// </summary>
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(10);
}
