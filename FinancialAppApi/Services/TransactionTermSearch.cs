using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

internal static partial class TransactionTermSearch
{
    private const string CombiningMarks = "[\u0300-\u036f]";
    private static readonly string[] Months = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames;

    internal static void ConfigureFunctions(ModelBuilder modelBuilder)
    {
        // Schema qualification uses the function call form of PostgreSQL's NORMALIZE syntax.
        modelBuilder.HasDbFunction(typeof(TransactionTermSearch).GetMethod(nameof(NormalizeSql))!)
            .HasName("normalize").HasSchema("pg_catalog");
        modelBuilder.HasDbFunction(typeof(TransactionTermSearch).GetMethod(nameof(ReplaceRegexSql))!)
            .HasName("regexp_replace").IsBuiltIn();
    }

    public static string NormalizeSql(string text, string form) => throw new NotSupportedException();
    public static string ReplaceRegexSql(string text, string pattern, string replacement, string flags) =>
        throw new NotSupportedException();

    internal static IQueryable<Transaction> Apply(
        IQueryable<Transaction> query, bool usePostgres, string search, bool includeAmounts)
    {
        var tokens = Whitespace().Split(Fold(search))
            .Where(token => token.Length > 0)
            .Select(token => GroupedNumber().IsMatch(token) ? token.Replace(",", "") : token)
            .Distinct(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            var months = Enumerable.Range(1, 12)
                .Where(month => Months[month - 1].Contains(token, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var canMatchYear = token.All(char.IsAsciiDigit);
            var canMatchAmount = includeAmounts && token.All(character => char.IsAsciiDigit(character) || character == '.');

            query = usePostgres
                ? query.Where(row =>
                    ReplaceRegexSql(NormalizeSql(row.Description + " " + row.Category + " " + row.LedgerCategory, "NFD"),
                        CombiningMarks, "", "g").ToLower().Contains(token) ||
                    months.Contains(row.Date.Month) ||
                    (canMatchYear && row.Date.Year.ToString().Contains(token)) ||
                    (canMatchAmount && Math.Abs(row.Amount).ToString().Contains(token)))
                : query.Where(row =>
                    Fold(row.Description + " " + row.Category + " " + row.LedgerCategory).Contains(token) ||
                    months.Contains(row.Date.Month) ||
                    (canMatchYear && row.Date.Year.ToString(CultureInfo.InvariantCulture).Contains(token)) ||
                    (canMatchAmount && Math.Abs(row.Amount).ToString("0.00", CultureInfo.InvariantCulture).Contains(token)));
        }
        return query;
    }

    private static string Fold(string value) =>
        Accents().Replace(value.Normalize(NormalizationForm.FormD), "").ToLowerInvariant();

    [GeneratedRegex(CombiningMarks)]
    private static partial Regex Accents();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^[0-9]{1,3}(?:,[0-9]{3})+(?:\.[0-9]+)?$")]
    private static partial Regex GroupedNumber();
}
