using System.Globalization;
using System.Linq.Expressions;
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
        // Amounts are stored as bare magnitudes, so one written the way a receipt or the app shows it
        // ("RM 12.50", "-$9") is reduced to its figure. searchMatch.ts in the app does the same.
        var text = AmountMarker().Replace(Whitespace().Replace(Fold(search), " ").Trim(), "$1");
        var tokens = text.Split(' ')
            .Where(token => token.Length > 0)
            .Select(token => GroupedNumber().IsMatch(token) ? token.Replace(",", "") : token)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var monthIsNamed = tokens.Any(token => token.Length >= 3
            && Months.Any(month => month.StartsWith(token, StringComparison.OrdinalIgnoreCase)));
        foreach (var token in tokens)
            query = query.Where(Matches(token, monthIsNamed, usePostgres, includeAmounts));
        return query;
    }

    /// <summary>
    /// What one word can match. A condition that cannot hold for the word is left out rather than
    /// sent as false: no index covers a date's month or an amount's digits, so beside one of those
    /// PostgreSQL reads every row, however plain the word. Alone, the text is found through
    /// IX_Transactions_TermSearch_trgm, which indexes the same expression as here.
    /// </summary>
    private static Expression<Func<Transaction, bool>> Matches(
        string token, bool monthIsNamed, bool usePostgres, bool includeAmounts)
    {
        Expression<Func<Transaction, bool>> matches = usePostgres
            ? row => ReplaceRegexSql(
                NormalizeSql(row.Description + " " + row.Category + " " + row.LedgerCategory, "NFD"),
                CombiningMarks, "", "g").ToLower().Contains(token)
            : row => Fold(row.Description + " " + row.Category + " " + row.LedgerCategory).Contains(token);

        var months = Enumerable.Range(1, 12)
            .Where(month => Months[month - 1].Contains(token, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (months.Length > 0)
            matches = QueryPredicate.Or(matches, row => months.Contains(row.Date.Month));

        var (day, monthOfYear, year, yearOfCentury) = DateParts(token, monthIsNamed);
        if (day.HasValue || monthOfYear.HasValue)
        {
            matches = QueryPredicate.Or(matches, row =>
                (day == null || row.Date.Day == day) && (monthOfYear == null || row.Date.Month == monthOfYear)
                && (year == null || row.Date.Year == year) && (yearOfCentury == null || row.Date.Year % 100 == yearOfCentury));
        }

        if (token.All(char.IsAsciiDigit))
        {
            matches = QueryPredicate.Or(matches, usePostgres
                ? row => row.Date.Year.ToString().Contains(token)
                : row => row.Date.Year.ToString(CultureInfo.InvariantCulture).Contains(token));
        }

        if (includeAmounts && token.All(character => char.IsAsciiDigit(character) || character == '.'))
        {
            matches = QueryPredicate.Or(matches, usePostgres
                ? row => Math.Abs(row.Amount).ToString().Contains(token)
                : row => Math.Abs(row.Amount).ToString("0.00", CultureInfo.InvariantCulture).Contains(token));
        }
        return matches;
    }

    /// <summary>
    /// The date a word names: "2026-12-25", "2026-12", or day first as dates are written here,
    /// "25/12" and "25/12/2026". A bare day counts only beside a month's name ("25 dec"); alone it
    /// is an amount. All null when the word is not a date.
    /// </summary>
    private static (int? Day, int? Month, int? Year, int? YearOfCentury) DateParts(string token, bool monthIsNamed)
    {
        static int? Number(Group group) =>
            group.Success ? int.Parse(group.Value, CultureInfo.InvariantCulture) : null;

        var iso = IsoDate().Match(token);
        if (iso.Success) return (Number(iso.Groups[3]), Number(iso.Groups[2]), Number(iso.Groups[1]), null);
        var written = WrittenDate().Match(token);
        if (written.Success)
        {
            var isShort = written.Groups[3].Length == 2;
            var year = Number(written.Groups[3]);
            return (Number(written.Groups[1]), Number(written.Groups[2]), isShort ? null : year, isShort ? year : null);
        }
        var dayOnly = monthIsNamed ? DayOfMonth().Match(token) : Match.Empty;
        return (dayOnly.Success ? Number(dayOnly.Groups[1]) : null, null, null, null);
    }

    private static string Fold(string value) =>
        Accents().Replace(value.Normalize(NormalizationForm.FormD), "").ToLowerInvariant();

    [GeneratedRegex(CombiningMarks)]
    private static partial Regex Accents();

    [GeneratedRegex(@"(^|\s)[+-]?(?:rm|myr|us\$|usd|s\$|sgd|eur|gbp|cny|[$€£¥])?\s?[+-]?(?=[0-9])")]
    private static partial Regex AmountMarker();

    [GeneratedRegex(@"^([0-9]{4})-([0-9]{2})(?:-([0-9]{2}))?$")]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"^([0-9]{1,2})[/-]([0-9]{1,2})(?:[/-]([0-9]{4}|[0-9]{2}))?$")]
    private static partial Regex WrittenDate();

    [GeneratedRegex(@"^([0-9]{1,2})(?:st|nd|rd|th)?$")]
    private static partial Regex DayOfMonth();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^[0-9]{1,3}(?:,[0-9]{3})+(?:\.[0-9]+)?$")]
    private static partial Regex GroupedNumber();
}
