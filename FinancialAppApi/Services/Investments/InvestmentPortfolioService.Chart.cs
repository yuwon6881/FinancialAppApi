using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Investments;

public partial class InvestmentPortfolioService
{
    /// <summary>
    /// Value and money put in over time, every date at today's rate (constant currency): the line
    /// moves with the markets, and a rate change rescales it rather than reshaping it.
    /// </summary>
    private IReadOnlyList<InvestmentChartPointDto> BuildChart(
        string range,
        IReadOnlyList<InvestmentTransaction> transactions,
        IReadOnlyList<InvestmentCashFlow> cashFlows,
        IReadOnlyList<InvestmentInstrument> instruments,
        IReadOnlyDictionary<Guid, MarketInstrumentReference> references,
        IReadOnlyList<MarketPriceBar> priceBars,
        Func<string, ResolvedMarketFx?> todayFx,
        IReadOnlyList<InvestmentPeriodSnapshot> settled,
        IReadOnlyDictionary<Guid, IReadOnlyList<InvestmentSplitPriceAdjuster.SplitEvent>> splitsByInstrument)
    {
        if (transactions.Count == 0 && cashFlows.Count == 0) return [];
        var today = financialClock.Today;
        var from = InvestmentChartRange.StartFor(range, today)
            ?? transactions.Select(value => value.TradeDate)
                .Concat(cashFlows.Select(value => value.Date))
                .Min();

        // Settled months come from the month-end cache; only the days after the newest one are
        // valued here, starting from the positions and cash it carried. Without a usable cache
        // the walk starts from nothing and values every date, as it always did.
        var points = new List<InvestmentChartPointDto>();
        var opening = ChartOpening.Empty;
        var resume = settled.Count > 0 ? InvestmentCarryState.TryParse(settled[^1].CarryState) : null;
        if (resume is not null)
        {
            foreach (var month in settled)
            {
                // CombineMonth guarantees ClosingValue is null whenever any native row was incomplete
                // or any currency with non-zero closing value lacked today's rate, while preserving
                // a known ClosingValue when an unrated zero-balance currency only affected other fields.
                if (month.PeriodEnd >= from)
                    points.Add(new InvestmentChartPointDto(month.PeriodEnd, month.ClosingValue, null));
            }
            opening = new ChartOpening(settled[^1].PeriodEnd, resume);
        }

        var dates = transactions.Select(value => value.TradeDate)
            .Concat(cashFlows.Select(value => value.Date))
            .Concat(priceBars.Select(value => value.MarketDate))
            .Append(today)
            .Where(value => value >= from && value > opening.Date && value <= today)
            .Distinct()
            .Order()
            .ToList();
        dates = InvestmentChartRange.SampleByDate(dates, value => value);

        var instrumentById = instruments.ToDictionary(value => value.Id);
        // Resolved once per instrument rather than once per (date, position): this loop runs for
        // every charted date, and re-filtering the whole price-bar table inside it is what made
        // long ranges expensive as history grew.
        var pricesByInstrument = instruments.ToDictionary(
            value => value.Id,
            value => seriesResolver.ResolvePrices(references.GetValueOrDefault(value.Id), priceBars));
        // One forward pass: each date applies only the trades and flows since the previous date to
        // the running positions and cash. Re-running the accounting over every trade since the
        // opening for each charted date made a short range on an old account cost dates x trades.
        var laterTransactions = InvestmentAccountingService.ReplayOrder(transactions.Where(value => value.TradeDate > opening.Date))
            .ToList();
        var laterFlows = cashFlows.Where(value => value.Date > opening.Date).OrderBy(value => value.Date).ToList();
        IReadOnlyList<CalculatedPosition> positions = opening.Carry.Positions;
        var cashNative = opening.Carry.Cash.ToDictionary(value => (value.AccountId, value.Currency), value => value.Amount);
        void AddCash(Guid accountId, string currency, decimal amount)
        {
            var key = (accountId, currency);
            cashNative[key] = cashNative.GetValueOrDefault(key) + amount;
        }
        var nextTransaction = 0;
        var nextFlow = 0;
        foreach (var date in dates)
        {
            var batchStart = nextTransaction;
            while (nextTransaction < laterTransactions.Count && laterTransactions[nextTransaction].TradeDate <= date) nextTransaction++;
            if (nextTransaction > batchStart)
            {
                var batch = laterTransactions.GetRange(batchStart, nextTransaction - batchStart);
                positions = accounting.Calculate(batch, positions).Positions;
                foreach (var transaction in batch)
                {
                    var delta = InvestmentAccountingService.CashDelta(transaction);
                    if (delta != 0) AddCash(transaction.AccountId, transaction.Instrument.Currency, delta);
                }
            }
            for (; nextFlow < laterFlows.Count && laterFlows[nextFlow].Date <= date; nextFlow++)
            {
                foreach (var (currency, amount) in InvestmentConstantCurrency.ContributionLegs(laterFlows[nextFlow]))
                {
                    AddCash(laterFlows[nextFlow].AccountId, currency, amount);
                }
            }

            decimal market = 0;
            decimal cash = 0;
            var complete = true;
            foreach (var position in positions)
            {
                if (!instrumentById.TryGetValue(position.InstrumentId, out var instrument))
                {
                    complete = false;
                    continue;
                }
                if (position.Units == 0) continue;
                var bar = PriceBarOn(pricesByInstrument[instrument.Id], date);
                var fx = todayFx(instrument.Currency);
                if (bar is null || fx is null)
                {
                    complete = false;
                    continue;
                }
                var price = InvestmentSplitPriceAdjuster.Adjust(
                    bar.Price, bar.Date, date, splitsByInstrument.GetValueOrDefault(instrument.Id));
                market += price * position.Units * fx.Rate;
            }
            foreach (var balance in cashNative)
            {
                if (balance.Value == 0) continue;
                var cashFx = todayFx(balance.Key.Currency);
                if (cashFx is null) complete = false;
                else cash += balance.Value * cashFx.Rate;
            }
            points.Add(new InvestmentChartPointDto(
                date,
                complete ? market + cash : null,
                null));
        }
        // Decades of month-ends would outgrow the cap on their own; thin the whole series.
        return WithNetDeposits(InvestmentChartRange.SampleByDate(points, point => point.Date), cashFlows, todayFx);
    }

    /// <summary>The latest close on or before <paramref name="date"/>, from a date-ordered series.</summary>
    internal static decimal? PriceOn(IReadOnlyList<ResolvedMarketPrice> series, DateOnly date)
        => PriceBarOn(series, date)?.Price;

    private static ResolvedMarketPrice? PriceBarOn(IReadOnlyList<ResolvedMarketPrice> series, DateOnly date)
    {
        int low = 0, high = series.Count - 1, found = -1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            if (series[middle].Date <= date) { found = middle; low = middle + 1; }
            else high = middle - 1;
        }
        return found < 0 ? null : series[found];
    }

    private static IReadOnlyList<InvestmentChartPointDto> WithNetDeposits(
        IReadOnlyList<InvestmentChartPointDto> points,
        IReadOnlyList<InvestmentCashFlow> cashFlows,
        Func<string, ResolvedMarketFx?> todayFx)
    {
        var flows = new Queue<InvestmentCashFlow>(cashFlows.OrderBy(flow => flow.Date));
        var nativeTotals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var result = new List<InvestmentChartPointDto>(points.Count);
        foreach (var point in points)
        {
            while (flows.TryPeek(out var flow) && flow.Date <= point.Date)
            {
                flows.Dequeue();
                foreach (var (currency, amount) in InvestmentConstantCurrency.ContributionLegs(flow))
                    nativeTotals[currency] = nativeTotals.GetValueOrDefault(currency) + amount;
            }

            // A currency whose contributions cancel out does not need an exchange rate.
            var deposits = nativeTotals.Where(pair => pair.Value != 0).Aggregate(
                (decimal?)0, (sum, pair) => sum + pair.Value * todayFx(pair.Key)?.Rate);
            result.Add(point with { NetDeposits = deposits });
        }
        return result;
    }

    /// <summary>Where the day-by-day walk starts: nothing, or the newest settled month-end.</summary>
    private sealed record ChartOpening(DateOnly Date, InvestmentCarryState Carry)
    {
        public static readonly ChartOpening Empty = new(DateOnly.MinValue, InvestmentCarryState.Empty);
    }

    private static decimal RoundMoney(decimal value)
        => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static IReadOnlyList<string> BuildInsights(
        IReadOnlyList<InvestmentHoldingDto> holdings,
        IReadOnlyList<string> warnings,
        DateOnly today)
    {
        if (holdings.Count == 0) return ["Add a buy transaction to begin portfolio analysis."];
        var insights = new List<string>();
        var valued = holdings.Where(value => value.ValueApp is not null).ToList();
        if (valued.Count > 0)
        {
            var total = valued.Sum(value => value.ValueApp ?? 0);
            var largest = valued.MaxBy(value => value.ValueApp);
            insights.Add($"Largest holding: {largest!.Symbol} ({(total > 0 ? largest.ValueApp / total * 100 : 0):0.#}% of valued holdings).");
            var performers = valued.Where(value => value.UnrealisedPercent is not null).ToList();
            if (performers.Count > 0)
            {
                insights.Add($"Best performer: {performers.MaxBy(value => value.UnrealisedPercent)!.Symbol}.");
                if (performers.Count > 1) insights.Add($"Weakest performer: {performers.MinBy(value => value.UnrealisedPercent)!.Symbol}.");
            }
            if (total > 0 && (largest.ValueApp ?? 0) / total >= 0.5m)
                insights.Add("Concentration: one holding represents at least half of the valued portfolio.");
        }
        if (warnings.Any(value => value.Contains("FX", StringComparison.OrdinalIgnoreCase))) insights.Add("Converted totals are incomplete until missing FX rates are supplied.");
        if (holdings.Any(value => value.PriceDate is null || value.PriceDate < today.AddDays(-5)))
            insights.Add("Some holdings have stale or unavailable prices.");
        return insights;
    }

    public static InvestmentTransactionDto ToDto(InvestmentTransaction value) => new(
        value.Id, value.AccountId, value.InstrumentId, value.Type, value.TradeDate,
        value.Units, value.UnitPrice, value.CashAmount, value.Fees, value.Taxes,
        value.CreatedAt, value.SplitFrom, value.SplitTo);

    public static InvestmentCashFlowDto ToDto(InvestmentCashFlow value) => new(
        value.Id, value.AccountId, value.Currency, value.Type, value.Amount, value.Date,
        value.ToCurrency, value.ToAmount, value.CreatedAt);

    internal static bool IsConversion(InvestmentCashFlow value)
        => value.Type.Equals("Conversion", StringComparison.OrdinalIgnoreCase);
}
