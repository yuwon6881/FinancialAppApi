using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests;

public class RecurringPaymentAlertServiceTests
{
    [Theory]
    [InlineData("Essentials")]
    [InlineData("Growth")]
    [InlineData("Rewards")]
    public async Task RecoveryReservesEarlierBillsWithoutCountingCurrentAlertsTwice(string bucket)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = MonthlyHousehold();
        payment.LedgerCategory = bucket;
        context.RecurringPayments.Add(payment);
        await context.SaveChangesAsync();
        var service = NewService(context, new DateTimeOffset(2026, 8, 28, 12, 0, 0, TimeSpan.Zero));
        var result = await service.GetDashboardAlertsAsync(28, [payment], new DateOnly(2026, 8, 28), default);
        Assert.Equal(2, result.Alerts.Count);
        Assert.Equal(bucket == "Essentials" ? 870m : 0m, result.Essentials);
        Assert.Equal(bucket == "Growth" ? 870m : 0m, result.Growth);
        Assert.Equal(bucket == "Rewards" ? 870m : 0m, result.Rewards);
    }

    [Fact]
    public async Task GetSubscriptionAlertsAsync_DoesNotAlertForOccurrencePaidBeforeItsCycle()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 28 });
        var payment = MonthlyHousehold();
        context.RecurringPayments.Add(payment);
        var settlement = new Transaction
        {
            Id = "household-payearly",
            Date = new DateTime(2026, 7, 25),
            Description = "Household",
            Amount = -870m,
            Category = "HouseHold",
            LedgerCategory = "Stability",
            RecurringPaymentId = "household",
            RecurringOccurrenceDate = new DateOnly(2026, 7, 28)
        };
        context.Transactions.Add(settlement);
        context.RecurringPaymentOccurrences.Add(
            PaidOccurrence(payment, new DateOnly(2026, 7, 28), settlement));
        await context.SaveChangesAsync();

        var alerts = await NewService(context, new DateTimeOffset(2026, 7, 28, 12, 0, 0, TimeSpan.Zero))
            .GetSubscriptionAlertsAsync();

        Assert.Empty(alerts);
    }

    // Untagged pre-ledger history is fenced off by OccurrenceTrackingStartDate, not matched by
    // posting date. Occurrences before that date are never materialised at all, so a bill the
    // user settled long before the occurrence ledger existed cannot be nagged about now -- which
    // is the invariant the old posting-date fallback existed to protect.
    [Fact]
    public async Task GetSubscriptionAlertsAsync_DoesNotAlertForOccurrencesBeforeTrackingStarted()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 28 });
        var payment = MonthlyHousehold();
        payment.StartDate = "2026-01-28";
        payment.OccurrenceTrackingStartDate = new DateOnly(2026, 7, 29);
        context.RecurringPayments.Add(payment);
        context.Transactions.Add(new Transaction
        {
            Id = "household-legacy",
            Date = new DateTime(2026, 7, 28),
            Description = "Household",
            Amount = -870m,
            Category = "HouseHold",
            LedgerCategory = "Stability",
            RecurringPaymentId = "household"
        });
        await context.SaveChangesAsync();

        var alerts = await NewService(context, new DateTimeOffset(2026, 7, 28, 12, 0, 0, TimeSpan.Zero))
            .GetSubscriptionAlertsAsync();

        Assert.Empty(alerts);
    }

    [Fact]
    public async Task GetSubscriptionAlertsAsync_AnnualPaymentAlertsInItsBillingMonth()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(AnnualInsurance());
        await context.SaveChangesAsync();

        var alerts = await NewService(context, new DateTimeOffset(2028, 5, 15, 12, 0, 0, TimeSpan.Zero))
            .GetSubscriptionAlertsAsync();

        var alert = Assert.Single(alerts);
        var json = JsonSerializer.SerializeToElement(alert);
        Assert.Equal("insurance", json.GetProperty("recurringPaymentId").GetString());
        Assert.Equal("2028-05-15", json.GetProperty("billingDate").GetString());
    }

    [Fact]
    public async Task GetSubscriptionAlertsAsync_CarriesThePaymentModeTheReviewActionsDependOn()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        var payment = AnnualInsurance();
        payment.PaymentMode = RecurringPaymentMode.AutoDeduct;
        context.RecurringPayments.Add(payment);
        await context.SaveChangesAsync();

        var alerts = await NewService(context, new DateTimeOffset(2028, 5, 15, 12, 0, 0, TimeSpan.Zero))
            .GetSubscriptionAlertsAsync();

        // The review sheet hides part payment for auto-deduct bills, which the API rejects.
        var json = JsonSerializer.SerializeToElement(Assert.Single(alerts));
        Assert.Equal(RecurringPaymentMode.AutoDeduct, json.GetProperty("paymentMode").GetString());
        Assert.Equal(RecurringOccurrenceStatus.Pending, json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task GetSubscriptionAlertsAsync_AnnualPaymentDoesNotAlertOutsideItsBillingMonth()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        context.RecurringPayments.Add(AnnualInsurance("2029-05-15"));
        await context.SaveChangesAsync();

        var alerts = await NewService(context, new DateTimeOffset(2029, 4, 30, 12, 0, 0, TimeSpan.Zero))
            .GetSubscriptionAlertsAsync();

        Assert.Empty(alerts);
    }

    [Fact]
    public async Task GetSubscriptionAlertsAsync_AnnualPaymentPaidEarlyDoesNotAlert()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        var payment = AnnualInsurance("2029-05-15");
        context.RecurringPayments.Add(payment);
        var settlement = new Transaction
        {
            Id = "insurance-payearly",
            Date = new DateTime(2029, 5, 10),
            Description = "Insurance",
            Amount = -1200m,
            Category = "Insurance",
            LedgerCategory = "Stability",
            RecurringPaymentId = "insurance",
            RecurringOccurrenceDate = new DateOnly(2029, 5, 15)
        };
        context.Transactions.Add(settlement);
        context.RecurringPaymentOccurrences.Add(
            PaidOccurrence(payment, new DateOnly(2029, 5, 15), settlement));
        await context.SaveChangesAsync();

        var alerts = await NewService(context, new DateTimeOffset(2029, 5, 15, 12, 0, 0, TimeSpan.Zero))
            .GetSubscriptionAlertsAsync();

        Assert.Empty(alerts);
    }

    [Fact]
    public async Task GetSubscriptionAlertsAsync_RetainsUnsettledBillAfterScheduleEnds()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting { CycleDay = 1 });
        var payment = MonthlyHousehold();
        payment.EndDate = "2026-07-28";
        context.RecurringPayments.Add(payment);
        await context.SaveChangesAsync();

        var alerts = await NewService(context, new DateTimeOffset(2026, 7, 29, 12, 0, 0, TimeSpan.Zero))
            .GetSubscriptionAlertsAsync();

        Assert.Single(alerts);
    }

    [Fact]
    public async Task GetDashboardAlertsAsync_ListsRecentlySkippedBillsWithTheMarkerThatUndoesThem()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = MonthlyHousehold();
        context.RecurringPayments.Add(payment);
        // Due long before it was skipped: what makes a skip recent is when it was made.
        AddSkipped(context, payment, new DateOnly(2026, 7, 28), skippedOn: new DateTime(2026, 9, 20));
        await context.SaveChangesAsync();

        var result = await NewService(context, new DateTimeOffset(2026, 9, 28, 12, 0, 0, TimeSpan.Zero))
            .GetDashboardAlertsAsync(28, [payment], DateOnly.MinValue, default);

        var skipped = JsonSerializer.SerializeToElement(Assert.Single(result.Skipped));
        Assert.Equal("household", skipped.GetProperty("recurringPaymentId").GetString());
        Assert.Equal("2026-07-28", skipped.GetProperty("billingDate").GetString());
        Assert.Equal("skip-household-20260728", skipped.GetProperty("transactionId").GetString());
        Assert.Equal(RecurringOccurrenceStatus.Discarded, skipped.GetProperty("status").GetString());
        // What the bill asks for again once the skip is undone, not the zero its marker carries.
        Assert.Equal(870m, ObfuscationHelper.Deobfuscate(skipped.GetProperty("amount").GetString()!));
        Assert.DoesNotContain(result.Alerts, alert =>
            JsonSerializer.SerializeToElement(alert).GetProperty("billingDate").GetString() == "2026-07-28");
    }

    [Fact]
    public async Task GetDashboardAlertsAsync_ListsASkippedBillWhenNothingElseIsWaiting()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = MonthlyHousehold();
        context.RecurringPayments.Add(payment);
        AddSkipped(context, payment, new DateOnly(2026, 7, 28), skippedOn: new DateTime(2026, 7, 28));
        await context.SaveChangesAsync();

        var result = await NewService(context, new DateTimeOffset(2026, 7, 29, 12, 0, 0, TimeSpan.Zero))
            .GetDashboardAlertsAsync(28, [payment], DateOnly.MinValue, default);

        Assert.Empty(result.Alerts);
        Assert.Single(result.Skipped);
    }

    [Theory]
    [InlineData(27, true)]
    [InlineData(26, false)]
    public async Task GetDashboardAlertsAsync_ForgetsASkipAfterThirtyDays(int skippedOnAugust, bool listed)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var payment = MonthlyHousehold();
        context.RecurringPayments.Add(payment);
        AddSkipped(context, payment, new DateOnly(2026, 7, 28), new DateTime(2026, 8, skippedOnAugust));
        await context.SaveChangesAsync();

        var result = await NewService(context, new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero))
            .GetDashboardAlertsAsync(28, [payment], DateOnly.MinValue, default);

        Assert.Equal(listed ? 1 : 0, result.Skipped.Count);
    }

    private static void AddSkipped(
        Database.AppDbContext context, RecurringPayment payment, DateOnly date, DateTime skippedOn)
    {
        var marker = new Transaction
        {
            Id = $"skip-{payment.Id}-{date:yyyyMMdd}",
            Date = skippedOn,
            Description = payment.Name,
            Amount = 0m,
            Category = payment.Category,
            LedgerCategory = RecurringOccurrenceAmounts.DiscardedLedgerCategory,
            RecurringPaymentId = payment.Id,
            RecurringOccurrenceDate = date
        };
        context.Transactions.Add(marker);
        var occurrence = PaidOccurrence(payment, date, marker);
        occurrence.Status = RecurringOccurrenceStatus.Discarded;
        occurrence.PaidDate = null;
        context.RecurringPaymentOccurrences.Add(occurrence);
    }

    // Settling a bill writes the occurrence row in the same save as the transaction
    // (TransactionPersistenceService does both). Seeding only the transaction models a state the
    // app cannot reach, and the ledger would rightly report the occurrence as still pending.
    private static RecurringPaymentOccurrence PaidOccurrence(
        RecurringPayment payment,
        DateOnly date,
        Transaction settledBy) => new()
    {
        Id = $"occ-{payment.Id}-{date:yyyyMMdd}",
        RecurringPaymentId = payment.Id,
        OccurrenceDate = date,
        Name = payment.Name,
        ScheduledAmount = Math.Abs(payment.Amount),
        Category = payment.Category,
        LedgerCategory = payment.LedgerCategory,
        PaymentMode = payment.PaymentMode,
        Status = RecurringOccurrenceStatus.Paid,
        PaidDate = DateOnly.FromDateTime(settledBy.Date)
    };

    private static RecurringPayment MonthlyHousehold() => new()
    {
        Id = "household",
        Name = "Household",
        Amount = 870m,
        Frequency = "Monthly",
        Category = "HouseHold",
        LedgerCategory = "Stability",
        StartDate = "2026-07-28",
        NextDueDate = "2026-07-28",
        DueDate = 28,
        Active = true
    };

    private static RecurringPayment AnnualInsurance(string startDate = "2028-05-15") => new()
    {
        Id = "insurance",
        Name = "Insurance",
        Amount = 1200m,
        Frequency = "Annually",
        Category = "Insurance",
        LedgerCategory = "Stability",
        StartDate = startDate,
        NextDueDate = startDate,
        DueDate = 15,
        Active = true
    };

    private static RecurringPaymentAlertService NewService(
        Database.AppDbContext context,
        DateTimeOffset utcNow)
    {
        var clock = new FinancialClock(
            TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
            new FixedTimeProvider(utcNow));
        return new RecurringPaymentAlertService(
            context,
            new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance),
            clock);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
