using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinancialAppApi.Tests.Parity;

/// <summary>
/// One cycle worked out by hand, row by row. The dashboard, its trends and the comparison with last
/// cycle all have to come to those figures, and the app holds its own pages to the same file.
/// </summary>
public sealed class CycleFiguresParityTests
{
    private static readonly string[] Buckets = ["Essentials", "Growth", "Stability", "Rewards"];

    public static IEnumerable<object[]> Cases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Parity", "Fixtures", "cycle-figures.cases.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
            yield return [item.Clone()];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryAnswerAboutTheCycleComesToTheSameFigures(JsonElement item)
    {
        var input = item.GetProperty("input");
        var expected = item.GetProperty("expected");
        var plan = input.GetProperty("plan");
        var (month, year) = (input.GetProperty("month").GetString()!, input.GetProperty("year").GetInt32());
        await using var context = TestHelpers.NewInMemoryContext();
        context.FinancialSettings.Add(new FinancialSetting
        {
            CycleDay = input.GetProperty("cycleDay").GetInt32(),
            TargetStabilityFund = input.GetProperty("targetStabilityFund").GetDecimal(),
            EssentialsAlloc = plan.GetProperty("Essentials").GetDecimal(),
            GrowthAlloc = plan.GetProperty("Growth").GetDecimal(),
            StabilityAlloc = plan.GetProperty("Stability").GetDecimal(),
            RewardsAlloc = plan.GetProperty("Rewards").GetDecimal(),
        });
        context.Transactions.AddRange(new[] { "before", "rows" }
            .SelectMany(list => input.GetProperty(list).EnumerateArray())
            .Select(ToTransaction));
        await context.SaveChangesAsync();
        var service = NewService(context, DateOnly.Parse(input.GetProperty("today").GetString()!));

        var dashboard = JsonSerializer.SerializeToElement(await service.GetDashboardDataAsync(month, year, persistSelection: false));
        // What the cycle summary asks for, and what the cycle after it compares itself with.
        var summary = JsonSerializer.SerializeToElement(await service.GetDashboardDataAsync(month, year, persistSelection: false, summaryOnly: true));
        var comparison = JsonSerializer.SerializeToElement(await service.GetCycleComparisonAsync(month, year));

        foreach (var answer in new[] { dashboard, summary, comparison })
        {
            var stats = answer.GetProperty("stats");
            Assert.Equal(Figure(expected, "income"), Amount(stats, "monthlyIncome"));
            Assert.Equal(Figure(expected, "inflow"), Amount(stats, "monthlyInflow"));
            Assert.Equal(Figure(expected, "outflow"), Amount(stats, "monthlyExpenses"));
            Assert.Equal(
                expected.GetProperty("breakdown").EnumerateObject().Select(line => (line.Name, line.Value.GetDecimal())),
                answer.GetProperty("monthlyCategoryBreakdown").EnumerateArray()
                    .Select(line => (line.GetProperty("category").GetString()!, Amount(line, "amount"))));
            foreach (var bucket in Buckets)
            {
                var figures = expected.GetProperty("buckets").GetProperty(bucket);
                Assert.Equal(Figure(figures, "income"), Amount(Category(answer, bucket), "incomeAllocated"));
                Assert.Equal(Figure(figures, "spent"), Amount(Category(answer, bucket), "spent"));
                Assert.Equal(Figure(figures, "netChange"), Amount(Category(answer, bucket), "netChange"));
            }
        }

        foreach (var answer in new[] { dashboard, summary })
        {
            foreach (var bucket in Buckets)
            {
                var figures = expected.GetProperty("buckets").GetProperty(bucket);
                Assert.Equal(Figure(figures, "opening"), Amount(Category(answer, bucket), "budget"));
                Assert.Equal(Figure(figures, "closing"), Amount(Category(answer, bucket), "remaining"));
                Assert.Equal(Figure(figures, "target"), Amount(Category(answer, bucket), "target"));
            }
            var insights = answer.GetProperty("cycleSummaryInsights");
            Assert.Equal(Figure(expected, "bills"), Amount(insights, "committedSpend"));
            Assert.Equal(Figure(expected, "averagePerDay"), Amount(insights, "avgDailySpend"));
            Assert.Equal(Figure(expected, "firstHalf"), Amount(insights, "velocityFirstHalf"));
            Assert.Equal(Figure(expected, "secondHalf"), Amount(insights, "velocitySecondHalf"));
            Assert.Equal(expected.GetProperty("expenseEntries").GetInt32(), insights.GetProperty("transactionCount").GetInt32());
            Assert.Equal(expected.GetProperty("noSpendDays").GetInt32(), insights.GetProperty("noSpendDays").GetInt32());
            Assert.Equal(expected.GetProperty("largestExpense").GetString(), insights.GetProperty("largestExpenseDescription").GetString());
            Assert.Equal(expected.GetProperty("biggestDay").GetString(), insights.GetProperty("biggestDayDate").GetString());
        }

        // The line on Trends ends on the balance the buckets show.
        foreach (var series in new[] { "last3TrendPoints", "last6TrendPoints", "allTimeTrendPoints" })
        {
            var last = dashboard.GetProperty(series).EnumerateArray().Last();
            foreach (var bucket in Buckets)
                Assert.Equal(
                    Figure(expected.GetProperty("buckets").GetProperty(bucket), "closing"),
                    Amount(last.GetProperty("balances"), bucket));
        }
    }

    private static Transaction ToTransaction(JsonElement row)
    {
        var date = DateOnly.Parse(row.GetProperty("date").GetString()!);
        var isBill = row.TryGetProperty("bill", out var bill) && bill.GetBoolean();
        return new Transaction
        {
            Id = row.GetProperty("id").GetString()!,
            Date = TransactionDate.StartOfDate(date),
            Description = row.GetProperty("description").GetString()!,
            Category = row.GetProperty("category").GetString()!,
            LedgerCategory = row.GetProperty("ledgerCategory").GetString()!,
            Amount = row.GetProperty("amount").GetDecimal(),
            RecurringPaymentId = isBill ? row.GetProperty("id").GetString() : null,
            RecurringOccurrenceDate = isBill ? date : null,
        };
    }

    private static JsonElement Category(JsonElement answer, string bucket) =>
        answer.GetProperty("categories").EnumerateArray().Single(category => category.GetProperty("name").GetString() == bucket);

    private static decimal Figure(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    private static decimal Amount(JsonElement element, string property) =>
        ObfuscationHelper.Deobfuscate(element.GetProperty(property).GetString()!);

    private static FinancialService NewService(AppDbContext context, DateOnly today)
    {
        var occurrences = new RecurringOccurrenceService(NullLogger<RecurringOccurrenceService>.Instance);
        var clock = new FinancialClock(
            TestHelpers.NewConfiguration(("Financial:TimeZoneId", "UTC")),
            new FixedTimeProvider(new DateTimeOffset(today, new TimeOnly(4, 0), TimeSpan.Zero)));
        return new FinancialService(
            context,
            new CycleBalanceService(context),
            new RecurringPaymentAlertService(context, occurrences, clock),
            occurrences,
            clock);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
