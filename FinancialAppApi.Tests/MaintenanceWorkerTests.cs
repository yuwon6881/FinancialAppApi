using FinancialAppApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

public sealed class MaintenanceWorkerTests
{
    // Cloud Run starts an instance because somebody is waiting for it. Clean-up that runs at once
    // shares its one CPU and its first database connections with that load.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workers_LeaveTheFirstLoadAloneAndThenRun(bool receiptScans)
    {
        var configuration = new ConfigurationBuilder().Build();
        var time = new ManualTimeProvider();
        var scopes = new RecordingScopeFactory();
        using BackgroundService worker = receiptScans
            ? new ReceiptScanCleanupBackgroundService(scopes, new ReceiptScanRetentionPolicy(configuration),
                NullLogger<ReceiptScanCleanupBackgroundService>.Instance, time)
            : new LedgerRetentionBackgroundService(scopes, new LedgerRetentionPolicy(configuration),
                NullLogger<LedgerRetentionBackgroundService>.Instance, time);

        await worker.StartAsync(CancellationToken.None);
        await time.WaitForTimerAsync();
        Assert.Equal(MaintenanceSchedule.FirstRunDelay, time.DueTime);
        Assert.Equal(0, scopes.Created);

        time.Fire();
        await time.WaitForTimerAsync();
        Assert.Equal(1, scopes.Created);
        Assert.True(time.DueTime >= TimeSpan.FromMinutes(5));

        await worker.StopAsync(CancellationToken.None);
        Assert.Equal(1, scopes.Created);
    }

    /// <summary>The scope itself fails, which the workers log and survive, so no database is needed.</summary>
    private sealed class RecordingScopeFactory : IServiceScopeFactory
    {
        public int Created { get; private set; }
        public IServiceScope CreateScope()
        {
            Created++;
            throw new InvalidOperationException("No services in this test.");
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly SemaphoreSlim _armed = new(0);
        private Action? _callback;
        public TimeSpan DueTime { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DueTime = dueTime;
            _callback = () => callback(state);
            _armed.Release();
            return new Timer();
        }

        public async Task WaitForTimerAsync() => Assert.True(await _armed.WaitAsync(TimeSpan.FromSeconds(10)));
        public void Fire() => _callback!();

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
