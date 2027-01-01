using FinancialAppApi.Filters;
using FinancialAppApi.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Controllers;

// What a personal API token is held to on top of the app's own rules: it cannot see the list it is
// adding to, so retries, repeats and near-misses have to be caught and explained here.
public partial class InvestmentsController
{
    private bool IsAgentRequest => HttpContext.Items.ContainsKey(AllowPersonalApiTokenAttribute.TokenIdKey);

    // The app's form never sends a non-positive trade figure; an agent's is rejected rather than
    // read as "not supplied" and derived from the other two.
    private static string? AgentTradeFiguresError(InvestmentTransactionMutationDto dto)
        => InvestmentKinds.CanonicalTransactionType(dto.Type) is ("Buy" or "Sell") &&
           (dto.Units is <= 0 || dto.UnitPrice is <= 0 || dto.CashAmount is <= 0)
            ? "Any supplied units, unit price, or gross amount must be positive."
            : null;

    private static bool MatchesInvestmentRetry(InvestmentTransaction existing, InvestmentTransactionMutationDto dto)
    {
        if (existing.AccountId != dto.AccountId || existing.InstrumentId != dto.InstrumentId ||
            existing.TradeDate != dto.TradeDate || !existing.Type.Equals(dto.Type, StringComparison.OrdinalIgnoreCase) ||
            !SameRecordedAmount(existing.Fees, dto.Fees) || !SameRecordedAmount(existing.Taxes, dto.Taxes))
            return false;

        if (existing.Type == "Split")
            return SameRecordedAmount(existing.SplitFrom, dto.SplitFrom) && SameRecordedAmount(existing.SplitTo, dto.SplitTo);
        if (existing.Type is not ("Buy" or "Sell"))
            return SameRecordedAmount(existing.CashAmount, dto.CashAmount);

        var specified = new[] { dto.Units, dto.UnitPrice, dto.CashAmount }.Count(value => value is > 0);
        return specified >= 2 &&
            (!(dto.Units is > 0) || SameRecordedAmount(existing.Units, dto.Units)) &&
            (!(dto.UnitPrice is > 0) || SameRecordedAmount(existing.UnitPrice, dto.UnitPrice)) &&
            (!(dto.CashAmount is > 0) || SameRecordedAmount(existing.CashAmount, dto.CashAmount));
    }

    private static bool MatchesCashFlowRetry(InvestmentCashFlow existing, CashFlowMutationDto dto)
        => existing.AccountId == dto.AccountId && existing.Date == dto.Date &&
           existing.Type.Equals(dto.Type, StringComparison.OrdinalIgnoreCase) &&
           existing.Currency.Equals(dto.Currency.Trim(), StringComparison.OrdinalIgnoreCase) &&
           SameRecordedAmount(Math.Abs(existing.Amount), dto.Amount) &&
           (existing.Type != "Conversion" ||
            (string.Equals(existing.ToCurrency, dto.ToCurrency?.Trim(), StringComparison.OrdinalIgnoreCase) &&
             SameRecordedAmount(existing.ToAmount, dto.ToAmount)));

    private static bool SameRecordedAmount(decimal? left, decimal? right)
        => (left is decimal stored ? decimal.Round(stored, 10, MidpointRounding.AwayFromZero) : (decimal?)null) ==
           (right is decimal provided ? decimal.Round(provided, 10, MidpointRounding.AwayFromZero) : (decimal?)null);

    /// <summary>
    /// Activity already recorded with the same facts under another id: usually one trade read from
    /// two places, such as the order screen and then the contract note. Charges are left out of the
    /// comparison because the first of those often shows none.
    /// </summary>
    private async Task<InvestmentTransaction?> FindRepeatedTransactionAsync(InvestmentTransaction added)
    {
        var sameDay = await context.InvestmentTransactions.AsNoTracking()
            .Where(value => value.AccountId == added.AccountId && value.InstrumentId == added.InstrumentId &&
                            value.TradeDate == added.TradeDate && value.Type == added.Type)
            .OrderBy(value => value.CreatedAt)
            .ToListAsync(HttpContext.RequestAborted);
        return sameDay.FirstOrDefault(value => added.Type switch
        {
            "Split" => value.SplitFrom * added.SplitTo == value.SplitTo * added.SplitFrom,
            "FeeTax" => (value.CashAmount ?? 0) + value.Fees + value.Taxes == (added.CashAmount ?? 0) + added.Fees + added.Taxes,
            "Dividend" => value.CashAmount == added.CashAmount,
            _ => value.Units == added.Units && Math.Abs((value.CashAmount ?? 0) - (added.CashAmount ?? 0)) <= 0.01m
        });
    }

    private Task<InvestmentCashFlow?> FindRepeatedCashFlowAsync(InvestmentCashFlow added)
        => context.InvestmentCashFlows.AsNoTracking()
            .Where(value => value.AccountId == added.AccountId && value.Date == added.Date && value.Type == added.Type &&
                            value.Currency == added.Currency && value.Amount == added.Amount &&
                            value.ToCurrency == added.ToCurrency && value.ToAmount == added.ToAmount)
            .OrderBy(value => value.CreatedAt)
            .FirstOrDefaultAsync(HttpContext.RequestAborted);

    private ConflictObjectResult PossibleDuplicate(Guid existingId, object existing)
        => Conflict(new
        {
            code = "possible_duplicate",
            message = $"The same activity is already recorded as {existingId}. If this is the same one, do nothing. " +
                      "If it really happened twice, send this again with allowDuplicate set to true.",
            existing
        });

    private static bool IsSameInvestment(InvestmentInstrument existing, InstrumentMutationDto dto)
        => existing.Symbol.Equals(dto.Symbol.Trim(), StringComparison.OrdinalIgnoreCase) &&
           existing.Currency.Equals(dto.Currency.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The saved investment an agent is about to add again. The database only refuses a repeat that
    /// has a provider market, so a custom fund could otherwise be saved twice and its history split.
    /// A market missing on either side counts as the same one; two different markets do not.
    /// </summary>
    private async Task<InvestmentInstrument?> FindSavedInvestmentAsync(InstrumentMutationDto dto)
    {
        if (dto.MarketDataReference is { } reference)
        {
            var providerId = reference.ProviderId.Equals(marketDataProvider.Descriptor.Id, StringComparison.OrdinalIgnoreCase)
                ? marketDataProvider.Descriptor.Id
                : reference.ProviderId;
            var mapped = await context.InvestmentInstrumentMarketMappings.AsNoTracking()
                .Where(value => value.ProviderId == providerId && value.ExternalInstrumentId == reference.ExternalId)
                .Select(value => value.InvestmentInstrument)
                .FirstOrDefaultAsync(HttpContext.RequestAborted);
            if (mapped is not null) return mapped;
        }
        var symbol = dto.Symbol.Trim().ToUpperInvariant();
        var currency = dto.Currency.Trim().ToUpperInvariant();
        var market = (Clean(dto.Mic) ?? Clean(dto.ProviderMic))?.ToUpperInvariant();
        var sameSymbol = await context.InvestmentInstruments.AsNoTracking()
            .Where(value => value.Symbol == symbol && value.Currency == currency)
            .OrderBy(value => value.IsArchived)
            .ToListAsync(HttpContext.RequestAborted);
        return sameSymbol.FirstOrDefault(value =>
            market is null || (value.Mic ?? value.ProviderMic) is not { } savedMarket || savedMarket == market);
    }
}
