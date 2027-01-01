using System.Text.RegularExpressions;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Tests;

public class TransactionTextSearchTests
{
    [Theory]
    [InlineData("cafe jan 2026 1,500.00", true, true)]
    [InlineData("café january", false, true)]
    [InlineData("cafe 1,500", false, false)]
    [InlineData("cafe feb", true, false)]
    [InlineData("rm1,500", true, true)]
    [InlineData("RM 1,500.00", true, true)]
    [InlineData("-$1500", true, true)]
    [InlineData("rm 1,500", false, false)]
    [InlineData("2026-01-08", true, true)]
    [InlineData("2026-01", false, true)]
    [InlineData("8/1/2026", false, true)]
    [InlineData("08/01/26", false, true)]
    [InlineData("8/1", false, true)]
    [InlineData("1/8/2026", true, false)]
    [InlineData("8 jan", false, true)]
    [InlineData("8th january", false, true)]
    [InlineData("9 jan", false, false)]
    // Without a month beside it a number is an amount, never a day.
    [InlineData("8", true, false)]
    public void LedgerTermsMatchAcrossFields(string query, bool includeAmounts, bool matches)
    {
        var rows = new[]
        {
            new Transaction
            {
                Description = "Café",
                Category = "Transfer",
                LedgerCategory = "AccountMove",
                ExcludeFromAutocomplete = true,
                Date = new DateTime(2026, 1, 8),
                Amount = -1500m,
            },
        }.AsQueryable();

        Assert.Equal(matches, TransactionTermSearch.Apply(rows, false, query, includeAmounts).Any());
    }

    [Fact]
    public void LedgerTermsTranslateOnPostgres()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only;Username=none;Password=none")
            .Options;
        using var context = new AppDbContext(options);
        context.SetCurrentUser(TestHelpers.DefaultUserId);
        var rows = context.Transactions.AsNoTracking();

        var sql = TransactionTermSearch.Apply(rows, true, "cafe jan 2026 1,500.00", true).ToQueryString();
        Assert.Contains("normalize", sql);
        Assert.Contains("regexp_replace", sql);
        Assert.Contains("date_part", sql);
        Assert.Contains("abs(", sql);
        foreach (var date in new[] { "2026-01-08", "2026-01", "8/1/26", "8 jan" })
            Assert.Contains("date_part", TransactionTermSearch.Apply(rows, true, date, false).ToQueryString());
        Assert.DoesNotContain("abs(", TransactionTermSearch.Apply(rows, true, "1500", false).ToQueryString());
    }

    // Beside a condition no index covers, even one that could never hold, the word's own index was
    // passed over and every row was read.
    [Theory]
    [InlineData("cafe rio")]
    [InlineData("7-eleven")]
    public void AWordThatIsNoDateOrAmountIsLookedForInTheTextAlone(string search)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only;Username=none;Password=none")
            .Options;
        using var context = new AppDbContext(options);
        context.SetCurrentUser(TestHelpers.DefaultUserId);

        var sql = TransactionTermSearch.Apply(context.Transactions.AsNoTracking(), true, search, true).ToQueryString();

        Assert.Contains("normalize", sql);
        Assert.DoesNotContain(" OR ", sql);
        Assert.DoesNotContain("date_part", sql);
        Assert.DoesNotContain("abs(", sql);
    }

    // The in-memory provider evaluates the whole-word predicate with .NET's regex engine, so only
    // an explicit check keeps the PostgreSQL spelling honest: `\p{L}` is not valid in POSIX ARE
    // and made the deployed all-cycles whole-word search fail with "invalid regular expression".
    [Fact]
    public void WholeWordPattern_UsesPosixClassesForPostgres()
    {
        var pattern = TransactionTextSearch.WholeWordPattern("coffee bean", forPostgres: true);

        Assert.DoesNotContain(@"\p{", pattern, StringComparison.Ordinal);
        Assert.StartsWith("(?<![[:alnum:]])", pattern, StringComparison.Ordinal);
        Assert.EndsWith("(?![[:alnum:]])", pattern, StringComparison.Ordinal);
    }

    [Fact]
    public void WholeWordPattern_MatchesWholeWordsOnlyWithTheDotNetSpelling()
    {
        var pattern = TransactionTextSearch.WholeWordPattern("bean", forPostgres: false);

        Assert.True(Regex.IsMatch("Iced Coffee Bean Latte", pattern, RegexOptions.IgnoreCase));
        Assert.True(Regex.IsMatch("rice/bean-mix", pattern, RegexOptions.IgnoreCase));
        Assert.False(Regex.IsMatch("Coffee Beans", pattern, RegexOptions.IgnoreCase));
    }

    [Fact]
    public void WholeWordPattern_TreatsPunctuationInTheTermAsLiteralText()
    {
        var pattern = TransactionTextSearch.WholeWordPattern("cafe (special)", forPostgres: false);

        Assert.True(Regex.IsMatch("Cafe (special)", pattern, RegexOptions.IgnoreCase));
        Assert.False(Regex.IsMatch("Cafe special", pattern, RegexOptions.IgnoreCase));
    }
}
