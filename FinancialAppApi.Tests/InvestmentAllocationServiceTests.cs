using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Investments;

namespace FinancialAppApi.Tests;

public sealed class InvestmentAllocationServiceTests
{
    internal static InvestmentPlan MigratedPlan(decimal us = 66, decimal international = 10, decimal bonds = 24) =>
        new()
        {
            GroupsJson = JsonSerializer.Serialize(Groups(us, international, bonds)),
            GroupingEnabled = true,
            TargetsEnabled = true
        };

    private static InvestmentGroup[] Groups(decimal us, decimal international, decimal bonds) =>
    [
        new("USEquity", "US Equity", us, "USEquity"),
        new("InternationalExUS", "International ex-US", international, "InternationalExUS"),
        new("Bonds", "Bonds", bonds, "Bonds")
    ];

    private static AppDbContext NewPlannedContext(decimal us = 66, decimal international = 10, decimal bonds = 24)
    {
        var context = TestHelpers.NewInMemoryContext();
        context.InvestmentPlans.Add(MigratedPlan(us, international, bonds));
        return context;
    }

    [Theory]
    [InlineData(66, 10, 24, 3, 5, true)]
    [InlineData(65, 10, 24, 3, 5, false)]
    [InlineData(0, 50, 50, 3, 5, false)]
    [InlineData(66, 10, 24, 5, 5, false)]
    [InlineData(66, 10, 24, 6, 5, false)]
    public void PlanValidation_EnforcesPositiveExactTargetsAndOrderedBands(
        decimal us,
        decimal international,
        decimal bonds,
        decimal watch,
        decimal alert,
        bool valid)
    {
        var error = InvestmentAllocationService.ValidatePlan(
            new InvestmentPlanMutationDto(us, international, bonds, watch, alert), Groups(us, international, bonds));

        Assert.Equal(valid, error is null);
    }

    [Fact]
    public async Task AllocationMutationsPersistThroughTheDomainService()
    {
        await using var context = NewPlannedContext();
        var first = Instrument("AAA", null);
        var second = Instrument("BBB", null);
        context.InvestmentInstruments.AddRange(first, second);
        await context.SaveChangesAsync();
        var service = new InvestmentAllocationService(context);

        var (plan, error) = await service.UpdatePlanAsync(
            new InvestmentPlanMutationDto(60, 15, 25, 4, 7),
            CancellationToken.None);
        var (sleeveFound, sleeveValid) = await service.UpdateAllocationSleeveAsync(
            first.Id,
            "usequity",
            CancellationToken.None);
        var orderUpdated = await service.UpdateAllocationOrderAsync(
            [second.Id, first.Id],
            CancellationToken.None);

        Assert.Null(error);
        Assert.Equal(60, plan!.Groups.Single(group => group.Key == "USEquity").TargetPercentage);
        Assert.True(sleeveFound && sleeveValid);
        Assert.True(orderUpdated);
        Assert.Equal("USEquity", first.AllocationSleeve);
        Assert.Equal(1, first.AllocationOrder);
        Assert.Equal(0, second.AllocationOrder);
    }

    [Fact]
    public async Task Allocation_AggregatesAccounts_ExcludesCashAndUsesCashBeforeContribution()
    {
        await using var context = NewPlannedContext();
        var first = new InvestmentAccount { Name = "Broker one", BaseCurrency = "USD" };
        var second = new InvestmentAccount { Name = "Broker two", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.AddRange(first, second);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        AddPosition(context, first, us, 40);
        AddPosition(context, second, us, 40);
        AddPosition(context, first, international, 10);
        AddPosition(context, second, bonds, 10);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            AccountId = first.Id,
            Currency = "USD",
            Type = "Deposit",
            // Leave $55 in this broker after its buys. The other broker owes $50.
            Amount = 105,
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        await context.SaveChangesAsync();

        var portfolio = await NewPortfolioService(context).GetPortfolioAsync("1m", CancellationToken.None);

        Assert.Equal("Alert", portfolio.Allocation.Status);
        Assert.Equal(100, portfolio.Allocation.InvestedValue);
        Assert.Equal(5, portfolio.Allocation.AvailableCash);
        Assert.Equal(80, portfolio.Allocation.Sleeves.Single(value => value.Sleeve == "USEquity").Value);
        Assert.Equal(16.21m, portfolio.Allocation.MinimumContribution);
        Assert.Equal("UseCash", portfolio.Allocation.Recommendations[0].Kind);
        Assert.DoesNotContain(portfolio.Allocation.Recommendations, value => value.Kind == "TopUp");
        Assert.Contains(portfolio.Allocation.Recommendations, value => value.Kind == "Sell");
        Assert.Contains(portfolio.Allocation.Recommendations, value => value.Kind == "Buy");
        Assert.Contains(portfolio.Allocation.Recommendations, value => value.Kind == "TransferBuy");

        var (_, planError) = await new InvestmentAllocationService(context).UpdatePlanAsync(
            new(null, null, null, 3, 5, portfolio.Allocation.Plan.Groups, true, false), CancellationToken.None);
        Assert.Null(planError);
        var grouped = (await NewPortfolioService(context).GetPortfolioAsync("1m", CancellationToken.None)).Allocation;
        var shares = grouped.Sleeves.Single(value => value.Sleeve == "USEquity");
        Assert.Equal(80, shares.CurrentPercentage);
        Assert.Null(shares.TargetPercentage);
        Assert.Null(shares.DriftPercentagePoints);
        Assert.Empty(grouped.Recommendations);
        Assert.Null(grouped.ContributionPlan);
    }

    [Fact]
    public async Task Allocation_ComputesDriftAndContributionSplitsForAnEntirelyCustomPlan()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var entries = new[]
        {
            (Symbol: "PROP", Label: "Property", Target: 45m, Value: 43m, Status: "OnTrack"),
            (Symbol: "METL", Label: "Metals", Target: 25m, Value: 22m, Status: "Watch"),
            (Symbol: "CASH", Label: "Cash funds", Target: 20m, Value: 25m, Status: "Alert"),
            (Symbol: "SMOL", Label: "Small companies", Target: 10m, Value: 10m, Status: "OnTrack")
        };
        var groups = entries.Select(entry => new InvestmentGroup(Guid.NewGuid().ToString("N"), entry.Label, entry.Target, null)).ToArray();
        context.InvestmentAccounts.Add(account);
        var instruments = entries.Select((entry, index) => Instrument(entry.Symbol, groups[index].Key)).ToArray();
        context.InvestmentInstruments.AddRange(instruments);
        context.InvestmentPlans.Add(new InvestmentPlan
        {
            GroupsJson = JsonSerializer.Serialize(groups),
            GroupingEnabled = true,
            TargetsEnabled = true
        });
        await context.SaveChangesAsync();
        for (var index = 0; index < entries.Length; index++)
            AddPosition(context, account, instruments[index], entries[index].Value);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            AccountId = account.Id, Currency = "USD", Type = "Deposit", Amount = 125,
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context).GetPortfolioAsync("1m", CancellationToken.None)).Allocation;

        Assert.Equal("Alert", allocation.Status);
        Assert.Equal(entries.Select(entry => entry.Label), allocation.Sleeves.Select(sleeve => sleeve.Label));
        Assert.Equal(entries.Select(entry => entry.Status), allocation.Sleeves.Select(sleeve => sleeve.Status));
        Assert.Equal(entries.Select(entry => (decimal?)(entry.Value - entry.Target)), allocation.Sleeves.Select(sleeve => sleeve.DriftPercentagePoints));
        Assert.NotNull(allocation.ContributionPlan);
        Assert.Equal(groups.Select(group => group.Key), allocation.ContributionPlan.Sleeves.Select(sleeve => sleeve.Sleeve));
        Assert.Equal(allocation.ContributionPlan.Amount, allocation.ContributionPlan.Sleeves.Sum(sleeve => sleeve.Amount));
    }

    [Fact]
    public async Task Allocation_IsIncompleteAndSuppressesAmountsForUnassignedHolding()
    {
        await using var context = NewPlannedContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var instrument = Instrument("VTI", null);
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(instrument);
        await context.SaveChangesAsync();
        AddPosition(context, account, instrument, 100);
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation;

        Assert.Equal("Incomplete", allocation.Status);
        Assert.Empty(allocation.Recommendations);
        Assert.Null(allocation.MinimumContribution);
        Assert.Contains(allocation.IncompleteReasons, value => value.Contains("assigned", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Allocation_UsesUsualCycleContributionBeforeSuggestingSales()
    {
        await using var context = NewPlannedContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD", CycleDay = 1 });
        await context.SaveChangesAsync();
        AddPosition(context, account, us, 80);
        AddPosition(context, account, international, 10);
        AddPosition(context, account, bonds, 10);

        foreach (var monthsAgo in new[] { 1, 2 })
        {
            var date = DateTime.UtcNow.AddMonths(-monthsAgo);
            context.Transactions.Add(new Transaction
            {
                Id = $"growth-{monthsAgo}",
                Date = date,
                PostedAt = date,
                Description = "Income allocation",
                Category = "Income",
                LedgerCategory = "Growth",
                Amount = 100
            });
        }
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation;

        Assert.Equal("TopUp", allocation.Recommendations[0].Kind);
        Assert.Equal(100, allocation.Recommendations[0].Amount);
        Assert.Contains("before considering any sale", allocation.Recommendations[0].Message);
        Assert.DoesNotContain(allocation.Recommendations, value => value.Kind == "Sell");
        Assert.Contains(allocation.Recommendations, value => value.Kind == "Buy");
        Assert.Equal(0, allocation.MinimumContribution);
    }

    [Fact]
    public async Task Allocation_OnTrack_HasNoGuidance()
    {
        await using var context = NewPlannedContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        AddPosition(context, account, us, 66);
        AddPosition(context, account, international, 10);
        AddPosition(context, account, bonds, 24);
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation;

        Assert.Equal("OnTrack", allocation.Status);
        Assert.Empty(allocation.Recommendations);
    }

    [Fact]
    public async Task Allocation_OnlySuggestsSalesWhenUsualGrowthDepositCannotRestoreWatchBand()
    {
        await using var context = NewPlannedContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD", CycleDay = 1 });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        AddPosition(context, account, us, 80);
        AddPosition(context, account, international, 10);
        AddPosition(context, account, bonds, 10);
        var completedCycle = DateTime.UtcNow.AddMonths(-1);
        context.Transactions.Add(new Transaction
        {
            Id = "small-growth",
            Date = completedCycle,
            PostedAt = completedCycle,
            Description = "Income allocation",
            Category = "Income",
            LedgerCategory = "Growth",
            Amount = 5
        });
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation;

        Assert.Equal("TopUp", allocation.Recommendations[0].Kind);
        Assert.Equal("Buy", allocation.Recommendations[1].Kind);
        Assert.Contains(allocation.Recommendations, value => value.Kind == "Sell");
        Assert.Contains(allocation.Recommendations, value => value.Kind == "TransferBuy");
    }

    [Fact]
    public async Task ContributionPlan_SplitsARoutineDepositByTargetWhenOnTrack()
    {
        await using var context = NewPlannedContext(34, 33, 33);
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD", CycleDay = 1 });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        AddPosition(context, account, us, 340);
        AddPosition(context, account, international, 330);
        AddPosition(context, account, bonds, 330);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            AccountId = account.Id,
            Currency = "USD",
            Type = "Deposit",
            Amount = 1050,
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        AddGrowthDeposit(context, "growth-1", 1, 1000);
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation;
        var plan = allocation.ContributionPlan;

        Assert.Equal("OnTrack", allocation.Status);
        // The routine split survives even though there is nothing to rebalance.
        Assert.NotNull(plan);
        Assert.Equal(1050, plan!.Amount);
        Assert.Equal(1000, plan.RoutineContribution);
        Assert.False(plan.IsEstimated);
        Assert.Equal(357, plan.Sleeves.Single(value => value.Sleeve == "USEquity").Amount);
        Assert.Equal(346.50m, plan.Sleeves.Single(value => value.Sleeve == "InternationalExUS").Amount);
        Assert.Equal(346.50m, plan.Sleeves.Single(value => value.Sleeve == "Bonds").Amount);
        Assert.Equal(1050, plan.Sleeves.Sum(value => value.Amount));
        Assert.Contains("uninvested cash", plan.Basis, StringComparison.OrdinalIgnoreCase);
        Assert.All(plan.Sleeves, value => Assert.Equal(0, value.ProjectedDriftPercentagePoints));
    }

    [Fact]
    public async Task ContributionPlan_UsesCashAndNewMoneyToFullyCorrectLargeDrift()
    {
        await using var context = NewPlannedContext(34, 33, 33);
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD", CycleDay = 1 });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        // Bonds are heavily underweight, so the same deposit should favour them.
        AddPosition(context, account, us, 500);
        AddPosition(context, account, international, 400);
        AddPosition(context, account, bonds, 100);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            AccountId = account.Id,
            Currency = "USD",
            Type = "Deposit",
            Amount = 1100,
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        AddGrowthDeposit(context, "growth-1", 1, 100);
        await context.SaveChangesAsync();

        var plan = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation.ContributionPlan;

        Assert.NotNull(plan);
        Assert.Equal(470.59m, plan!.Amount);
        Assert.Equal(100, plan.RoutineContribution);
        var bondsAmount = plan!.Sleeves.Single(value => value.Sleeve == "Bonds").Amount;
        var usAmount = plan.Sleeves.Single(value => value.Sleeve == "USEquity").Amount;
        Assert.True(bondsAmount > usAmount, $"Expected bonds ({bondsAmount}) to receive more than US equity ({usAmount}).");
        Assert.Equal(470.59m, plan.Sleeves.Sum(value => value.Amount));
        Assert.Contains("cash already", plan.Basis, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("new money", plan.Basis, StringComparison.OrdinalIgnoreCase);
        Assert.All(plan.Sleeves, value => Assert.InRange(value.ProjectedDriftPercentagePoints, -0.01m, 0.01m));
    }

    [Fact]
    public async Task ContributionPlan_UsesMedianDepositAndFallsBackToIdleCash()
    {
        await using var context = NewPlannedContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD", CycleDay = 1 });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        AddPosition(context, account, us, 66);
        AddPosition(context, account, international, 10);
        AddPosition(context, account, bonds, 24);
        // One windfall cycle must not drag the routine figure up: 100, 100, 900 -> 100.
        AddGrowthDeposit(context, "growth-1", 1, 100);
        AddGrowthDeposit(context, "growth-2", 2, 100);
        AddGrowthDeposit(context, "growth-3", 3, 900);
        await context.SaveChangesAsync();

        var plan = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation.ContributionPlan;

        Assert.NotNull(plan);
        Assert.Equal(100, plan!.Amount);
        Assert.Equal(3, plan.CyclesObserved);
        Assert.Contains("median", plan.Basis, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ContributionPlan_FallsBackToUninvestedCashWhenThereIsNoDepositHistory()
    {
        await using var context = NewPlannedContext();
        context.FinancialSettings.Add(new FinancialSetting { Currency = "USD", CycleDay = 1 });
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        AddPosition(context, account, us, 66);
        AddPosition(context, account, international, 10);
        AddPosition(context, account, bonds, 24);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            AccountId = account.Id,
            Currency = "USD",
            Type = "Deposit",
            Amount = 150,
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        await context.SaveChangesAsync();

        var plan = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation.ContributionPlan;

        Assert.NotNull(plan);
        Assert.Equal(50, plan!.Amount);
        Assert.True(plan.IsEstimated);
        Assert.Equal(0, plan.CyclesObserved);
        Assert.Equal(50, plan.Sleeves.Sum(value => value.Amount));
    }

    [Fact]
    public async Task ContributionPlan_SplitsCashBeforeTheFirstHoldingIsBought()
    {
        await using var context = NewPlannedContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        context.InvestmentAccounts.Add(account);
        context.InvestmentCashFlows.Add(new InvestmentCashFlow
        {
            Account = account,
            Currency = "USD",
            Type = "Deposit",
            Amount = 100,
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation;

        Assert.Equal("NotStarted", allocation.Status);
        Assert.NotNull(allocation.ContributionPlan);
        Assert.Equal(100, allocation.ContributionPlan!.Amount);
        Assert.Equal(66, allocation.ContributionPlan.Sleeves.Single(value => value.Sleeve == "USEquity").Amount);
        Assert.Equal(10, allocation.ContributionPlan.Sleeves.Single(value => value.Sleeve == "InternationalExUS").Amount);
        Assert.Equal(24, allocation.ContributionPlan.Sleeves.Single(value => value.Sleeve == "Bonds").Amount);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(-100)]
    public async Task ContributionPlan_IsUnavailableWhenCashCannotBeConverted(int amount)
    {
        await using var context = NewPlannedContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var us = Instrument("VTI", "USEquity");
        var international = Instrument("VXUS", "InternationalExUS");
        var bonds = Instrument("BND", "Bonds");
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.AddRange(us, international, bonds);
        await context.SaveChangesAsync();
        AddPosition(context, account, us, 66);
        AddPosition(context, account, international, 10);
        AddPosition(context, account, bonds, 24);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (amount > 0)
        {
            context.InvestmentCashFlows.Add(new InvestmentCashFlow
            {
                AccountId = account.Id, Currency = "EUR", Type = "Deposit", Amount = amount, Date = today
            });
        }
        else
        {
            var foreign = new InvestmentInstrument { Symbol = "EUR-FUND", Name = "EUR fund", Type = "ETF", Currency = "EUR", IsCustom = true };
            context.InvestmentInstruments.Add(foreign);
            context.InvestmentTransactions.Add(new InvestmentTransaction
            {
                AccountId = account.Id, Instrument = foreign, Type = "FeeTax", CashAmount = -amount, TradeDate = today
            });
        }
        await context.SaveChangesAsync();

        var allocation = (await NewPortfolioService(context)
            .GetPortfolioAsync("1m", CancellationToken.None)).Allocation;

        Assert.Equal("OnTrack", allocation.Status);
        Assert.Null(allocation.AvailableCash);
        Assert.Null(allocation.ContributionPlan);
        Assert.Contains(allocation.IncompleteReasons, value => value.Contains("cash", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MutualFund_IsAFirstClassInstrumentType()
        => Assert.Contains("MutualFund", InvestmentKinds.InstrumentTypes);

    [Theory]
    [InlineData(2.99, "OnTrack")]
    [InlineData(3, "Watch")]
    [InlineData(4.99, "Watch")]
    [InlineData(5, "Alert")]
    public void DriftStatus_UsesInclusiveWatchAndAlertBoundaries(double drift, string expected)
        => Assert.Equal(expected, InvestmentAllocationService.ClassifyDrift((decimal)drift, 3, 5));

    private static InvestmentInstrument Instrument(string symbol, string? sleeve) => new()
    {
        Symbol = symbol,
        Name = symbol,
        Type = symbol == "BND" ? "MutualFund" : "ETF",
        Currency = "USD",
        IsCustom = false,
        ProviderSymbol = symbol,
        AllocationSleeve = sleeve
    };

    private static void AddPosition(
        Database.AppDbContext context,
        InvestmentAccount account,
        InvestmentInstrument instrument,
        decimal value)
    {
        context.InvestmentTransactions.Add(new InvestmentTransaction
        {
            AccountId = account.Id,
            InstrumentId = instrument.Id,
            Instrument = instrument,
            Type = "Buy",
            TradeDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2)),
            Units = value,
            UnitPrice = 1,
            CashAmount = value
        });
        context.MarketPriceBars.Add(new MarketPriceBar
        {
            Provider = "test",
            ExternalInstrumentId = $"{instrument.Symbol}|",
            Symbol = instrument.Symbol,
            MarketDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Close = 1
        });
    }

    private static void AddGrowthDeposit(
        Database.AppDbContext context,
        string id,
        int monthsAgo,
        decimal amount)
    {
        var date = DateTime.UtcNow.AddMonths(-monthsAgo);
        context.Transactions.Add(new Transaction
        {
            Id = id,
            Date = date,
            PostedAt = date,
            Description = "Income allocation",
            Category = "Income",
            LedgerCategory = "Growth",
            Amount = amount
        });
    }

    private static InvestmentPortfolioService NewPortfolioService(Database.AppDbContext context)
        => new(context, new InvestmentAccountingService(), new StubProvider());

    private sealed class StubProvider : IMarketDataProvider
    {
        public MarketDataProviderDescriptor Descriptor => new(
            "test", "Test data", false, MarketDataCapabilities.RequiredForActivation,
            new MarketDataQuotaPolicy(6, 750, 200));
        public Task<IReadOnlyList<InstrumentSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<InstrumentSearchResult>>([]);
        public Task<IReadOnlyList<ProviderPriceBar>> GetDailySeriesAsync(MarketInstrumentReference instrument, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderPriceBar>>([]);
        public Task<IReadOnlyList<ProviderFxBar>> GetFxSeriesAsync(string baseCurrency, string quoteCurrency, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderFxBar>>([]);
        public MarketInstrumentReference? TryResolveLegacyReference(string? symbol, string? mic)
            => string.IsNullOrWhiteSpace(symbol) ? null : new("test", $"{symbol}|{mic}");
    }
}
