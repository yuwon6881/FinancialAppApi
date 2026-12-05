namespace FinancialAppApi.Services.AI;

// The Ask AI tools a personal API token may run. Explicit on purpose: a new tool is not exposed
// until someone adds it here, and PersonalApiToolAllowlistTests fails until every registered tool
// is either allowed or excluded with a reason. Tools are read-only; writes stay ordinary routes.
public static class PersonalApiToolAllowlist
{
    public const int Version = 1;

    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
    {
        "analyze_transactions",
        "compare_cycles",
        "forecast_cash_flow",
        "forecast_ledger_balance",
        "get_accounts",
        "get_budget_plan",
        "get_category_limits",
        "get_cycle_summary",
        "get_goals_and_rewards",
        "get_investments",
        "get_loans",
        "get_purchase_pattern",
        "get_recurring",
        "get_spending_breakdown",
        "search_transactions"
    };

    // Tool name -> why a token cannot run it. Empty today: every current tool only reads the
    // signed-in owner's own records.
    public static readonly IReadOnlyDictionary<string, string> Excluded =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
