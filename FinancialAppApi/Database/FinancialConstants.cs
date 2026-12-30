namespace FinancialAppApi.Database;

public static class FinancialConstants
{
    public static readonly string[] MonthAbbreviations = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

    public static readonly string[] BudgetCategories = { "Essentials", "Growth", "Stability", "Rewards" };

    /// <summary>
    /// Cycle start day assumed when no <see cref="Models.FinancialSetting"/> row exists yet. Must
    /// match <c>FinancialSetting.CycleDay</c>'s own default: services that disagree here derive
    /// different cycle boundaries, and for recurring payments that means a settled occurrence date
    /// no other service recognises.
    /// </summary>
    public const int DefaultCycleDay = 28;

    /// <summary>
    /// The put-back term, in cycles, of a marked withdrawal that has none of its own: the form's
    /// default, and the term of withdrawals saved before terms could be chosen. Three rather than
    /// one because a large withdrawal repaid in full next cycle can exceed what the other buckets
    /// have spare. The cycles are those *after* the one the money left in — see
    /// <c>StabilityIouPlanner</c>.
    /// </summary>
    public const int DefaultStabilityRepaymentCycles = 3;
    public const int MaxStabilityRepaymentCycles = 24;
    /// <summary>The length of the name columns: a longer name is refused by the database itself.</summary>
    public const int MaxNameLength = 200;
    // PostgreSQL money columns are numeric(12,2), whose largest magnitude is 9,999,999,999.99.
    public const decimal MaxMoneyAmount = 9_999_999_999.99m;
    public const string MaxMoneyAmountLabel = "9,999,999,999.99";
    // PostgreSQL investment columns are numeric(28,10); cap inputs below 10^14 to avoid multiplication or column overflow.
    public const decimal MaxInvestmentAmount = 99_999_999_999_999.99m;
}
