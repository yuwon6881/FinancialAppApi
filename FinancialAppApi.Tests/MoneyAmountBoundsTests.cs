using FinancialAppApi.Controllers;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Accounts;
using FinancialAppApi.Services.Investments;
using FinancialAppApi.Services.Loans;
using FinancialAppApi.Services.SavingsGoals;
using FinancialAppApi.Services.Stability;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FinancialAppApi.Tests;

public sealed class MoneyAmountBoundsTests
{
    private const decimal OverLimit = FinancialConstants.MaxMoneyAmount + 0.01m;

    [Fact]
    public async Task LedgerAccount_RejectsExcessiveOpeningBalanceWithDistinctMessageAndRejectsOverLimitReconcile()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = new LedgerAccountService(
            context,
            new LedgerAccountBalanceService(context),
            new CycleBalanceService(context));

        var positiveOver = await service.CreateAsync(new LedgerAccountMutation(
            "acct-over", "Main", "Essentials", LedgerAccountKind.Bank, false, 100_000_000_000m));
        var cardUnder = await service.CreateAsync(new LedgerAccountMutation(
            "acct-card-under", "Card", "Essentials", LedgerAccountKind.CreditCard, false, -OverLimit));

        Assert.Equal(LedgerAccountMutationStatus.Invalid, positiveOver.Status);
        Assert.Equal($"Opening amount cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.", positiveOver.Message);
        Assert.Equal(LedgerAccountMutationStatus.Invalid, cardUnder.Status);
        Assert.Equal($"Opening credit card balance cannot be below -{FinancialConstants.MaxMoneyAmountLabel}.", cardUnder.Message);

        await service.CreateAsync(new LedgerAccountMutation("acct-ok", "Ok", "Essentials", LedgerAccountKind.Bank, false, 100m));
        var reconcileOver = await service.ReconcileAsync(new LedgerAccountReconcileRequest(
            "op-over-1",
            "Essentials",
            100m,
            [new LedgerAccountReconcileTarget("acct-ok", "Ok", LedgerAccountKind.Bank, false, 100m, OverLimit)],
            "Over limit"));

        Assert.Equal(LedgerAccountMutationStatus.Invalid, reconcileOver.Status);
        Assert.Contains(FinancialConstants.MaxMoneyAmountLabel, reconcileOver.Message);
    }

    [Fact]
    public async Task Transactions_RejectAmountsAndRecoveryTopUpsAboveMaxMoneyAmount()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { UserId = TestHelpers.DefaultUserId, CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-bills", UserId = TestHelpers.DefaultUserId, Name = "Bills", Type = CategoryFlowType.Outflow });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-salary", UserId = TestHelpers.DefaultUserId, Name = "Salary", Type = CategoryFlowType.Inflow });
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = "acct-essentials",
            UserId = TestHelpers.DefaultUserId,
            Name = "Essentials",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank
        });
        await context.SaveChangesAsync();

        var cycleBalance = new CycleBalanceService(context);
        var service = new TransactionPersistenceService(
            context,
            cycleBalance,
            new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance),
            new StabilityRecoveryService(context, cycleBalance, FinancialClock.Utc));

        var absurdCreate = await service.CreateTransactionAsync(new TransactionMutationRequest(
            "tx-absurd", "2026-07-10", null, "Absurd bill", "Bills", "Essentials",
            ObfuscationHelper.Obfuscate(10_000_000_000_000m), null, null, null, null, null, "acct-essentials", null));
        Assert.Equal(TransactionMutationStatus.InvalidAmount, absurdCreate.Status);

        var absurdRecovery = await service.CreateTransactionAsync(new TransactionMutationRequest(
            "tx-absurd-recovery", "2026-07-10", null, "Salary", "Salary", "Income",
            ObfuscationHelper.Obfuscate(1000m), null, null, null, ObfuscationHelper.Obfuscate(OverLimit), null, null, null));
        Assert.Equal(TransactionMutationStatus.InvalidAmount, absurdRecovery.Status);

        context.Transactions.Add(new Transaction
        {
            Id = "tx-valid",
            UserId = TestHelpers.DefaultUserId,
            Date = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc),
            Description = "Groceries",
            Category = "Bills",
            LedgerCategory = "Essentials",
            Amount = -50m,
            AccountId = "acct-essentials"
        });
        await context.SaveChangesAsync();

        var absurdUpdate = await service.UpdateTransactionAsync("tx-valid", new TransactionMutationRequest(
            "tx-valid", "2026-07-10", null, "Groceries", "Bills", "Essentials",
            ObfuscationHelper.Obfuscate(-OverLimit), null, null, null, null, null, "acct-essentials", null));
        Assert.Equal(TransactionMutationStatus.InvalidAmount, absurdUpdate.Status);
    }

    [Fact]
    public async Task RecurringLoansWishlistGoalsAndSettings_RejectAbsurdMoneyAmountsWithValidationErrors()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { UserId = TestHelpers.DefaultUserId, CycleDay = 1 });
        context.TransactionCategories.Add(new TransactionCategory { Id = "cat-bills-rec", UserId = TestHelpers.DefaultUserId, Name = "Bills", Type = CategoryFlowType.Outflow });
        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = "acct-essentials",
            UserId = TestHelpers.DefaultUserId,
            Name = "Essentials",
            Bucket = "Essentials",
            Kind = LedgerAccountKind.Bank
        });
        await context.SaveChangesAsync();

        var cycleBalance = new CycleBalanceService(context);
        var occurrences = new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance);
        var recurringController = new RecurringPaymentsController(
            new RecurringPaymentService(context),
            new RecurringPaymentPayEarlyService(context, occurrences, cycleBalance))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var createBill = await recurringController.PostRecurringPayment(new RecurringPaymentDto
        {
            Id = "rec-over",
            Name = "Absurd Bill",
            Frequency = "Monthly",
            Category = "Bills",
            LedgerCategory = "Essentials",
            AccountId = "acct-essentials",
            Amount = ObfuscationHelper.Obfuscate(1_000_000_000_000m),
            StartDate = "2026-07-01"
        });
        Assert.IsType<BadRequestObjectResult>(createBill.Result);

        var loanService = new LoanService(context);
        var loanResult = await loanService.CreateLoanAsync(new Loan
        {
            Id = "loan-over",
            Name = "Absurd loan",
            RecurringPaymentId = "rec-missing",
            OpeningPrincipal = OverLimit,
            TrackingStartDate = new DateOnly(2026, 7, 1),
            AnnualRatePercent = 5m,
            TermPeriods = 12,
            InterestMethod = LoanInterestMethod.ReducingBalance,
            RateBasis = LoanRateBasis.Yearly
        });
        Assert.Equal(LoanMutationStatus.Invalid, loanResult.Status);

        var txService = new TransactionPersistenceService(
            context, cycleBalance, occurrences, new StabilityRecoveryService(context, cycleBalance, FinancialClock.Utc));
        var loansController = new LoansController(
            loanService,
            new LoanRepaymentService(context, loanService, txService, FinancialClock.Utc))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var settleOver = await loansController.FullSettlementRepayment("loan-any", new FullSettlementRepaymentDto
        {
            LenderQuoteAmount = ObfuscationHelper.Obfuscate(99_999_999_999m),
            AccountId = "acct-essentials"
        });
        Assert.IsType<BadRequestObjectResult>(settleOver);

        var goalService = new SavingsGoalService(context, cycleBalance);
        var wishlistService = new WishlistService(context, cycleBalance, goalService);
        var wishOver = await wishlistService.CreateWishlistItemAsync(new WishlistItem { Name = "Island", Price = OverLimit });
        Assert.Equal(WishlistMutationStatus.PriceInvalid, wishOver.Status);

        var goalOver = await goalService.CreateGoalAsync(new SavingsGoal { Name = "Space", TargetAmount = OverLimit, TargetDate = DateTime.UtcNow.AddMonths(3) });
        Assert.Equal(SavingsGoalMutationStatus.TargetInvalid, goalOver.Status);
        Assert.Equal(SavingsGoalMutationStatus.ContributionInvalid, (await goalService.ContributeAsync(1, OverLimit)).Status);
        Assert.Equal(SavingsGoalMutationStatus.ContributionInvalid, (await goalService.RecordInterestAsync(1, OverLimit, "acct-essentials", "op-1")).Status);

        var financialService = new FinancialService(
            context, cycleBalance, new RecurringPaymentAlertService(context, occurrences), occurrences);
        var settingsError = await financialService.UpdateSettingsAsync(new FinancialSettingsUpdate(
            ObfuscationHelper.Obfuscate(OverLimit), 0.5m, 0.2m, 0.1m, 0.2m, 1, null, null, "USD", null));
        Assert.NotNull(settingsError);
    }

    [Fact]
    public async Task Investments_RejectAbsurdAndMultiplicationOverflowInputs()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var account = new InvestmentAccount { Name = "Broker", BaseCurrency = "USD" };
        var instrument = new InvestmentInstrument { Symbol = "FUND", Name = "Fund", Type = "ETF", Currency = "USD", IsCustom = true };
        context.InvestmentAccounts.Add(account);
        context.InvestmentInstruments.Add(instrument);
        await context.SaveChangesAsync();

        var accounting = new InvestmentAccountingService();
        var provider = new NullMarketDataProvider();
        var controller = new InvestmentsController(
            context,
            new InvestmentPortfolioService(context, accounting, provider),
            accounting,
            new InvestmentHistoryValidationService(context, accounting),
            new InstrumentHistoryService(context, accounting, provider),
            new InvestmentQueryService(context),
            new InvestmentMarketDataService(
                context, provider, Options.Create(new MarketDataOptions { ActiveProvider = provider.Descriptor.Id }),
                NullLogger<InvestmentMarketDataService>.Instance),
            provider,
            new InvestmentSnapshotService(
                context, accounting, provider,
                FinancialClock.Utc,
                NullLogger<InvestmentSnapshotService>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var overFlow = await controller.CreateCashFlow(new CashFlowMutationDto(
            account.Id, "USD", "Deposit", FinancialConstants.MaxInvestmentAmount + 1m,
            new DateOnly(2026, 7, 1)));
        Assert.IsType<BadRequestObjectResult>(overFlow.Result);

        var mulOverflow = await controller.CreateTransaction(new InvestmentTransactionMutationDto(
            account.Id, instrument.Id, "Buy", new DateOnly(2026, 7, 1),
            100_000_000_000_000m, 100_000_000_000_000_000m, null, 0m, 0m));
        Assert.IsType<BadRequestObjectResult>(mulOverflow.Result);
    }

    private sealed class NullMarketDataProvider : IMarketDataProvider
    {
        public MarketDataProviderDescriptor Descriptor => new(
            "bounds-test", "Bounds test provider", false,
            MarketDataCapabilities.RequiredForActivation,
            new MarketDataQuotaPolicy(10, 100, 100));
        public Task<IReadOnlyList<InstrumentSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<InstrumentSearchResult>>([]);
        public Task<IReadOnlyList<ProviderPriceBar>> GetDailySeriesAsync(MarketInstrumentReference instrument, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderPriceBar>>([]);
        public Task<IReadOnlyList<ProviderFxBar>> GetFxSeriesAsync(string baseCurrency, string quoteCurrency, DateOnly startDate, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ProviderFxBar>>([]);
        public MarketInstrumentReference? TryResolveLegacyReference(string? symbol, string? mic) => null;
    }
}
