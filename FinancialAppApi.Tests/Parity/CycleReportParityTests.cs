using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.AI;

namespace FinancialAppApi.Tests.Parity;

/// <summary>
/// One set of cases for every place that describes a cycle: the report calculator, Ask AI, and the
/// app's own copy, which reads the same file.
/// </summary>
public sealed class CycleReportParityTests
{
    public static IEnumerable<object[]> Cases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Parity", "Fixtures", "cycle-report.cases.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
            yield return [item.Clone()];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void CycleReportMatchesCanonicalFixture(JsonElement item)
    {
        var input = item.GetProperty("input");
        var expenses = input.GetProperty("expenses").EnumerateArray().Select((expense, index) => new Transaction
        {
            Id = index.ToString(),
            Date = TransactionDate.StartOfDate(Day(expense, "date")),
            Amount = -expense.GetProperty("amount").GetDecimal(),
            Category = "Food",
            LedgerCategory = "Essentials",
            Description = $"Expense {expense.GetProperty("date").GetString()}"
        });

        var result = ReportMetricsCalculator.BuildSummaryInsights(
            expenses,
            TransactionDate.StartOfDate(Day(input, "start")),
            TransactionDate.ExclusiveEndOfDate(Day(input, "end")),
            Day(input, "today"));

        var expected = item.GetProperty("expected");
        Assert.Equal(Amount(expected, "averageDailySpend"), result.AverageDailySpend);
        Assert.Equal(expected.GetProperty("noSpendDays").GetInt32(), result.NoSpendDays);
        Assert.Equal(expected.GetProperty("expenseEntryCount").GetInt32(), result.ExpenseEntryCount);
        Assert.Equal(Amount(expected, "spendFirstHalf"), result.VelocityFirstHalf);
        Assert.Equal(Amount(expected, "spendSecondHalf"), result.VelocitySecondHalf);
        Assert.Equal(expected.GetProperty("largestExpense").GetString(), result.LargestExpenseDescription);
        Assert.Equal(expected.GetProperty("biggestDay").GetString(), result.BiggestDayDate);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AskAiDescribesTheSameCycle(JsonElement item)
    {
        var input = item.GetProperty("input");
        var start = Day(input, "start");
        var rows = input.GetProperty("expenses").EnumerateArray().Select((expense, index) => new AiTransactionRecord(
            index.ToString(),
            Day(expense, "date"),
            TransactionDate.StartOfDate(Day(expense, "date")),
            $"Expense {expense.GetProperty("date").GetString()}",
            "Food",
            "Essentials",
            -expense.GetProperty("amount").GetDecimal(),
            null,
            null,
            null)).ToList();

        var insights = AiCycleSummaryCalculator.Build(
            new AiCycle(start.Year, start.Month),
            start.Day,
            Day(input, "today"),
            rows,
            includeInsights: true).Insights!;

        var expected = item.GetProperty("expected");
        Assert.Equal(Day(input, "end").DayNumber - start.DayNumber + 1, insights.CycleLengthDays);
        Assert.Equal(Amount(expected, "averageDailySpend"), insights.AverageDailySpend);
        Assert.Equal(expected.GetProperty("noSpendDays").GetInt32(), insights.NoSpendDaysObserved);
        Assert.Equal(Amount(expected, "spendFirstHalf") ?? 0m, insights.SpendFirstHalf);
        Assert.Equal(Amount(expected, "spendSecondHalf") ?? 0m, insights.SpendSecondHalf);
        Assert.Equal(expected.GetProperty("largestExpense").GetString(), insights.LargestExpense?.Description);
        Assert.Equal(expected.GetProperty("biggestDay").GetString(), insights.BiggestSpendingDay?.Date);
    }

    private static DateOnly Day(JsonElement element, string property) =>
        DateOnly.Parse(element.GetProperty(property).GetString()!);

    private static decimal? Amount(JsonElement element, string property) =>
        element.GetProperty(property) is { ValueKind: JsonValueKind.Number } value ? value.GetDecimal() : null;
}
