using System.Globalization;
using System.Text.Json;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Tests.Parity;

/// <summary>
/// A cycle's planned bucket targets. The app works them out again while a salary waits to be sent,
/// and reads the same file, so the plan it shows is the one that comes back after the sync.
/// </summary>
public sealed class PlanTargetsParityTests
{
    public static IEnumerable<object[]> Cases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Parity", "Fixtures", "plan-targets.cases.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
            yield return [item.Clone()];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void PlannedTargetsMatchCanonicalFixture(JsonElement item)
    {
        var input = item.GetProperty("input");
        var plan = input.GetProperty("setting");
        var setting = new FinancialSetting
        {
            EssentialsAlloc = plan.GetProperty("essentialsAlloc").GetDecimal(),
            GrowthAlloc = plan.GetProperty("growthAlloc").GetDecimal(),
            StabilityAlloc = plan.GetProperty("stabilityAlloc").GetDecimal(),
            RewardsAlloc = plan.GetProperty("rewardsAlloc").GetDecimal(),
        };
        var history = input.GetProperty("history").EnumerateArray()
            .Select(revision => new StabilityPlanSnapshot(
                Time(revision, "effectiveAt"),
                TargetStabilityFund: 0m,
                revision.GetProperty("stabilityAlloc").GetDecimal(),
                Share(revision, "essentialsAlloc"),
                Share(revision, "growthAlloc"),
                Share(revision, "rewardsAlloc")))
            .ToList();
        var income = input.GetProperty("rows").EnumerateArray()
            .Select(row => new Transaction
            {
                Amount = row.GetProperty("amount").GetDecimal(),
                Category = row.GetProperty("category").GetString()!,
                LedgerCategory = row.GetProperty("ledgerCategory").GetString()!,
                PostedAt = Time(row, "postedAt"),
            })
            .Where(TransactionReportSemantics.IsReportableIncome);

        var (targets, shares) = StabilityPlanRevisionService.PlannedTargets(
            setting, history, income, Time(input, "closingAt"));

        AssertSpec(item.GetProperty("expected").GetProperty("targets"), targets);
        AssertSpec(item.GetProperty("expected").GetProperty("shares"), shares);
    }

    private static void AssertSpec(JsonElement expected, IncomeSplitSpec actual)
    {
        Assert.Equal(expected.GetProperty("Essentials").GetDecimal(), Math.Round(actual.Essentials, 6));
        Assert.Equal(expected.GetProperty("Growth").GetDecimal(), Math.Round(actual.Growth, 6));
        Assert.Equal(expected.GetProperty("Stability").GetDecimal(), Math.Round(actual.Stability, 6));
        Assert.Equal(expected.GetProperty("Rewards").GetDecimal(), Math.Round(actual.Rewards, 6));
    }

    private static decimal? Share(JsonElement element, string property) =>
        element.GetProperty(property) is { ValueKind: JsonValueKind.Number } value ? value.GetDecimal() : null;

    private static DateTime Time(JsonElement element, string property) =>
        DateTime.Parse(
            element.GetProperty(property).GetString()!,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}
