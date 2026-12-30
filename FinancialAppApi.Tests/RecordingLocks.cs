using FinancialAppApi.Services;
using FinancialAppApi.Services.SavingsGoals;

namespace FinancialAppApi.Tests;

/// <summary>
/// A bill lock and a pool lock that write what happens to them into one log, so a test can see
/// the order they are taken in and what was already saved when each was let go.
/// </summary>
internal sealed class RecordingLocks
{
    public List<string> Log { get; } = [];

    /// <summary>Runs when the pool lock is let go; what it returns goes into the log beside it.</summary>
    public Func<string>? OnPoolRelease { get; set; }

    public IRecurringPaymentMutationLock Bill => new BillLock(this);
    public ISharedPoolMutationLock Pool => new PoolLock(this);

    private sealed class BillLock(RecordingLocks owner) : IRecurringPaymentMutationLock
    {
        public Task<IAsyncDisposable> AcquireAsync(string recurringPaymentId, CancellationToken cancellationToken = default)
        {
            owner.Log.Add("bill:take");
            return Task.FromResult<IAsyncDisposable>(new Lease(() => owner.Log.Add("bill:release")));
        }
    }

    private sealed class PoolLock(RecordingLocks owner) : ISharedPoolMutationLock
    {
        public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken = default)
        {
            owner.Log.Add("pool:take");
            return Task.FromResult<IAsyncDisposable>(new Lease(() =>
                owner.Log.Add(owner.OnPoolRelease is { } describe ? $"pool:release ({describe()})" : "pool:release")));
        }
    }

    private sealed class Lease(Action release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            release();
            return ValueTask.CompletedTask;
        }
    }
}
