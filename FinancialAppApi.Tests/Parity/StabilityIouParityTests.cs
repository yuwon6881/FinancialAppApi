using System.Text.Json;
using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Tests.Parity;

public sealed class StabilityIouParityTests
{
    public static IEnumerable<object[]> Cases()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FixturePath));
        Assert.Equal("stability-iou", document.RootElement.GetProperty("domain").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("version").GetInt32());
        foreach (var item in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            yield return [item.Clone()];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void IouPlanMatchesCanonicalFixture(JsonElement item)
    {
        var input = item.GetProperty("input");
        var entries = input.GetProperty("entries").EnumerateArray().Select(entry => new StabilityIouEntry(
                entry.GetProperty("id").GetString()!,
                entry.GetProperty("originCycleKey").GetString()!,
                entry.GetProperty("originalAmount").GetDecimal(),
                entry.GetProperty("remainingAtStart").GetDecimal(),
                entry.GetProperty("remaining").GetDecimal(),
                entry.GetProperty("repaymentCycles").ValueKind == JsonValueKind.Null
                    ? null
                    : entry.GetProperty("repaymentCycles").GetInt32()))
            .ToList();

        var plan = StabilityIouPlanner.Compute(
            input.GetProperty("currentCycleKey").GetString()!,
            input.GetProperty("putBackThisCycle").GetDecimal(),
            entries,
            input.TryGetProperty("roomToTarget", out var room) && room.ValueKind != JsonValueKind.Null
                ? room.GetDecimal()
                : null);
        var expected = item.GetProperty("expected");

        Assert.Equal(expected.GetProperty("owed").GetDecimal(), plan.Owed);
        Assert.Equal(expected.GetProperty("paymentThisCycle").GetDecimal(), plan.PaymentThisCycle);
        Assert.Equal(expected.GetProperty("dueThisCycle").GetDecimal(), plan.DueThisCycle);
        Assert.Equal(expected.GetProperty("isDeferred").GetBoolean(), plan.IsDeferred);
        Assert.Equal(expected.GetProperty("status").GetString(), plan.Status);
        Assert.Equal(expected.GetProperty("paymentNextCycle").GetDecimal(), plan.PaymentNextCycle);
        Assert.Equal(expected.GetProperty("estimatedCyclesLeft").GetInt32(), plan.EstimatedCyclesLeft);
        var clear = expected.GetProperty("estimatedClearCycleKey");
        Assert.Equal(clear.ValueKind == JsonValueKind.Null ? null : clear.GetString(), plan.EstimatedClearCycleKey);

        foreach (var share in expected.GetProperty("shares").EnumerateObject())
        {
            Assert.Equal(share.Value.GetDecimal(), plan.Entries.Single(entry => entry.Id == share.Name).Share);
        }
        Assert.Equal(expected.GetProperty("shares").EnumerateObject().Count(), plan.Entries.Count);

        var schedule = expected.GetProperty("schedule").EnumerateArray().ToList();
        Assert.Equal(schedule.Count, plan.Schedule.Count);
        foreach (var (expectedCycle, actualCycle) in schedule.Zip(plan.Schedule))
        {
            Assert.Equal(expectedCycle.GetProperty("cycleKey").GetString(), actualCycle.CycleKey);
            Assert.Equal(expectedCycle.GetProperty("payment").GetDecimal(), actualCycle.Payment);
            Assert.Equal(expectedCycle.GetProperty("owedAfter").GetDecimal(), actualCycle.OwedAfter);
        }

        Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("why").GetString()));
    }

    private static string FixturePath => Path.Combine(
        AppContext.BaseDirectory, "Parity", "Fixtures", "stability-iou.cases.json");
}
