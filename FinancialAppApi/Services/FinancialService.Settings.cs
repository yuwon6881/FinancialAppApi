using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;
using FinancialAppApi.Services.Investments;

namespace FinancialAppApi.Services;

public partial class FinancialService
{
    public async Task<string?> UpdateSettingsAsync(
        FinancialSettingsUpdate update,
        CancellationToken cancellationToken = default,
        FinancialSettingsUpdate? seen = null)
    {
        if (seen != null
            && await _context.FinancialSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken) is { } current)
        {
            update = WithSettingsChangedElsewhere(update, seen, current);
        }
        if (!ObfuscationHelper.TryDeobfuscate(update.TargetStabilityFund, out var targetStabilityFund) || targetStabilityFund < 0m)
        {
            return "Target stability fund is malformed.";
        }
        targetStabilityFund = Math.Round(targetStabilityFund, 2, MidpointRounding.AwayFromZero);
        if (targetStabilityFund > FinancialConstants.MaxMoneyAmount)
        {
            return $"Target stability fund cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.";
        }
        var allocations = new[] { update.EssentialsAlloc, update.GrowthAlloc, update.StabilityAlloc, update.RewardsAlloc };
        if (allocations.Any(value => value < 0m || value > 1m))
        {
            return "Each income allocation must be between 0% and 100%.";
        }
        if (Math.Abs(allocations.Sum() - 1m) > 0.0001m)
        {
            return "Income allocations must total exactly 100%.";
        }
        if (!CurrencyCatalog.Contains(update.Currency))
        {
            return "Select a supported currency from the list.";
        }
        // When the user made the change, for a save that waited in the offline queue. A value that
        // does not parse is ignored rather than rejected so a queued save can always drain.
        DateTime? requestedEffectiveAt = DateTimeOffset.TryParse(
            update.EffectiveAt,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsedEffectiveAt)
            ? parsedEffectiveAt.UtcDateTime
            : null;

        var setting = await GetOrCreateSettingAsync(cancellationToken);
        // The redirect decides where a full fund's share goes. An unrecognised value used to be
        // stored and then quietly treated as Growth+Rewards; only an unchanged legacy value (so an
        // unrelated edit still saves) or one of the offered choices is accepted.
        if (update.StabilityOverflowRedirect != null
            && update.StabilityOverflowRedirect != setting.StabilityOverflowRedirect
            && !StabilityOverflowRedirectOptions.All.Contains(update.StabilityOverflowRedirect, StringComparer.Ordinal))
        {
            return "Choose where Stability's share goes once the fund is full.";
        }
        var previousPlan = new FinancialSetting
        {
            TargetStabilityFund = setting.TargetStabilityFund,
            EssentialsAlloc = setting.EssentialsAlloc,
            GrowthAlloc = setting.GrowthAlloc,
            StabilityAlloc = setting.StabilityAlloc,
            RewardsAlloc = setting.RewardsAlloc,
            StabilityOverflowRedirect = setting.StabilityOverflowRedirect,
        };

        var targetStabilityFundChanged = targetStabilityFund != setting.TargetStabilityFund;
        var stabilityAllocChanged = update.StabilityAlloc != setting.StabilityAlloc;
        setting.TargetStabilityFund = targetStabilityFund;
        setting.EssentialsAlloc = update.EssentialsAlloc;
        setting.GrowthAlloc = update.GrowthAlloc;
        setting.StabilityAlloc = update.StabilityAlloc;
        setting.RewardsAlloc = update.RewardsAlloc;
        var newCycleDay = Math.Clamp(update.CycleDay, 1, 31);
        var previousCycleDay = setting.CycleDay;
        var cycleDayChanged = newCycleDay != previousCycleDay;
        setting.CycleDay = newCycleDay;
        if (update.DarkMode.HasValue)
        {
            setting.DarkMode = update.DarkMode.Value;
        }
        if (update.HideSensitive.HasValue)
        {
            setting.HideSensitive = update.HideSensitive.Value;
        }
        if (update.StabilityOverflowRedirect != null)
        {
            setting.StabilityOverflowRedirect = update.StabilityOverflowRedirect;
        }
        setting.Currency = update.Currency.Trim().ToUpperInvariant();

        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var dbTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            var revisedAt = await _stabilityPlanRevisionService.ResolveEffectiveAtAsync(
                requestedEffectiveAt, _financialClock.UtcNow, cancellationToken);
            await _stabilityPlanRevisionService.AppendIfChangedAsync(
                previousPlan,
                setting,
                revisedAt,
                cancellationToken);
            if (cycleDayChanged)
            {
                await _cycleBalanceService.InvalidateAllAsync(cancellationToken);
                await CycleStartDayChange.CarryCurrentCycleAsync(
                    _context, setting, previousCycleDay, _financialClock.Today, cancellationToken);
            }
            else if (targetStabilityFundChanged || stabilityAllocChanged)
            {
                var currentCycle = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
                    _financialClock.DateOf(revisedAt),
                    setting.CycleDay);
                await _cycleBalanceService.InvalidateFromAsync(
                    currentCycle.year,
                    currentCycle.monthIndex,
                    cancellationToken);
            }
            await _context.SaveChangesAsync(cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);
        });
        return null;
    }

    /// <summary>
    /// The page saves every setting at once. What the save left as the device had it is taken from
    /// the stored settings, so moving the cycle day on a phone that was offline does not switch back
    /// a currency or a split changed on another device meanwhile.
    /// </summary>
    private static FinancialSettingsUpdate WithSettingsChangedElsewhere(
        FinancialSettingsUpdate update, FinancialSettingsUpdate seen, FinancialSetting current)
    {
        static bool Same(decimal left, decimal right) => Math.Abs(left - right) < 0.00005m;
        if (ObfuscationHelper.TryDeobfuscate(update.TargetStabilityFund, out var target)
            && ObfuscationHelper.TryDeobfuscate(seen.TargetStabilityFund, out var seenTarget)
            && Same(target, seenTarget))
        {
            update = update with { TargetStabilityFund = ObfuscationHelper.Obfuscate(current.TargetStabilityFund) };
        }
        // Four shares of one hundred: they are kept or replaced together.
        if (Same(update.EssentialsAlloc, seen.EssentialsAlloc) && Same(update.GrowthAlloc, seen.GrowthAlloc)
            && Same(update.StabilityAlloc, seen.StabilityAlloc) && Same(update.RewardsAlloc, seen.RewardsAlloc))
        {
            update = update with
            {
                EssentialsAlloc = current.EssentialsAlloc,
                GrowthAlloc = current.GrowthAlloc,
                StabilityAlloc = current.StabilityAlloc,
                RewardsAlloc = current.RewardsAlloc,
            };
        }
        return update with
        {
            CycleDay = update.CycleDay == seen.CycleDay ? current.CycleDay : update.CycleDay,
            Currency = string.Equals(update.Currency, seen.Currency, StringComparison.OrdinalIgnoreCase)
                ? current.Currency
                : update.Currency,
            StabilityOverflowRedirect = update.StabilityOverflowRedirect == seen.StabilityOverflowRedirect
                ? null
                : update.StabilityOverflowRedirect,
        };
    }

    public async Task UpdateDarkModeAsync(bool? darkMode, CancellationToken cancellationToken = default)
    {
        var setting = await GetOrCreateSettingAsync(cancellationToken);
        setting.DarkMode = darkMode;
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateHideSensitiveAsync(bool hideSensitive, CancellationToken cancellationToken = default)
    {
        var setting = await GetOrCreateSettingAsync(cancellationToken);
        setting.HideSensitive = hideSensitive;
        await _context.SaveChangesAsync(cancellationToken);
    }

    // Records which cycle the user has acknowledged an end-of-cycle summary for. Kept as a
    // tiny dedicated writer (like dark-mode/hide-sensitive) so acknowledging a summary never
    // races or overwrites a full settings edit. A null/blank key clears the marker. The marker only
    // moves forward: a device that was offline can deliver last cycle's acknowledgement after this
    // cycle's, and going back would show an already closed summary again.
    public async Task UpdateSummarySeenAsync(
        string? cycleKey,
        CancellationToken cancellationToken = default)
    {
        var setting = await GetOrCreateSettingAsync(cancellationToken);
        var seen = string.IsNullOrWhiteSpace(cycleKey) ? null : cycleKey.Trim();
        if (seen != null && string.CompareOrdinal(setting.LastSummaryCycleSeen, seen) > 0)
        {
            return;
        }

        setting.LastSummaryCycleSeen = seen;
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task SelectPeriodAsync(
        string selectedMonth,
        int selectedYear,
        CancellationToken cancellationToken = default)
    {
        var setting = await GetOrCreateSettingAsync(cancellationToken);
        setting.SelectedMonth = selectedMonth;
        setting.SelectedYear = selectedYear;
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<FinancialSetting> GetOrCreateSettingAsync(CancellationToken cancellationToken)
    {
        var setting = await _context.FinancialSettings.FirstOrDefaultAsync(cancellationToken);
        if (setting == null)
        {
            setting = new FinancialSetting();
            _context.FinancialSettings.Add(setting);
        }
        return setting;
    }
}
