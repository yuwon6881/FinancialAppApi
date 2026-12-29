using System.Text.Json;
using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Tests.Parity;

public sealed class StabilityTopUpParityTests
{
    public static IEnumerable<object[]> Cases()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FixturePath));
        foreach (var item in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            yield return [item.GetProperty("id").GetString()!, item.Clone()];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void LargestTopUpMatchesCanonicalFixture(string id, JsonElement item)
    {
        var input = item.GetProperty("input");
        var salary = input.GetProperty("salary");
        var share = salary.GetProperty("share").GetDecimal();

        var actual = StabilityReloadLedger.LargestTopUp(
            new ReloadPosition(
                StabilityReloadParityTests.Opening(input.GetProperty("opening")),
                input.GetProperty("openingBalance").GetDecimal(),
                StabilityReloadParityTests.PlanPoints(input),
                StabilityReloadParityTests.Movements(input)),
            new ReloadMovement(
                DateOnly.Parse(salary.GetProperty("date").GetString()!),
                share,
                share,
                Marked: false,
                salary.GetProperty("id").GetString(),
                StabilityReloadParityTests.Utc(salary.GetProperty("postedAt"))),
            input.GetProperty("ceiling").GetDecimal(),
            input.GetProperty("held").GetDecimal());

        Assert.False(string.IsNullOrWhiteSpace(id));
        Assert.Equal(item.GetProperty("expected").GetProperty("largestTopUp").GetDecimal(), actual);
    }

    private static string FixturePath => Path.Combine(
        AppContext.BaseDirectory, "Parity", "Fixtures", "stability-top-up.cases.json");
}
