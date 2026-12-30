using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FinancialAppApi.Database;

namespace FinancialAppApi.Tests.Integration;

/// <summary>
/// An edit carries the record as the device had it. These check, on the real JSON, that the copy
/// decides what another device's change keeps, and that a poor copy never refuses the edit itself.
/// </summary>
public class StaleEditIntegrationTests(FinancialApiFactory factory)
    : IntegrationTestBase(factory), IClassFixture<FinancialApiFactory>
{
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static object Entry(string description, decimal amount, string category = "Food", object? seen = null) => new
    {
        id = "tx-1",
        date = "2026-06-15",
        description,
        category,
        ledgerCategory = "Essentials",
        accountId = AccountIdFor("Essentials"),
        amount = ObfuscationHelper.Obfuscate(amount),
        seen,
    };

    [Fact]
    public async Task ALedgerEditFromAPhoneThatWasOffline_KeepsTheAmountCorrectedMeanwhile()
    {
        var client = await CreateSignedInClientAsync();
        await ReadAsync(await client.PostAsJsonAsync("/api/transactions", Entry("Lunch", -12m)), HttpStatusCode.Created);
        await ReadAsync(await client.PutAsJsonAsync("/api/transactions/tx-1", Entry("Lunch", -21m)), HttpStatusCode.NoContent);

        await ReadAsync(await client.PutAsJsonAsync("/api/transactions/tx-1",
            Entry("Lunch with Mei", -12m, seen: Entry("Lunch", -12m))), HttpStatusCode.NoContent);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/transactions?all=true");
        var entry = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal("Lunch with Mei", entry.GetProperty("description").GetString());
        Assert.Equal(-21m, ObfuscationHelper.Deobfuscate(entry.GetProperty("amount").GetString()!));
    }

    [Fact]
    public async Task ACopyWithBlanks_DoesNotRefuseTheEdit()
    {
        var client = await CreateSignedInClientAsync();
        var created = await ReadAsync(await client.PostAsJsonAsync("/api/wishlist", new
        {
            name = "Camera",
            price = ObfuscationHelper.Obfuscate(900m),
            priority = "Medium",
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt32();

        await ReadAsync(await client.PutAsJsonAsync($"/api/wishlist/{id}", new
        {
            id,
            name = "Camera and lens",
            price = ObfuscationHelper.Obfuscate(1_200m),
            priority = "High",
            seen = new { id, name = (string?)null, priority = (string?)null },
        }), HttpStatusCode.OK);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/wishlist");
        var reward = Assert.Single(list.EnumerateArray());
        Assert.Equal("Camera and lens", reward.GetProperty("name").GetString());
        Assert.Equal("High", reward.GetProperty("priority").GetString());
    }
}
