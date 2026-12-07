using Microsoft.EntityFrameworkCore;
using FinancialAppApi.Models;

namespace FinancialAppApi.Database;

public partial class AppDbContext
{
    /// <summary>Investment accounts, instruments, activity, plans and market data.</summary>
    private void ConfigureInvestmentModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InvestmentAccount>(entity =>
        {
            entity.HasIndex(e => new { e.UserId, e.Name }).IsUnique();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<InvestmentInstrument>(entity =>
        {
            entity.HasIndex(e => new { e.UserId, e.Symbol, e.ProviderMic }).IsUnique();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
            entity.ToTable(t => t.HasCheckConstraint(
                "ck_investmentinstruments_allocationsleeve",
                "\"AllocationSleeve\" IS NULL OR (length(\"AllocationSleeve\") BETWEEN 1 AND 32 AND ltrim(\"AllocationSleeve\", '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz') = '')"));
        });

        modelBuilder.Entity<InvestmentInstrumentMarketMapping>(entity =>
        {
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
            entity.HasOne(e => e.InvestmentInstrument)
                .WithMany(e => e.MarketMappings)
                .HasForeignKey(e => e.InvestmentInstrumentId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.UserId, e.InvestmentInstrumentId, e.ProviderId }).IsUnique();
            entity.HasIndex(e => new { e.ProviderId, e.ExternalInstrumentId });
        });

        modelBuilder.Entity<InvestmentPlan>(entity =>
        {
            entity.Property(e => e.GroupsJson).HasColumnType("jsonb");
            entity.Property(e => e.WatchDrift).HasColumnType("numeric(5,2)");
            entity.Property(e => e.AlertDrift).HasColumnType("numeric(5,2)");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => e.UserId).IsUnique();
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("ck_investmentplans_groups_array",
                    Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite"
                        ? "json_type(\"GroupsJson\") = 'array'"
                        : "jsonb_typeof(\"GroupsJson\") = 'array'");
                t.HasCheckConstraint("ck_investmentplans_drift_bands",
                    "\"WatchDrift\" > 0 AND \"AlertDrift\" > \"WatchDrift\" AND \"AlertDrift\" <= 100");
            });
        });

        modelBuilder.Entity<InvestmentTransaction>(entity =>
        {
            entity.Property(e => e.TradeDate).HasColumnType("date");
            entity.Property(e => e.Units).HasColumnType("numeric(28,10)");
            entity.Property(e => e.UnitPrice).HasColumnType("numeric(28,10)");
            entity.Property(e => e.CashAmount).HasColumnType("numeric(28,10)");
            entity.Property(e => e.Fees).HasColumnType("numeric(28,10)");
            entity.Property(e => e.Taxes).HasColumnType("numeric(28,10)");
            entity.Property(e => e.SplitFrom).HasColumnType("numeric(28,10)");
            entity.Property(e => e.SplitTo).HasColumnType("numeric(28,10)");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => new { e.UserId, e.AccountId, e.InstrumentId, e.TradeDate });
            // A split carries exactly its ratio; nothing else may.
            entity.ToTable(table => table.HasCheckConstraint(
                "ck_investmenttransactions_split_ratio",
                "(\"Type\" = 'Split' AND \"SplitFrom\" > 0 AND \"SplitTo\" > 0) OR " +
                "(\"Type\" <> 'Split' AND \"SplitFrom\" IS NULL AND \"SplitTo\" IS NULL)"));
            entity.HasOne(e => e.Account).WithMany().HasForeignKey(e => e.AccountId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Instrument).WithMany().HasForeignKey(e => e.InstrumentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InvestmentCashFlow>(entity =>
        {
            entity.Property(e => e.Date).HasColumnType("date");
            entity.Property(e => e.Amount).HasColumnType("numeric(28,10)");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => new { e.UserId, e.AccountId, e.Date });
            entity.HasOne(e => e.Account).WithMany().HasForeignKey(e => e.AccountId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MarketPriceBar>(entity =>
        {
            entity.Property(e => e.MarketDate).HasColumnType("date");
            entity.Property(e => e.Close).HasColumnType("numeric(28,10)");
            entity.Property(e => e.FetchedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => new { e.Provider, e.ExternalInstrumentId, e.MarketDate }).IsUnique();
            // The unique lookup index cannot serve the retention job's provider-independent age
            // predicate because MarketDate is its trailing column.
            entity.HasIndex(e => e.MarketDate);
        });

        modelBuilder.Entity<FxRateBar>(entity =>
        {
            entity.Property(e => e.MarketDate).HasColumnType("date");
            entity.Property(e => e.Rate).HasColumnType("numeric(28,10)");
            entity.Property(e => e.FetchedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => new { e.Provider, e.BaseCurrency, e.QuoteCurrency, e.MarketDate }).IsUnique();
        });

        modelBuilder.Entity<InvestmentPeriodSnapshot>(entity =>
        {
            entity.Property(e => e.PeriodEnd).HasColumnType("date");
            entity.Property(e => e.ComputedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.CarryState).HasColumnType("jsonb");
            foreach (var amount in new[]
                     {
                         nameof(InvestmentPeriodSnapshot.OpeningValue), nameof(InvestmentPeriodSnapshot.ClosingValue),
                         nameof(InvestmentPeriodSnapshot.MarketValue), nameof(InvestmentPeriodSnapshot.CashValue),
                         nameof(InvestmentPeriodSnapshot.NetContributions), nameof(InvestmentPeriodSnapshot.WeightedContributions),
                         nameof(InvestmentPeriodSnapshot.Dividends), nameof(InvestmentPeriodSnapshot.RealisedProfitLoss),
                         nameof(InvestmentPeriodSnapshot.CostBasis),
                     })
            {
                entity.Property(amount).HasColumnType("numeric(28,10)");
            }
            // Serves both the resume read (newest Total row) and the invalidation delete (PeriodEnd >= date).
            entity.HasIndex(e => new { e.UserId, e.PeriodEnd, e.Segment, e.Currency }).IsUnique();
        });

        modelBuilder.Entity<MarketSeriesCoverage>(entity =>
        {
            entity.Property(e => e.CoveredFrom).HasColumnType("date");
            entity.Property(e => e.CheckedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => new { e.Provider, e.Kind, e.SeriesKey }).IsUnique();
            entity.ToTable(t => t.HasCheckConstraint(
                "ck_marketseriescoverages_kind",
                "\"Kind\" IN ('Price', 'Fx')"));
        });

        modelBuilder.Entity<MarketDataRefreshJob>(entity =>
        {
            entity.HasIndex(e => e.CompletedAt);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.CompletedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => new { e.UserId, e.Status, e.UpdatedAt });
        });

        modelBuilder.Entity<MarketDataQuotaWindow>(entity =>
        {
            entity.Property(e => e.WindowStart).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.Version).IsRowVersion();
            entity.HasIndex(e => new { e.Scope, e.WindowStart }).IsUnique();
        });

        modelBuilder.Entity<InstrumentSearchCache>(entity =>
        {
            entity.Property(e => e.ExpiresAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.HasIndex(e => new { e.ProviderId, e.NormalizedQuery }).IsUnique();
            entity.HasIndex(e => e.ExpiresAt);
        });
    }
}
