using FinancialAppApi.Services;
using Microsoft.Extensions.DependencyInjection;

namespace FinancialAppApi.Tests.Integration;

/// <summary>
/// <see cref="FinancialApiFactory"/> removes the background workers, so a constructor dependency
/// missing from the container would otherwise first surface when production starts.
/// </summary>
public sealed class HostedServiceConstructionTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    [Theory]
    [InlineData(typeof(ReceiptScanBackgroundService))]
    [InlineData(typeof(ReceiptScanCleanupBackgroundService))]
    [InlineData(typeof(LedgerRetentionBackgroundService))]
    [InlineData(typeof(StartupWarmupService))]
    public void EveryRemovedWorkerCanBeBuiltFromTheRealContainer(Type worker)
    {
        Assert.NotNull(ActivatorUtilities.CreateInstance(Factory.Services, worker));
    }
}
