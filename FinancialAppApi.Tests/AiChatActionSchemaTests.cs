using System.Text.Json;
using FinancialAppApi.Services;

namespace FinancialAppApi.Tests;

// The chat model can only emit payload fields the structured-output schema declares. A field that
// the dispatcher reads but the schema omits fails silently -- the model has no way to express it,
// so the action arrives with the field missing and the app appears to ignore the request. These
// tests pin the fields the AI UI actions actually depend on.
public class AiChatActionSchemaTests
{
    private static JsonElement ChatSchemaRoot(bool ledgerFilters = true, bool reminders = true)
    {
        var json = JsonSerializer.Serialize(AiResponseSchemas.Chat(["Food", "Transport"], ledgerFilters, reminders));
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static JsonElement ActionPayloadProperties(JsonElement root) =>
        root.GetProperty("properties").GetProperty("actions")
            .GetProperty("items").GetProperty("properties").GetProperty("payload")
            .GetProperty("properties");

    [Theory]
    // Ledger advanced-filter fields.
    [InlineData("minAmount")]
    [InlineData("maxAmount")]
    [InlineData("recurringOnly")]
    [InlineData("wishlistOnly")]
    [InlineData("startDate")]
    [InlineData("endDate")]
    // Per-subscription payment-reminder fields.
    [InlineData("enabled")]
    [InlineData("reminderMode")]
    [InlineData("leadDays")]
    [InlineData("accountId")]
    [InlineData("counterAccountId")]
    public void ActionPayload_DeclaresEveryDispatchableField(string field)
    {
        Assert.True(ActionPayloadProperties(ChatSchemaRoot()).TryGetProperty(field, out _));
    }

    // The payload union sits at the lite chat model's structured-output ceiling, so a turn that
    // needs neither group must get the schema exactly as it was before those groups existed --
    // otherwise a plain ledger-add falls back to this schema and the provider answers 400.
    [Theory]
    [InlineData("minAmount")]
    [InlineData("maxAmount")]
    [InlineData("recurringOnly")]
    [InlineData("wishlistOnly")]
    [InlineData("enabled")]
    [InlineData("reminderMode")]
    [InlineData("leadDays")]
    public void ActionPayload_OmitsOptionalGroupsWhenTheTurnDoesNotNeedThem(string field)
    {
        var properties = ActionPayloadProperties(ChatSchemaRoot(ledgerFilters: false, reminders: false));
        Assert.False(properties.TryGetProperty(field, out _));
    }

    [Fact]
    public void ChatSchema_OnlyOffersTheReminderActionWhenItsFieldsArePresent()
    {
        var declared = ChatSchemaRoot(ledgerFilters: false, reminders: false)
            .GetProperty("properties").GetProperty("actions")
            .GetProperty("items").GetProperty("properties").GetProperty("type")
            .GetProperty("enum")
            .EnumerateArray()
            .Select(value => value.GetString()!)
            .ToList();

        Assert.DoesNotContain("updateRecurringReminder", declared);
    }

    [Fact]
    public void ChatSchema_OffersEveryAllowedActionType()
    {
        var declared = ChatSchemaRoot()
            .GetProperty("properties").GetProperty("actions")
            .GetProperty("items").GetProperty("properties").GetProperty("type")
            .GetProperty("enum")
            .EnumerateArray()
            .Select(value => value.GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("updateRecurringReminder", declared);
        Assert.Contains("toggleRecurring", declared);
    }

    [Fact]
    public void ReminderMode_IsConstrainedToTheModesTheCardOffers()
    {
        var modes = ActionPayloadProperties(ChatSchemaRoot())
            .GetProperty("reminderMode").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()).ToList();

        Assert.Equal(["Once", "Daily"], modes);
    }

    [Fact]
    public void ChatSchema_AllowsAllFourFundingBucketsAndPlanNavigation()
    {
        var root = ChatSchemaRoot();
        var declared = root
            .GetProperty("properties").GetProperty("actions")
            .GetProperty("items").GetProperty("properties").GetProperty("type")
            .GetProperty("enum")
            .EnumerateArray()
            .Select(value => value.GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("openEmergencyFund", declared);

        var props = ActionPayloadProperties(root);
        // Stability and Growth can't hold commitments, so Ask AI can't draft one there.
        var expectedBuckets = new[] { "Essentials", "Rewards" };

        var topLevelBuckets = props.GetProperty("fundingBucket").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Equal(expectedBuckets, topLevelBuckets);

        var changeBuckets = props.GetProperty("changes").GetProperty("properties")
            .GetProperty("fundingBucket").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Equal(expectedBuckets, changeBuckets);

        var sections = props.GetProperty("section").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()).ToList();
        Assert.Equal(["commitments", "rewards"], sections);
    }

    [Fact]
    public void IsActionSafe_ValidatesOpenEmergencyFundAndOpenWishlistSection()
    {
        var context = new AiAssistantService.AiContext(
            SensitiveMode: false,
            Categories: ["Food"],
            LedgerCategories: ["Essentials", "Growth", "Stability", "Rewards", "Income"],
            RecentTransactions: [],
            RecurringPayments: [],
            WishlistItems: [],
            SavingsGoalIds: new HashSet<string>(),
            LedgerAccountContext: null);

        Assert.True(AiAssistantService.IsActionSafe("openEmergencyFund", [], context));
        Assert.False(AiAssistantService.IsActionSafe("openEmergencyFund", new() { ["extra"] = "x" }, context));

        Assert.True(AiAssistantService.IsActionSafe("openWishlist", new() { ["section"] = "rewards" }, context));
        Assert.True(AiAssistantService.IsActionSafe("openWishlist", new() { ["section"] = "commitments" }, context));
        Assert.False(AiAssistantService.IsActionSafe("openWishlist", new() { ["section"] = "other" }, context));
        Assert.True(AiAssistantService.IsActionSafe("openWishlist", new() { ["savingsGoalId"] = 7 }, context));
    }
}
