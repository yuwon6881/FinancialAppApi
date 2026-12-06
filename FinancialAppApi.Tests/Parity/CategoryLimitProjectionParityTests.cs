using System.Text.Json;
using FinancialAppApi.Services;

namespace FinancialAppApi.Tests.Parity;

public sealed class CategoryLimitProjectionParityTests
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
    public void CategoryLimitProjectionMatchesSharedFixture(string id, JsonElement item)
    {
        _ = id;
        var input = item.GetProperty("input");
        var today = DateOnly.Parse(input.GetProperty("today").GetString()!);
        var rows = input.GetProperty("rows").EnumerateArray().Select(row => new CategorySpendRow(
            DateOnly.Parse(row.GetProperty("date").GetString()!),
            "Food",
            row.GetProperty("amount").GetDecimal(),
            row.GetProperty("recurring").GetBoolean() ? "bill" : null));
        var pending = input.GetProperty("pending").GetDecimal();
        var spend = CategorySpendBuilder.Build(
            rows,
            pending == 0m ? new Dictionary<string, decimal>() : new Dictionary<string, decimal> { ["Food"] = pending },
            today).GetValueOrDefault("Food", CategorySpendBuilder.Empty);

        var outcome = CategoryLimitProjection.Project(
            input.GetProperty("limit").GetDecimal(),
            spend,
            DateOnly.Parse(input.GetProperty("start").GetString()!),
            DateOnly.Parse(input.GetProperty("end").GetString()!),
            today);

        var expected = item.GetProperty("expected");
        Assert.Equal(expected.GetProperty("spent").GetDecimal(), outcome.Spent);
        Assert.Equal(expected.GetProperty("committed").GetDecimal(), outcome.Committed);
        Assert.Equal(expected.GetProperty("projected").GetDecimal(), outcome.Projected);
        Assert.Equal(expected.GetProperty("status").GetString(), outcome.Status);
        Assert.Equal(expected.GetProperty("confidence").GetString(), outcome.Confidence);
    }

    private static string FixturePath => Path.Combine(
        AppContext.BaseDirectory,
        "Parity", "Fixtures", "category-limit-projection.cases.json");
}
