using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Services.AI;
using FinancialAppApi.Services.AI.Tools;
using FinancialAppApi.Services.Loans;
using FinancialAppApi.Services.SavingsGoals;
using FinancialAppApi.Services.Stability;
using FinancialAppApi.Tests.Integration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static FinancialAppApi.Tests.AiTools.AiToolTestSupport;

namespace FinancialAppApi.Tests.AiTools;

public class DomainToolsTests
{
    [Fact]
    public async Task Analyze_FlagsDuplicatesAndInScopeAnomaliesOnlyAgainstPriorHistory()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        // Four ordinary Food spends in earlier cycles form the baseline; one earlier spike is out of scope.
        db.Transactions.AddRange(
            Txn("f1", new DateOnly(2026, 6, 1), "Lunch", -20m, "Food"),
            Txn("f2", new DateOnly(2026, 7, 1), "Lunch", -22m, "Food"),
            Txn("f3", new DateOnly(2026, 8, 1), "Lunch", -18m, "Food"),
            Txn("f4", new DateOnly(2026, 8, 20), "Lunch", -21m, "Food"),
            Txn("old-spike", new DateOnly(2026, 7, 10), "Banquet", -380m, "Food"),
            Txn("spike", new DateOnly(2026, 9, 26), "Wedding dinner", -400m, "Food"),
            Txn("dup-a", new DateOnly(2026, 9, 27), "Netflix", -15.99m, "Entertainment"),
            Txn("dup-b", new DateOnly(2026, 9, 28), "Netflix", -15.99m, "Entertainment"));
        await db.SaveChangesAsync();
        var executor = NewExecutor(new AnalyzeTransactionsTool(new AiTransactionQueryService(db)));
        var context = NewContext();

        var anomalies = Parse(await RunAsync(executor, context, "analyze_transactions", """{"kind":"anomalies"}""")).GetProperty("data");
        var duplicates = Parse(await RunAsync(executor, context, "analyze_transactions", """{"kind":"duplicates"}""")).GetProperty("data");

        var anomalyIds = anomalies.GetProperty("findings").EnumerateArray().SelectMany(f => f.GetProperty("ids").EnumerateArray()).Select(id => id.GetString()).ToList();
        Assert.Contains("spike", anomalyIds);
        Assert.DoesNotContain("old-spike", anomalyIds);
        var pair = duplicates.GetProperty("findings")[0].GetProperty("ids").EnumerateArray().Select(id => id.GetString()).ToList();
        Assert.Equal(["dup-a", "dup-b"], pair.Order());
        Assert.True(context.Evidence.Contains(AiEvidenceLedger.Transaction, "dup-b"));
    }

    [Fact]
    public async Task CategoryLimits_ProjectAnUnfinishedCycleButDoNotWarnFromOneEarlyPurchase()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        db.CategorySpendingGuides.Add(new CategorySpendingGuide { Id = "g", CategoryName = "Food", LimitAmount = 300m, EffectiveFromCycleKey = "2026-01" });
        db.TransactionCategories.Add(new TransactionCategory { Name = "Food", Type = CategoryFlowType.Both });
        db.Transactions.Add(Txn("food", new DateOnly(2026, 9, 26), "Groceries", -250m, "Food"));
        await db.SaveChangesAsync();
        var tool = new GetCategoryLimitsTool(db, new AiTransactionQueryService(db), NewBillStatuses(db));

        var data = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_category_limits")).GetProperty("data");

        var food = data.GetProperty("limits")[0];
        Assert.Equal("2026-09", data.GetProperty("cycle").GetString());
        Assert.Equal(250m, food.GetProperty("spent").GetDecimal());
        Assert.Equal(50m, food.GetProperty("remaining").GetDecimal());
        // 250 over 5 elapsed days stretched across a 30-day cycle projects 1500. One purchase five days in is
        // too little to trust that pace, so the status rests on what is spent: still within the limit.
        Assert.Equal(1500m, food.GetProperty("projectedSpend").GetDecimal());
        Assert.Equal("Low", food.GetProperty("confidence").GetString());
        Assert.Equal("OnTrack", food.GetProperty("status").GetString());
    }

    [Fact]
    public async Task BudgetPlan_ReportsAllocationAndStabilityFundAgainstTarget()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        db.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = CycleDay, HideSensitive = false, TargetStabilityFund = 1000m,
            EssentialsAlloc = 0.5m, GrowthAlloc = 0.2m, StabilityAlloc = 0.2m, RewardsAlloc = 0.1m
        });
        db.Transactions.Add(Txn("fund", new DateOnly(2026, 9, 26), "Top up", 400m, "Savings", "Stability"));
        await db.SaveChangesAsync();
        var tool = new GetBudgetPlanTool(db, new StabilityRecoveryService(db, new CycleBalanceService(db)));
        var executor = NewExecutor(tool);

        var data = Parse(await RunAsync(executor, NewContext(), "get_budget_plan")).GetProperty("data");
        var hidden = Parse(await RunAsync(NewExecutor(tool), NewContext(sensitive: true), "get_budget_plan")).GetProperty("data");

        Assert.Equal(0.2m, data.GetProperty("allocation").GetProperty("growth").GetDecimal());
        var fund = data.GetProperty("stabilityFund");
        Assert.Equal(400m, fund.GetProperty("currentBalance").GetDecimal());
        Assert.Equal(40m, fund.GetProperty("percentReached").GetDecimal());
        Assert.Equal(600m, fund.GetProperty("stillNeeded").GetDecimal());
        Assert.False(hidden.TryGetProperty("allocation", out _));
        Assert.False(hidden.TryGetProperty("stabilityFund", out _));
    }

    // "If I took another RM200 from the emergency fund, how much do I repay next cycle?" was answered
    // as "everything owed plus 200", because the tool only gave the total. The schedule and the
    // what-if now come from the IOU planner.
    [Fact]
    public async Task BudgetPlan_GivesTheReloadScheduleAndAWithdrawalWhatIf()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        db.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = CycleDay, HideSensitive = false, TargetStabilityFund = 1000m,
            EssentialsAlloc = 0.5m, GrowthAlloc = 0.2m, StabilityAlloc = 0.2m, RewardsAlloc = 0.1m
        });
        db.Transactions.AddRange(
            Txn("fill", new DateOnly(2026, 8, 26), "Top up", 1000m, "Savings", "Stability"),
            Txn("car", new DateOnly(2026, 8, 28), "Car repair", -300m, "Transport", "Stability"),
            Txn("vet", new DateOnly(2026, 9, 27), "Vet", -100m, "Pets", "Stability"));
        await db.SaveChangesAsync();
        var tool = new GetBudgetPlanTool(db, new StabilityRecoveryService(db, new CycleBalanceService(db)));

        var data = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_budget_plan", """{"extraWithdrawal":200}""")).GetProperty("data");

        Assert.Equal(400m, data.GetProperty("stabilityFund").GetProperty("owedBackFromDrawdowns").GetDecimal());
        var plan = data.GetProperty("reloadPlan");
        // August's 300 asks its 100 share; September's 100 adds 33.34 from next cycle.
        Assert.Equal(100m, plan.GetProperty("currentCycle").GetProperty("dueThisCycle").GetDecimal());
        Assert.Equal(133.34m, plan.GetProperty("paymentNextCycle").GetDecimal());
        var withdrawals = plan.GetProperty("withdrawals").EnumerateArray().ToList();
        Assert.Equal(["2026-08", "2026-09"], withdrawals.Select(item => item.GetProperty("tookOutInCycle").GetString()));
        Assert.Equal([100m, 33.34m], withdrawals.Select(item => item.GetProperty("perCycle").GetDecimal()));
        // Oldest first: the payment finishes August's withdrawal before September's, and a paid-off
        // withdrawal's share drops out.
        Assert.Equal([100m, 133.34m, 100m, 33.34m, 33.32m], PutBacks(plan.GetProperty("upcoming")));
        Assert.Equal("2026-09-25", plan.GetProperty("upcoming")[0].GetProperty("cycle").GetProperty("from").GetString());

        var whatIf = data.GetProperty("whatIf");
        Assert.True(whatIf.GetProperty("createsObligation").GetBoolean());
        Assert.Equal(100m, whatIf.GetProperty("dueThisCycle").GetDecimal());
        Assert.Equal([100m, 200.01m, 100.01m, 66.67m, 66.67m, 66.64m], PutBacks(whatIf.GetProperty("upcoming")));
        Assert.Equal(66.67m, whatIf.GetProperty("upcoming")[1].GetProperty("changeFromCurrentPlan").GetDecimal());

        var hidden = Parse(await RunAsync(NewExecutor(tool), NewContext(sensitive: true), "get_budget_plan", """{"extraWithdrawal":200}""")).GetProperty("data");
        Assert.False(hidden.TryGetProperty("reloadPlan", out _));
        Assert.False(hidden.TryGetProperty("whatIf", out _));

        static List<decimal> PutBacks(System.Text.Json.JsonElement cycles) =>
            cycles.EnumerateArray().Select(cycle => cycle.GetProperty("putBack").GetDecimal()).ToList();
    }

    [Fact]
    public async Task BudgetPlan_AWithdrawalThatLeavesTheFundAtTargetOwesNothing()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        db.FinancialSettings.Add(new FinancialSetting { CycleDay = CycleDay, HideSensitive = false, TargetStabilityFund = 1000m, StabilityAlloc = 0.2m });
        db.Transactions.Add(Txn("fill", new DateOnly(2026, 8, 26), "Top up", 1500m, "Savings", "Stability"));
        await db.SaveChangesAsync();
        var tool = new GetBudgetPlanTool(db, new StabilityRecoveryService(db, new CycleBalanceService(db)));

        var whatIf = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_budget_plan", """{"extraWithdrawal":200}""")).GetProperty("data").GetProperty("whatIf");

        Assert.False(whatIf.GetProperty("createsObligation").GetBoolean());
        Assert.Empty(whatIf.GetProperty("upcoming").EnumerateArray());
    }

    [Fact]
    public async Task LedgerForecast_ProjectsFromTheBucketBalanceAndActiveCycleAverage()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        TestHelpers.SeedLedgerAccounts(db);
        foreach (var (id, date) in new[] { ("g6", new DateOnly(2026, 6, 26)), ("g7", new DateOnly(2026, 7, 26)), ("g8", new DateOnly(2026, 8, 26)) })
        {
            var deposit = Txn(id, date, "Invest", 200m, "Savings", "Growth");
            deposit.AccountId = TestHelpers.AccountIdFor("Growth");
            db.Transactions.Add(deposit);
        }
        await db.SaveChangesAsync();
        var accounts = NewAccountService(db);
        var balance = (await accounts.GetBalancesAsync(await accounts.GetAccountsAsync()))[TestHelpers.AccountIdFor("Growth")];
        var tool = new ForecastLedgerBalanceTool(new AiTransactionQueryService(db), accounts);

        var data = Parse(await RunAsync(NewExecutor(tool), NewContext(), "forecast_ledger_balance",
            $$"""{"ledgerCategory":"Growth","targetAmount":{{balance + 1000m}}}""")).GetProperty("data");
        var hidden = Parse(await RunAsync(NewExecutor(tool), NewContext(sensitive: true), "forecast_ledger_balance",
            """{"ledgerCategory":"Growth","targetAmount":5000}"""));

        Assert.Equal(balance, data.GetProperty("currentBalance").GetDecimal());
        // Three of the six rate cycles had activity; empty cycles are skipped, never averaged as zero.
        Assert.Equal(200m, data.GetProperty("savingsPerCycle").GetDecimal());
        Assert.Equal(5, data.GetProperty("estimatedCycles").GetInt32());
        Assert.Equal("estimated-from-completed-cycles", data.GetProperty("status").GetString());
        Assert.False(hidden.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task GoalsAndRewards_ListsWishlistAffordabilityAndHidesItInSensitiveMode()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        db.WishlistItems.Add(new WishlistItem { Name = "Camera", Price = 537.19m, Priority = "High", IsActive = true, CreatedAt = new DateTime(2026, 1, 1) });
        await db.SaveChangesAsync();
        var tool = new GetGoalsAndRewardsTool(db, NewGoalService(db), new AiTransactionQueryService(db));

        var visible = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_goals_and_rewards")).GetProperty("data");
        var hidden = await RunAsync(NewExecutor(tool), NewContext(sensitive: true), "get_goals_and_rewards");

        var camera = visible.GetProperty("rewards")[0];
        Assert.Equal("Camera", camera.GetProperty("name").GetString());
        Assert.False(camera.GetProperty("claimable").GetBoolean());
        Assert.Equal("insufficient-history", visible.GetProperty("forecast")[0].GetProperty("status").GetString());
        Assert.DoesNotContain("537.19", hidden.Output);
        Assert.DoesNotContain("claimable", hidden.Output);
        Assert.Contains("Camera", hidden.Output);
    }

    // A Growth commitment's earmark lives in the Growth pool; reporting only Rewards would let the
    // assistant describe that commitment against money it never draws on.
    [Fact]
    public async Task GoalsAndRewards_ReportsAPoolForEveryBucketWithAnOpenCommitment()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        db.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Brokerage top-up",
            TargetAmount = 500m,
            TargetDate = new DateTime(2026, 12, 20),
            Status = SavingsGoalStatus.Active,
            Priority = "Medium",
            FundingBucket = SavingsGoalFundingBucket.Growth,
        });
        await db.SaveChangesAsync();
        var tool = new GetGoalsAndRewardsTool(db, NewGoalService(db), new AiTransactionQueryService(db));

        var data = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_goals_and_rewards")).GetProperty("data");

        var buckets = data.GetProperty("pools").EnumerateArray()
            .Select(pool => pool.GetProperty("fundingBucket").GetString())
            .ToList();
        Assert.Equal([SavingsGoalFundingBucket.Rewards, SavingsGoalFundingBucket.Growth], buckets);
        Assert.Equal("Growth", data.GetProperty("goals")[0].GetProperty("fundingBucket").GetString());
    }

    // The Accounts page shows the whole balance. Quoting it with the bills already taken off gave a
    // second "balance" for the same bucket, with nothing to explain the gap.
    [Fact]
    public async Task GoalsAndRewards_ReportsTheWholeBalanceAndTheBillsHeldFromIt()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        TestHelpers.SeedLedgerAccounts(db);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        db.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        var deposit = Txn("deposit", today, "Rewards deposit", 500m, "Savings", "Rewards");
        deposit.AccountId = TestHelpers.AccountIdFor("Rewards");
        db.Transactions.Add(deposit);
        db.RecurringPayments.Add(new RecurringPayment
        {
            Id = "music", Name = "Music", Amount = 87.25m, Category = "Subscriptions", LedgerCategory = "Rewards",
            AccountId = TestHelpers.AccountIdFor("Rewards"), Frequency = "Monthly", DueDate = today.Day,
            StartDate = today.ToString("yyyy-MM-dd"), NextDueDate = today.ToString("yyyy-MM-dd"), Active = true,
        });
        await db.SaveChangesAsync();
        var tool = new GetGoalsAndRewardsTool(db, NewGoalService(db), new AiTransactionQueryService(db));

        var pool = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_goals_and_rewards"))
            .GetProperty("data").GetProperty("pools")[0];
        var hidden = await RunAsync(NewExecutor(tool), NewContext(sensitive: true), "get_goals_and_rewards");

        Assert.Equal(500m, pool.GetProperty("balance").GetDecimal());
        Assert.Equal(87.25m, pool.GetProperty("billsReserved").GetDecimal());
        Assert.Equal(412.75m, pool.GetProperty("free").GetDecimal());
        Assert.DoesNotContain("87.25", hidden.Output);
    }

    [Fact]
    public async Task GoalsAndRewards_UsesCurrentBudgetWhenPreviousCyclesHaveNoPositiveRewards()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        TestHelpers.SeedLedgerAccounts(db);
        db.FinancialSettings.Add(new FinancialSetting { CycleDay = CycleDay, RewardsAlloc = 0.10m });
        db.Transactions.AddRange(
            Txn("income", NewContext().Today, "Salary", 1000m, "Salary", "Income"),
            Txn("old", NewContext().Today.AddMonths(-1), "Groceries", -25m, "Food", "Essentials"));
        db.WishlistItems.Add(new WishlistItem { Name = "Camera", Price = 100m, IsActive = true });
        await db.SaveChangesAsync();
        var tool = new GetGoalsAndRewardsTool(db, NewGoalService(db), new AiTransactionQueryService(db));

        var forecast = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_goals_and_rewards"))
            .GetProperty("data").GetProperty("forecast")[0];

        Assert.Equal("estimated", forecast.GetProperty("status").GetString());
        Assert.Equal(100m, forecast.GetProperty("savingsPerCycle").GetDecimal());
        // Income arrives at the next cycle start, which covers the 100 still needed.
        var next = AiCycleResolver.Current(NewContext().Today, NewContext().CycleDay).AddCycles(1);
        Assert.Equal(AiCycleResolver.Range(next, NewContext().CycleDay).FirstDate.ToString("yyyy-MM-dd"), forecast.GetProperty("estimatedDate").GetString());
    }

    // The Rewards page budgets each salary by the plan it was posted under; raising the share later
    // must not make Ask AI quote a bigger one for pay that already arrived.
    [Fact]
    public async Task GoalsAndRewards_BudgetsEachSalaryByItsOwnPlan()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        TestHelpers.SeedLedgerAccounts(db);
        db.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = CycleDay, EssentialsAlloc = 0.40m, GrowthAlloc = 0.25m, StabilityAlloc = 0.15m, RewardsAlloc = 0.20m,
        });
        var salary = Txn("income", NewContext().Today, "Salary", 4000m, "Salary", "Income");
        StabilityPlanRevision Revision(DateTime effectiveAt, decimal essentials, decimal rewards) => new()
        {
            EffectiveAt = effectiveAt, EssentialsAlloc = essentials, GrowthAlloc = 0.25m, StabilityAlloc = 0.15m, RewardsAlloc = rewards,
        };
        db.StabilityPlanRevisions.AddRange(
            Revision(DateTime.UnixEpoch, 0.50m, 0.10m),
            Revision(DateTime.SpecifyKind(salary.PostedAt, DateTimeKind.Utc).AddHours(1), 0.40m, 0.20m));
        db.Transactions.Add(salary);
        db.WishlistItems.Add(new WishlistItem { Name = "Camera", Price = 400m, IsActive = true });
        await db.SaveChangesAsync();
        var tool = new GetGoalsAndRewardsTool(db, NewGoalService(db), new AiTransactionQueryService(db));

        var forecast = Parse(await RunAsync(NewExecutor(tool), NewContext(), "get_goals_and_rewards"))
            .GetProperty("data").GetProperty("forecast")[0];

        Assert.Equal(400m, forecast.GetProperty("savingsPerCycle").GetDecimal());
    }

    [Fact]
    public async Task GoalsAndRewards_ExcludesFullyFundedCommitmentsFromFutureSavingsRate()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        TestHelpers.SeedLedgerAccounts(db);
        var context = NewContext();
        var current = AiCycleResolver.Current(context.Today, context.CycleDay);
        db.FinancialSettings.Add(new FinancialSetting { CycleDay = context.CycleDay });
        var deposit = Txn("deposit", AiCycleResolver.Range(current.AddCycles(-1), context.CycleDay).FirstDate,
            "Rewards deposit", 100m, "Savings", "Rewards");
        deposit.AccountId = TestHelpers.AccountIdFor("Rewards");
        db.Transactions.Add(deposit);
        db.SavingsGoals.Add(new SavingsGoal
        {
            Name = "Funded commitment",
            FundingBucket = SavingsGoalFundingBucket.Rewards,
            TargetAmount = 100m,
            EarmarkedAmount = 100m,
            TargetDate = context.Today.ToDateTime(TimeOnly.MinValue),
            CycleFundedKey = current.Key,
            CycleFundedAmount = 100m,
        });
        db.WishlistItems.Add(new WishlistItem { Name = "Camera", Price = 100m, IsActive = true });
        await db.SaveChangesAsync();
        var clock = new FinancialClock(TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
            new FixedTimeProvider(new DateTimeOffset(context.Today.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)));
        var tool = new GetGoalsAndRewardsTool(db, NewGoalService(db, clock), new AiTransactionQueryService(db));

        var data = Parse(await RunAsync(NewExecutor(tool), context, "get_goals_and_rewards")).GetProperty("data");
        var forecast = data.GetProperty("forecast")[0];

        Assert.Equal(100m, data.GetProperty("pools")[0].GetProperty("requiredPerCycleTotal").GetDecimal());
        Assert.Equal("estimated", forecast.GetProperty("status").GetString());
        Assert.Equal(100m, forecast.GetProperty("savingsPerCycle").GetDecimal());
    }

    [Fact]
    public async Task Loans_WithNoLoansAnswerEmptyAndRejectAnUnknownId()
    {
        await using var db = TestHelpers.NewInMemoryContext();
        var executor = NewExecutor(new GetLoansTool(new LoanService(db)));

        var all = Parse(await RunAsync(executor, NewContext(), "get_loans")).GetProperty("data");
        var unknown = Parse(await RunAsync(executor, NewContext(), "get_loans", """{"loanId":"nope"}"""));

        Assert.Equal(0, all.GetProperty("totalLoans").GetInt32());
        Assert.False(unknown.GetProperty("ok").GetBoolean());
        Assert.Contains("get_loans", unknown.GetProperty("error").GetString());
    }

    [Fact]
    public async Task EveryToolIsRegisteredInTheRealHostAndInvestmentsStayHiddenInSensitiveMode()
    {
        using var factory = new FinancialApiFactory();
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().SetCurrentUser(TestHelpers.DefaultUserId);
        var registry = scope.ServiceProvider.GetRequiredService<AiToolRegistry>();
        var executor = scope.ServiceProvider.GetRequiredService<AiToolExecutor>();

        Assert.Equal(
            [
                "analyze_transactions", "compare_cycles", "forecast_cash_flow", "forecast_ledger_balance", "get_accounts", "get_budget_plan",
                "get_category_limits", "get_cycle_summary", "get_goals_and_rewards", "get_investments", "get_loans",
                "get_purchase_pattern", "get_recurring", "get_spending_breakdown", "search_transactions"
            ],
            registry.Definitions.Select(definition => definition.Name));
        var hidden = Parse(await RunAsync(executor, NewContext(sensitive: true), "get_investments"));
        Assert.Contains("sensitive mode", hidden.GetProperty("error").GetString());
    }

    private static AiRecurringBillStatusService NewBillStatuses(AppDbContext db) => new(
        db,
        new RecurringOccurrenceLedgerService(db, new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance), FinancialClock.Utc));

    private static LedgerAccountService NewAccountService(AppDbContext db) => new(
        db,
        new LedgerAccountBalanceService(db, new CycleBalanceService(db), FinancialClock.Utc),
        new CycleBalanceService(db),
        FinancialClock.Utc);

    private static SavingsGoalService NewGoalService(AppDbContext db, FinancialClock? clock = null) => new(
        db,
        new CycleBalanceService(db),
        clock ?? FinancialClock.Utc,
        new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
