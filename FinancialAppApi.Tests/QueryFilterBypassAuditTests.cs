using System.Text.RegularExpressions;

namespace FinancialAppApi.Tests;

public class QueryFilterBypassAuditTests
{
    private static readonly HashSet<string> AuditedBypassFiles =
    [
        // Snapshot invalidation reaches only the owner of the investment row being saved. Provider
        // cutover writes market mappings with no signed-in user, and those must still invalidate.
        "FinancialAppApi/Database/AppDbContext.InvestmentSnapshots.cs",
        "FinancialAppApi/Database/DbSeeder.cs",
        "FinancialAppApi/Services/Accounts/LedgerAccountService.Reconciliation.cs",
        "FinancialAppApi/Services/Investments/MarketDataCutoverService.cs",
        // Retention runs on a background timer with no authenticated user to filter by, and prunes
        // only derived bookkeeping (market price history, notification receipts) across all
        // tenants. It reads no financial row and writes none.
        "FinancialAppApi/Services/LedgerRetentionService.cs",
        "FinancialAppApi/Services/Push/PushDispatchService.cs",
        "FinancialAppApi/Services/Push/PushDispatchService.CategoryAlerts.cs",
        // Before sign-in, resolve only the owner of an exact, active personal token hash.
        "FinancialAppApi/Filters/AllowPersonalApiTokenAttribute.cs",
        // Periodic background maintenance can remove expired credentials across accounts.
        "FinancialAppApi/Services/ReceiptScanCleanupBackgroundService.cs",
    ];

    [Fact]
    public void EveryIgnoreQueryFiltersCallSiteIsAnExplicitlyAuditedCrossTenantPath()
    {
        var sourceRoot = FindProductionSourceRoot();
        var repositoryRoot = sourceRoot.Parent!;
        var callSites = Directory.EnumerateFiles(sourceRoot.FullName, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                           !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(path => Regex.Matches(File.ReadAllText(path), @"\.IgnoreQueryFilters\s*\(")
                .Select(_ => Normalize(Path.GetRelativePath(repositoryRoot.FullName, path))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.NotEmpty(callSites);
        Assert.True(
            callSites.All(AuditedBypassFiles.Contains),
            $"Unreviewed IgnoreQueryFilters call sites: {string.Join(", ", callSites.Where(path => !AuditedBypassFiles.Contains(path)))}");
    }

    private static DirectoryInfo FindProductionSourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var projectRoot = Path.Combine(directory.FullName, "FinancialAppApi");
            if (File.Exists(Path.Combine(projectRoot, "FinancialAppApi.csproj")))
            {
                return new DirectoryInfo(projectRoot);
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the FinancialAppApi production source root.");
    }

    private static string Normalize(string path) => path.Replace(Path.DirectorySeparatorChar, '/');
}
