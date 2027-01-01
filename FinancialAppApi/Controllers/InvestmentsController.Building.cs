using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Investments;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Controllers;

public partial class InvestmentsController
{
    private async Task<(InvestmentCashFlow? Flow, string? Error)> BuildCashFlowAsync(
        CashFlowMutationDto dto,
        InvestmentCashFlow? existing = null)
    {
        if (!InvestmentKinds.CashFlowTypes.Contains(dto.Type))
            return (null, "Cash flow type must be Deposit, Withdrawal, or Conversion.");
        var account = await context.InvestmentAccounts
            .SingleOrDefaultAsync(value => value.Id == dto.AccountId, HttpContext.RequestAborted);
        if (account is null || account.IsArchived) return (null, "Select an active investment account.");
        if (!ValidCurrency(dto.Currency)) return (null, "Select a supported currency from the list.");
        var storedAmount = AsStored(dto.Amount);
        if (storedAmount <= 0) return (null, "Enter a positive amount.");
        if (storedAmount > FinancialConstants.MaxInvestmentAmount)
            return (null, $"Amount cannot exceed {FinancialConstants.MaxInvestmentAmount:N2}.");
        if (dto.Date == default || dto.Date > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)))
            return (null, "Enter a valid date.");

        var isConversion = dto.Type.Equals("Conversion", StringComparison.OrdinalIgnoreCase);
        var type = isConversion
            ? "Conversion"
            : dto.Type.Equals("Withdrawal", StringComparison.OrdinalIgnoreCase) ? "Withdrawal" : "Deposit";
        var from = dto.Currency.Trim().ToUpperInvariant();
        string? toCurrency = null;
        decimal? toAmount = null;
        // Store the net effect signed: withdrawals and the sold leg of a
        // conversion reduce the balance.
        var signed = type is "Deposit" ? storedAmount : -storedAmount;

        if (isConversion)
        {
            if (string.IsNullOrWhiteSpace(dto.ToCurrency) || !ValidCurrency(dto.ToCurrency))
                return (null, "Select a supported currency to convert into.");
            toCurrency = dto.ToCurrency.Trim().ToUpperInvariant();
            if (toCurrency == from)
                return (null, "A conversion must use two different currencies.");
            var storedToAmount = AsStored(dto.ToAmount);
            if (storedToAmount is not > 0)
                return (null, "Enter a positive converted amount.");
            if (storedToAmount.Value > FinancialConstants.MaxInvestmentAmount)
                return (null, $"Converted amount cannot exceed {FinancialConstants.MaxInvestmentAmount:N2}.");
            toAmount = storedToAmount.Value;
        }

        var flow = existing ?? new InvestmentCashFlow();
        if (existing is null && dto.CreatedAt.HasValue) flow.CreatedAt = NormalizeUtc(dto.CreatedAt.Value);
        flow.AccountId = dto.AccountId;
        flow.Currency = from;
        flow.Type = type;
        flow.Amount = signed;
        flow.ToCurrency = toCurrency;
        flow.ToAmount = toAmount;
        flow.Date = dto.Date;
        if (existing is not null) flow.UpdatedAt = DateTime.UtcNow;
        return (flow, null);
    }

    // The figures of a trade have to multiply out, so they are kept or replaced together.
    private static InvestmentTransactionMutationDto WithChangesMadeElsewhere(
        InvestmentTransactionMutationDto edit, InvestmentTransactionMutationDto seen, InvestmentTransaction current)
    {
        if (string.Equals(edit.Type, seen.Type, StringComparison.OrdinalIgnoreCase)
            && SameFigure(edit.Units, seen.Units) && SameFigure(edit.UnitPrice, seen.UnitPrice)
            && SameFigure(edit.CashAmount, seen.CashAmount)
            && SameFigure(edit.SplitFrom, seen.SplitFrom) && SameFigure(edit.SplitTo, seen.SplitTo))
        {
            edit = edit with
            {
                Type = current.Type,
                Units = current.Units,
                UnitPrice = current.UnitPrice,
                CashAmount = current.CashAmount,
                SplitFrom = current.SplitFrom,
                SplitTo = current.SplitTo,
            };
        }
        return edit with
        {
            AccountId = edit.AccountId == seen.AccountId ? current.AccountId : edit.AccountId,
            InstrumentId = edit.InstrumentId == seen.InstrumentId ? current.InstrumentId : edit.InstrumentId,
            TradeDate = edit.TradeDate == seen.TradeDate ? current.TradeDate : edit.TradeDate,
            Fees = SameFigure(edit.Fees, seen.Fees) ? current.Fees : edit.Fees,
            Taxes = SameFigure(edit.Taxes, seen.Taxes) ? current.Taxes : edit.Taxes,
        };
    }

    private static CashFlowMutationDto WithChangesMadeElsewhere(
        CashFlowMutationDto edit, CashFlowMutationDto seen, InvestmentCashFlow current)
    {
        static bool SameText(string? left, string? right) =>
            string.Equals(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);
        if (SameText(edit.Type, seen.Type) && SameText(edit.Currency, seen.Currency) && SameFigure(edit.Amount, seen.Amount)
            && SameText(edit.ToCurrency, seen.ToCurrency) && SameFigure(edit.ToAmount, seen.ToAmount))
        {
            edit = edit with
            {
                Type = current.Type,
                Currency = current.Currency,
                Amount = Math.Abs(current.Amount),
                ToCurrency = current.ToCurrency,
                ToAmount = current.ToAmount,
            };
        }
        return edit with
        {
            AccountId = edit.AccountId == seen.AccountId ? current.AccountId : edit.AccountId,
            Date = edit.Date == seen.Date ? current.Date : edit.Date,
        };
    }

    // A figure a type does not have is nothing on one side and zero on the other.
    private static bool SameFigure(decimal? left, decimal? right) => (AsStored(left) ?? 0m) == (AsStored(right) ?? 0m);

    private async Task<(InvestmentTransaction? Transaction, string? Error)> BuildTransactionAsync(
        InvestmentTransactionMutationDto dto,
        InvestmentTransaction? existing)
    {
        var type = InvestmentKinds.CanonicalTransactionType(dto.Type);
        if (type is null)
            return (null, "Unsupported transaction type.");
        var account = await context.InvestmentAccounts
            .SingleOrDefaultAsync(value => value.Id == dto.AccountId, HttpContext.RequestAborted);
        if (account is null || account.IsArchived) return (null, "Select an active investment account.");
        var instrument = await context.InvestmentInstruments
            .SingleOrDefaultAsync(value => value.Id == dto.InstrumentId, HttpContext.RequestAborted);
        if (instrument is null || instrument.IsArchived) return (null, "Select an active investment.");
        if (dto.TradeDate == default || dto.TradeDate > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)))
            return (null, "Enter a valid trade date.");
        if (dto.Fees < 0 || dto.Taxes < 0)
            return (null, "Fees and taxes cannot be negative.");
        if (SplitRatioError(type, dto) is { } splitError)
            return (null, splitError);
        if (dto.Fees > FinancialConstants.MaxInvestmentAmount || dto.Taxes > FinancialConstants.MaxInvestmentAmount)
            return (null, "Fees and taxes exceed the maximum allowed amount.");
        decimal units = AsStored(dto.Units) ?? 0;
        decimal? unitPrice = AsStored(dto.UnitPrice);
        decimal? cash = AsStored(dto.CashAmount);
        if (units > FinancialConstants.MaxInvestmentAmount
            || unitPrice > FinancialConstants.MaxInvestmentAmount
            || cash > FinancialConstants.MaxInvestmentAmount)
            return (null, "Trade values exceed the maximum allowed amount.");
        if (type is "Buy" or "Sell")
        {
            var supplied = new[] { units > 0, unitPrice is > 0, cash is > 0 }.Count(value => value);
            if (supplied < 2) return (null, "Enter any two of units, unit price, and gross amount.");
            if (units <= 0) units = AsStored(cash!.Value / unitPrice!.Value);
            else if (unitPrice is null or <= 0) unitPrice = AsStored(cash!.Value / units);
            // Both are within the limit above, so their product always fits. Asking whether it would by
            // dividing the largest decimal by the price failed for every price below one.
            else if (cash is null or <= 0) cash = AsStored(units * unitPrice.Value);
            if (units > FinancialConstants.MaxInvestmentAmount
                || unitPrice.Value > FinancialConstants.MaxInvestmentAmount
                || cash.Value > FinancialConstants.MaxInvestmentAmount)
                return (null, "Trade values exceed the maximum allowed amount.");
            // Only a figure the caller gave can disagree; a worked-out one differs by storage rounding at most.
            var expected = units * unitPrice.Value;
            if (supplied == 3 && Math.Abs(expected - cash.Value) > Math.Max(0.01m, cash.Value * 0.000001m))
                return (null, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"Units × unit price comes to {expected:N2}, but the gross amount is {cash.Value:N2}. Check the figures and keep fees out of the gross amount. If the price is rounded, leave it out and it is worked out from the other two."));
        }
        if (type == "Dividend" && cash is not > 0)
            return (null, "Enter a positive gross dividend.");
        if (type == "FeeTax" && (cash is < 0 || (cash ?? 0) + dto.Fees + dto.Taxes <= 0))
            return (null, "Enter a positive fee or tax charge.");
        if (type is "Dividend" or "FeeTax")
        {
            units = 0;
            unitPrice = null;
        }
        if (type == "Split")
        {
            units = 0;
            unitPrice = null;
            cash = null;
        }
        var value = existing ?? new InvestmentTransaction();
        if (existing is null && dto.CreatedAt.HasValue) value.CreatedAt = NormalizeUtc(dto.CreatedAt.Value);
        value.AccountId = dto.AccountId;
        value.InstrumentId = dto.InstrumentId;
        value.Instrument = instrument;
        value.Type = type;
        value.TradeDate = dto.TradeDate;
        value.Units = units;
        value.UnitPrice = unitPrice;
        value.CashAmount = cash;
        value.Fees = AsStored(dto.Fees);
        value.Taxes = AsStored(dto.Taxes);
        value.SplitFrom = type == "Split" ? AsStored(dto.SplitFrom) : null;
        value.SplitTo = type == "Split" ? AsStored(dto.SplitTo) : null;
        value.UpdatedAt = DateTime.UtcNow;
        return (value, null);
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>
    /// A figure at the precision the columns keep. History is checked against these values, so an
    /// unrounded one could pass here and leave a stored holding that no longer adds up.
    /// </summary>
    private static decimal AsStored(decimal value) => decimal.Round(value, 10, MidpointRounding.AwayFromZero);
    private static decimal? AsStored(decimal? value) => value is { } figure ? AsStored(figure) : null;

    // Largest part of a split ratio. Real splits run to a few hundred to one; this only keeps a
    // typo from multiplying a holding past what units can store.
    internal const decimal MaxSplitRatioPart = 1_000_000m;

    /// <summary>
    /// A split moves no money and has no units, price, or charges of its own: only its ratio. Any
    /// other activity must not carry a ratio, rather than have one silently dropped.
    /// </summary>
    private static string? SplitRatioError(string type, InvestmentTransactionMutationDto dto)
    {
        if (type != "Split")
            return dto.SplitFrom is null && dto.SplitTo is null ? null : "Only a split takes a split ratio.";
        if (dto.Units is > 0 || dto.UnitPrice is > 0 || dto.CashAmount is > 0)
            return "A split records only its ratio; leave units, price, and amount empty.";
        if (dto.Fees != 0 || dto.Taxes != 0)
            return "A split has no fees or taxes.";
        var splitFrom = AsStored(dto.SplitFrom);
        var splitTo = AsStored(dto.SplitTo);
        if (splitFrom is not > 0 || splitTo is not > 0)
            return "Enter how many units became how many in this split.";
        if (splitFrom > MaxSplitRatioPart || splitTo > MaxSplitRatioPart)
            return "This split ratio is larger than any supported split.";
        return splitFrom == splitTo ? "A split must change the number of units." : null;
    }

    internal static string? ValidateTransactionSnapshot(IReadOnlyList<InvestmentTransactionDto> items)
    {
        foreach (var item in items)
        {
            var type = InvestmentKinds.CanonicalTransactionType(item.Type);
            if (type is null ||
                item.TradeDate == default ||
                item.TradeDate > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)) ||
                item.Fees < 0 || item.Taxes < 0 ||
                AsStored(item.Fees) > FinancialConstants.MaxInvestmentAmount ||
                AsStored(item.Taxes) > FinancialConstants.MaxInvestmentAmount ||
                AsStored(item.Units) < 0 || AsStored(item.Units) > FinancialConstants.MaxInvestmentAmount ||
                (item.UnitPrice is { } price && (AsStored(price) < 0 || AsStored(price) > FinancialConstants.MaxInvestmentAmount)) ||
                (item.CashAmount is { } cash && (AsStored(cash) < 0 || AsStored(cash) > FinancialConstants.MaxInvestmentAmount)))
            {
                return "The activity snapshot contains invalid values.";
            }

            if (type == "Split")
            {
                var splitFrom = AsStored(item.SplitFrom);
                var splitTo = AsStored(item.SplitTo);
                if (item.Units != 0 || item.UnitPrice is not null || item.CashAmount is not null ||
                    item.Fees != 0 || item.Taxes != 0 ||
                    splitFrom is not > 0 || splitTo is not > 0 ||
                    splitFrom > MaxSplitRatioPart || splitTo > MaxSplitRatioPart ||
                    splitFrom == splitTo)
                    return "The activity snapshot contains invalid values.";
            }
            else
            {
                if (item.SplitFrom is not null || item.SplitTo is not null)
                    return "The activity snapshot contains invalid values.";
                if (type == "Dividend" && AsStored(item.CashAmount) is not > 0)
                    return "The activity snapshot contains invalid values.";
                if (type == "FeeTax" && (AsStored(item.CashAmount) ?? 0) + AsStored(item.Fees) + AsStored(item.Taxes) <= 0)
                    return "The activity snapshot contains invalid values.";
            }
        }

        return null;
    }

    internal static string? ValidateCashEvents(
        IEnumerable<(DateOnly Date, DateTime CreatedAt, Guid Id, Guid AccountId, string Currency, decimal Amount)> events)
        => InvestmentHistoryValidationService.ValidateCashEvents(events.Select(value =>
            new InvestmentCashEvent(
                value.Date,
                value.CreatedAt,
                value.Id,
                value.AccountId,
                value.Currency,
                value.Amount)));

    private static string? ValidateAccount(AccountMutationDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 120) return "Account name is required.";
        if (!ValidCurrency(dto.BaseCurrency)) return "Select a supported currency from the list.";
        return null;
    }

    private string? ValidateInstrument(InstrumentMutationDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Symbol) || dto.Symbol.Trim().Length > 32) return "Symbol is required.";
        if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 200) return "Investment name is required.";
        if (!InvestmentKinds.InstrumentTypes.Contains(dto.Type)) return "Type must be Stock, ETF, or Mutual Fund.";
        if (!ValidCurrency(dto.Currency)) return "Select a supported currency from the list.";
        if (dto.Exchange?.Trim().Length > 120 || dto.Mic?.Trim().Length > 8 ||
            dto.Country?.Trim().Length > 80 || dto.ProviderSymbol?.Trim().Length > 32 ||
            dto.ProviderMic?.Trim().Length > 8)
            return "Investment market details are too long.";
        if (dto.MarketDataReference is { } reference &&
            (string.IsNullOrWhiteSpace(reference.ProviderId) || reference.ProviderId.Length > 32 ||
             string.IsNullOrWhiteSpace(reference.ExternalId) || reference.ExternalId.Length > 200))
            return "The market-data reference is invalid.";
        if (dto.MarketDataReference is { } marketReference &&
            !marketReference.ProviderId.Equals(marketDataProvider.Descriptor.Id, StringComparison.OrdinalIgnoreCase))
            return "Choose an investment from the active market-data provider.";
        if (!dto.IsCustom && dto.MarketDataReference is null && string.IsNullOrWhiteSpace(dto.ProviderSymbol))
            return "Provider-backed investments require a market-data reference.";
        return null;
    }

    private async Task<bool> HasHistoricalProviderReferenceChange(Guid instrumentId, InstrumentMutationDto dto)
    {
        if (dto.IsCustom || dto.MarketDataReference is null) return false;
        var providerId = marketDataProvider.Descriptor.Id;
        var existing = await context.InvestmentInstrumentMarketMappings.AsNoTracking()
            .FirstOrDefaultAsync(value =>
                value.InvestmentInstrumentId == instrumentId &&
                value.ProviderId == providerId,
                HttpContext.RequestAborted);
        return existing is not null &&
               !existing.ExternalInstrumentId.Equals(dto.MarketDataReference.ExternalId, StringComparison.Ordinal);
    }

    private async Task AddOrUpdateMarketMappingAsync(InvestmentInstrument instrument, InstrumentMutationDto dto)
    {
        if (dto.IsCustom) return;
        var reference = dto.MarketDataReference ?? marketDataProvider.TryResolveLegacyReference(
            dto.ProviderSymbol, dto.ProviderMic);
        if (reference is null) return;
        // Canonicalise the validated provider id so lookups and duplicate checks stay case-consistent.
        var providerId = reference.ProviderId.Equals(marketDataProvider.Descriptor.Id, StringComparison.OrdinalIgnoreCase)
            ? marketDataProvider.Descriptor.Id
            : reference.ProviderId;
        var mapping = context.InvestmentInstrumentMarketMappings.Local.FirstOrDefault(value =>
                          value.InvestmentInstrumentId == instrument.Id && value.ProviderId == providerId)
                      ?? await context.InvestmentInstrumentMarketMappings.FirstOrDefaultAsync(value =>
                          value.InvestmentInstrumentId == instrument.Id && value.ProviderId == providerId,
                          HttpContext.RequestAborted);
        if (mapping is null)
        {
            context.InvestmentInstrumentMarketMappings.Add(new InvestmentInstrumentMarketMapping
            {
                InvestmentInstrumentId = instrument.Id,
                ProviderId = providerId,
                ExternalInstrumentId = reference.ExternalId,
                DisplaySymbol = Clean(dto.ProviderSymbol) ?? dto.Symbol.Trim().ToUpperInvariant(),
                DisplayMic = Clean(dto.ProviderMic)?.ToUpperInvariant()
            });
            return;
        }
        mapping.ExternalInstrumentId = reference.ExternalId;
        mapping.DisplaySymbol = Clean(dto.ProviderSymbol) ?? dto.Symbol.Trim().ToUpperInvariant();
        mapping.DisplayMic = Clean(dto.ProviderMic)?.ToUpperInvariant();
        mapping.UpdatedAt = DateTime.UtcNow;
    }

    internal static bool HasHistoricalMarketIdentityChange(
        InvestmentInstrument existing,
        InstrumentMutationDto updated)
    {
        var providerSymbol = updated.IsCustom ? null : Clean(updated.ProviderSymbol)?.ToUpperInvariant();
        var providerMic = updated.IsCustom ? null : Clean(updated.ProviderMic)?.ToUpperInvariant();
        return !existing.Currency.Equals(updated.Currency.Trim(), StringComparison.OrdinalIgnoreCase) ||
               existing.IsCustom != updated.IsCustom ||
               !string.Equals(existing.ProviderSymbol, providerSymbol, StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(existing.ProviderMic, providerMic, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValidCurrency(string value)
        => CurrencyCatalog.Contains(value);

    private static bool ValidPage(int page, int pageSize)
        => page > 0 && pageSize is 10 or 25 or 50;

    // An archived account or investment holds nothing. Undoing a delete made while it was archived only
    // puts it back as it was, so that stays possible. Undoing one made before it was archived would
    // leave money or units in something closed, so that is the one refused.
    private async Task<bool> ReopensArchivedAccount(
        Guid accountId, InvestmentTransaction? restored = null, InvestmentCashFlow? restoredFlow = null)
        => await AccountArchiveUnavailableReason(accountId) is null
           && await AccountArchiveUnavailableReason(accountId, restored, restoredFlow) is not null;

    private async Task<bool> ReopensArchivedInstrument(InvestmentTransaction restored)
    {
        var history = await context.InvestmentTransactions.AsNoTracking()
            .Include(value => value.Instrument)
            .Where(value => value.InstrumentId == restored.InstrumentId)
            .ToListAsync(HttpContext.RequestAborted);
        bool HoldsUnits(IReadOnlyList<InvestmentTransaction> activity)
            => accountingService.Calculate(activity).Positions.Any(value => value.Units != 0);
        return !HoldsUnits(history) && HoldsUnits([.. history, restored]);
    }

    private async Task<string?> AccountArchiveUnavailableReason(
        Guid accountId, InvestmentTransaction? restored = null, InvestmentCashFlow? restoredFlow = null)
    {
        var transactions = await context.InvestmentTransactions.AsNoTracking()
            .Include(value => value.Instrument)
            .Where(value => value.AccountId == accountId)
            .ToListAsync(HttpContext.RequestAborted);
        if (restored is not null) transactions.Add(restored);
        if (transactions.Count > 0)
        {
            var calculation = accountingService.Calculate(transactions);
            if (calculation.Positions.Any(value => value.Units != 0))
                return "Close all positions before archiving this account.";
        }
        var flows = await context.InvestmentCashFlows.AsNoTracking()
            .Where(value => value.AccountId == accountId).ToListAsync(HttpContext.RequestAborted);
        if (restoredFlow is not null) flows.Add(restoredFlow);
        var cash = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var flow in flows)
        {
            cash[flow.Currency] = cash.GetValueOrDefault(flow.Currency) + flow.Amount;
            // A conversion's credited leg is a separate currency bucket.
            if (flow.ToCurrency is not null && flow.ToAmount is not null)
                cash[flow.ToCurrency] = cash.GetValueOrDefault(flow.ToCurrency) + flow.ToAmount.Value;
        }
        foreach (var transaction in transactions)
        {
            var delta = InvestmentAccountingService.CashDelta(transaction);
            if (delta == 0) continue;
            var currency = transaction.Instrument.Currency;
            cash[currency] = cash.GetValueOrDefault(currency) + delta;
        }
        return cash.Values.Any(value => value != 0)
            ? "Bring every cash balance to zero before archiving this account."
            : null;
    }

    private static InvestmentInstrument MapInstrument(InstrumentMutationDto dto)
    {
        var value = new InvestmentInstrument();
        ApplyInstrument(value, dto);
        return value;
    }

    private static void ApplyInstrument(InvestmentInstrument value, InstrumentMutationDto dto)
    {
        value.Symbol = dto.Symbol.Trim().ToUpperInvariant();
        value.Name = dto.Name.Trim();
        value.Type = dto.Type.Equals("ETF", StringComparison.OrdinalIgnoreCase)
            ? "ETF"
            : dto.Type.Equals("MutualFund", StringComparison.OrdinalIgnoreCase) ? "MutualFund" : "Stock";
        value.Exchange = Clean(dto.Exchange);
        value.Mic = Clean(dto.Mic)?.ToUpperInvariant();
        value.Country = Clean(dto.Country);
        value.Currency = dto.Currency.Trim().ToUpperInvariant();
        value.ProviderSymbol = dto.IsCustom ? null : Clean(dto.ProviderSymbol)?.ToUpperInvariant();
        value.ProviderMic = dto.IsCustom ? null : Clean(dto.ProviderMic)?.ToUpperInvariant();
        value.IsCustom = dto.IsCustom;
        value.IsArchived = dto.IsArchived;
        value.UpdatedAt = DateTime.UtcNow;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
