using System.Text.Json;
using FinancialAppApi.Services.Stability;

namespace FinancialAppApi.Tests.Parity;

public sealed class StabilityReloadParityTests
{
    public static IEnumerable<object[]> Cases()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FixturePath));
        foreach (var item in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            yield return [item.Clone()];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void StabilityReloadMatchesCanonicalFixture(JsonElement item)
    {
        var id = item.GetProperty("id").GetString()!;
        var why = item.GetProperty("why").GetString()!;
        var input = item.GetProperty("input");

        var openingBalance = input.GetProperty("openingBalance").GetDecimal();
        var result = StabilityReloadLedger.Replay(
            Opening(input.GetProperty("opening")), openingBalance, PlanPoints(input), Movements(input));

        var expected = item.GetProperty("expected");
        Assert.Equal(expected.GetProperty("outstanding").GetDecimal(), result.Outstanding);
        Assert.Equal(expected.GetProperty("markedThisRun").GetDecimal(), result.MarkedThisRun);
        Assert.Equal(expected.GetProperty("repaidThisRun").GetDecimal(), result.RepaidThisRun);
        Assert.Equal(expected.GetProperty("openMarkedTotal").GetDecimal(), result.OpenMarkedTotal);
        Assert.Equal(expected.GetProperty("openRepaidTotal").GetDecimal(), result.OpenRepaidTotal);
        // The reported totals must always account for exactly what is owed.
        Assert.Equal(result.Outstanding, result.OpenMarkedTotal - result.OpenRepaidTotal);
        // Only cases that reach the target with money owed name what attainment dropped.
        Assert.Equal(
            expected.TryGetProperty("clearedAtTarget", out var cleared) ? cleared.GetDecimal() : 0m,
            result.ClearedAtTarget);

        Assert.Equal(
            expected.TryGetProperty("corrections", out var corrections) ? corrections.GetDecimal() : 0m,
            result.Corrections);

        var expOldest = expected.GetProperty("oldestOutstandingDate").ValueKind == JsonValueKind.Null
            ? (DateOnly?)null
            : DateOnly.Parse(expected.GetProperty("oldestOutstandingDate").GetString()!);
        Assert.Equal(expOldest, result.OldestOutstandingDate);

        var expectedObligations = expected.GetProperty("obligations").EnumerateArray().ToList();
        Assert.Equal(
            expectedObligations.Select(o => o.GetProperty("transactionId").GetString()),
            result.Obligations!.Select(o => o.TransactionId));
        foreach (var (expectedObligation, actual) in expectedObligations.Zip(result.Obligations!))
        {
            Assert.Equal(expectedObligation.GetProperty("originalAmount").GetDecimal(), actual.OriginalAmount);
            Assert.Equal(expectedObligation.GetProperty("remainingAmount").GetDecimal(), actual.RemainingAmount);
            if (expectedObligation.TryGetProperty("date", out var expectedDate)
                && expectedDate.ValueKind != JsonValueKind.Null)
            {
                Assert.Equal(DateOnly.Parse(expectedDate.GetString()!), actual.Date);
            }
        }

        Assert.False(string.IsNullOrWhiteSpace(id));
        Assert.False(string.IsNullOrWhiteSpace(why));
    }

    internal static ReloadState Opening(JsonElement json) => new(
        Outstanding: json.GetProperty("outstanding").GetDecimal(),
        OldestOutstandingDate: json.GetProperty("oldestOutstandingDate").ValueKind == JsonValueKind.Null
            ? null
            : DateOnly.Parse(json.GetProperty("oldestOutstandingDate").GetString()!),
        MarkedThisRun: 0m,
        RepaidThisRun: 0m,
        Obligations: json.GetProperty("obligations").EnumerateArray().Select(o => new ReloadObligation(
            o.GetProperty("transactionId").GetString()!,
            o.GetProperty("originalAmount").GetDecimal(),
            o.GetProperty("remainingAmount").GetDecimal(),
            o.TryGetProperty("date", out var date) && date.ValueKind != JsonValueKind.Null
                ? DateOnly.Parse(date.GetString()!)
                : null,
            o.TryGetProperty("repaymentCycles", out var cycles) ? cycles.GetInt32() : null)).ToList(),
        Corrections: json.TryGetProperty("corrections", out var corrections) ? corrections.GetDecimal() : 0m);

    internal static List<ReloadMovement> Movements(JsonElement input) =>
        input.GetProperty("movements").EnumerateArray().Select(m => new ReloadMovement(
            DateOnly.Parse(m.GetProperty("date").GetString()!),
            m.GetProperty("change").GetDecimal(),
            m.GetProperty("repayment").GetDecimal(),
            m.GetProperty("marked").GetBoolean(),
            m.TryGetProperty("id", out var id) ? id.GetString() : null,
            m.TryGetProperty("postedAt", out var posted) && posted.ValueKind != JsonValueKind.Null ? Utc(posted) : null,
            TopUp: m.TryGetProperty("topUp", out var topUp) ? topUp.GetDecimal() : 0m,
            Correction: m.TryGetProperty("correction", out var correction) && correction.GetBoolean())).ToList();

    // A case may carry an effective-dated plan timeline instead of one flat target.
    internal static List<ReloadPlanPoint> PlanPoints(JsonElement input) =>
        input.TryGetProperty("planPoints", out var points)
            ? points.EnumerateArray().Select(point => new ReloadPlanPoint(
                Utc(point.GetProperty("effectiveAt")), point.GetProperty("target").GetDecimal())).ToList()
            : [new ReloadPlanPoint(DateTime.MinValue, input.GetProperty("target").GetDecimal())];

    internal static DateTime Utc(JsonElement value) => DateTime.Parse(
        value.GetString()!,
        null,
        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    private static string FixturePath => Path.Combine(
        AppContext.BaseDirectory, "Parity", "Fixtures", "stability-reload.cases.json");
}
