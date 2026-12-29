using System.Globalization;
using System.Text.Json;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.Investments;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class ReceiptScanProcessor
{
    private static readonly string[] ValidReceiptLedgerCategories = ["Essentials", "Growth", "Stability", "Rewards"];

    // Bounds on one split extraction. Anything past these is reported as truncated rather
    // than silently dropped, because the review sheet spreads charges over the kept lines.
    private const int MaxSplitItems = 80;
    private const int MaxSplitCharges = 20;
    // A grouped line of more than this is a misread number, not a stack of plates.
    private const decimal MaxSplitQuantity = 999;

    // Output budgets. Reasoning counts against the same cap as the answer, so a tight cap cut off a
    // hard-to-read receipt partway and failed it with "try again". A split line costs about 40
    // tokens, so 80 lines and 20 charges need room well past the old 2,500. A cap is only a ceiling:
    // a short answer still costs only what it uses.
    private const int ReceiptOutputTokens = 1_000;
    private const int ReceiptSplitOutputTokens = 8_000;
    private const int InvestmentOutputTokens = 2_000;

    // A long itemised receipt takes longer to write out than the 30 seconds a chat reply gets. Every
    // limit stays under the two-minute processing lease, so no second worker claims a job that is
    // still being read.
    private static readonly TimeSpan ReceiptReadTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReceiptSplitReadTimeout = TimeSpan.FromSeconds(100);

    private const string ScanSystemInstruction = @"Extract one receipt or invoice for a personal finance app.
Rules:
- description: use the merchant/store name if visible; otherwise describe the purchase type
- amount: extract the final TOTAL amount (after tax/tip if applicable); return as a plain, non-negative number
- currency: the ISO 4217 code of the currency the total is printed in, from the code or symbol shown (RM means MYR, S$ means SGD); null when the receipt shows none or the symbol could be several currencies
- date: only return a date if you can clearly read it on the receipt; otherwise null
- category: pick the single most fitting category from the available list. Do not invent a category.
- ledgerCategory: pick the single most fitting ledger category (Essentials is typically for food/transport/bills, Rewards for entertainment/shopping, Growth for investments/education, Stability for savings/insurance). A receipt is always spending, so never return Income.
- If critical text is unclear, return the best supported value with low confidence; never invent receipt details.";

    private const string ReceiptSplitScanSystemInstruction = @"Extract the visible structure of one receipt for a personal expense-share calculator.
Rules:
- Extract every visible purchasable line into items. Quantity is a whole-item count; use 1 for weighted items or when the line is not grouped.
- Do not include subtotal, total, tender, tax, service, tip, discount, or rounding rows as items.
- unitPrice and lineTotal must be non-negative. Return null when not visibly supported or directly derivable.
- Extract every receipt-level tax, service charge, tip, discount, rounding, and other adjustment into charges.
- amount is the printed absolute amount. ratePercent is the printed percentage as a number such as 10 for 10%.
- operation is add for added charges, subtract for discounts/negative adjustments, and included when already included in item prices.
- basis is runningTotal only when the receipt clearly applies the percentage after an earlier charge; otherwise subtotal.
- sequence follows the printed calculation order.
- eligibleItemIndexes contains zero-based item indexes only when the receipt clearly limits a charge to particular items; otherwise return an empty array to mean all items.
- subtotal and total are printed receipt values, not values you calculate.
- truncated is true when visible lines could not all be extracted. Add short warnings for unclear or ambiguous content.
- fieldConfidence reports confidence separately for merchant, date, currency, subtotal, and total.
- Never invent an item, amount, rate, charge rule, date, or currency. Use low confidence and null values for unclear fields.";

    /// <summary>
    /// The category names a scanned receipt may be filed under. Every scan is spending, and the
    /// transaction form only offers outflow-capable categories, so handing the model an
    /// inflow-only name gives it an option the review form then silently replaces with Other —
    /// losing what it actually read. Mirrors the flow filter in CategorySuggestionService.
    /// </summary>
    private async Task<List<string>> LoadSpendingCategoryNamesAsync(CancellationToken cancellationToken) =>
        (await _categoryService.GetCategoriesAsync(cancellationToken))
            .Where(category => !TransactionCategoryService.IsReservedName(category.Name))
            .Where(category => CategoryFlowType.Normalize(category.Type) != CategoryFlowType.Inflow)
            .Select(category => category.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name)
            .ToList();

    private async Task<ScanOutcome> ScanReceiptImageAsync(
        string base64Image,
        string mimeType,
        CancellationToken cancellationToken)
    {
        if (!_aiClient.IsConfigured)
        {
            return ScanOutcome.Failed("Receipt scanning is not configured for this app.");
        }

        var categories = await LoadSpendingCategoryNamesAsync(cancellationToken);
        if (categories.Count == 0)
        {
            return ScanOutcome.Failed("No spending categories are configured.");
        }

        var content = $"Available categories JSON array: {JsonSerializer.Serialize(categories)}";

        string text;
        try
        {
            text = await _aiClient.GenerateTextAsync(
                [AiPart.FromImage(mimeType, base64Image), AiPart.FromText(content)],
                new AiGenerationOptions(
                    Feature: "receipt-ocr",
                    Temperature: 0,
                    MaxOutputTokens: ReceiptOutputTokens,
                    SystemInstruction: ScanSystemInstruction,
                    OutputJsonSchema: AiResponseSchemas.Receipt(categories),
                    ThinkingLevel: "low",
                    ModelConfigurationKey: "OpenAiModels:ReceiptOcr",
                    Timeout: ReceiptReadTimeout),
                cancellationToken);
        }
        catch (AiClientException ex)
        {
            return ScanOutcome.Failed(ex.Message, ex.IsTransient);
        }

        using var resultDoc = JsonDocument.Parse(text);
        var root = resultDoc.RootElement;

        string description = root.TryGetProperty("description", out var descProp) ? (descProp.GetString() ?? "").Trim() : "";
        if (description.Length > 120) description = description[..120].Trim();
        decimal? amount = null;
        if (root.TryGetProperty("amount", out var amtProp) && amtProp.ValueKind == JsonValueKind.Number &&
            amtProp.TryGetDecimal(out var readAmount))
        {
            amount = PlausibleMoney(Math.Abs(readAmount));
        }

        var date = root.TryGetProperty("date", out var dateProp) && dateProp.ValueKind == JsonValueKind.String
            ? PlausibleScanDate(dateProp.GetString())
            : null;
        var rawCategory = root.TryGetProperty("category", out var catProp) ? catProp.GetString() : null;
        string category = categories.FirstOrDefault(c => string.Equals(c, rawCategory, StringComparison.OrdinalIgnoreCase))
            ?? categories.FirstOrDefault(c => string.Equals(c, "Other", StringComparison.OrdinalIgnoreCase))
            ?? categories[0];
        var rawLedgerCategory = root.TryGetProperty("ledgerCategory", out var lcProp) ? lcProp.GetString() : null;
        string ledgerCategory = ValidReceiptLedgerCategories.FirstOrDefault(c => string.Equals(c, rawLedgerCategory, StringComparison.OrdinalIgnoreCase))
            ?? "Essentials";
        double confidence = root.TryGetProperty("confidence", out var confProp) && confProp.ValueKind == JsonValueKind.Number
            ? Math.Clamp(confProp.GetDouble(), 0, 1)
            : 0.5;
        if (string.IsNullOrWhiteSpace(description) && amount == null)
        {
            return ScanOutcome.Failed("Could not read a merchant or total from the receipt. Please try a clearer photo.");
        }

        var currency = root.TryGetProperty("currency", out var currencyProp) && currencyProp.ValueKind == JsonValueKind.String
            ? NormalizeScanCurrency(currencyProp.GetString())
            : null;

        return ScanOutcome.Ok(new ReceiptScanResult(description, amount, date, category, ledgerCategory, "outflow", confidence, currency));
    }

    private async Task<ScanOutcome> ScanReceiptSplitImageAsync(
        string base64Image,
        string mimeType,
        CancellationToken cancellationToken)
    {
        if (!_aiClient.IsConfigured)
            return ScanOutcome.Failed("Receipt splitting is not configured for this app.");

        var categories = await LoadSpendingCategoryNamesAsync(cancellationToken);
        if (categories.Count == 0)
            return ScanOutcome.Failed("No spending categories are configured.");

        string text;
        try
        {
            text = await _aiClient.GenerateTextAsync(
                [
                    AiPart.FromImage(mimeType, base64Image),
                    AiPart.FromText($"Available categories JSON array: {JsonSerializer.Serialize(categories)}")
                ],
                new AiGenerationOptions(
                    Feature: "receipt-split-ocr",
                    Temperature: 0,
                    MaxOutputTokens: ReceiptSplitOutputTokens,
                    SystemInstruction: ReceiptSplitScanSystemInstruction,
                    OutputJsonSchema: AiResponseSchemas.ReceiptSplit(categories),
                    ThinkingLevel: "low",
                    ModelConfigurationKey: "OpenAiModels:ReceiptOcr",
                    Timeout: ReceiptSplitReadTimeout),
                cancellationToken);
        }
        catch (AiClientException ex)
        {
            return ScanOutcome.Failed(ex.Message, ex.IsTransient);
        }

        var result = JsonSerializer.Deserialize<ReceiptSplitScanResult>(text, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        if (result == null)
            return ScanOutcome.Failed("Could not read item details from the receipt. Please try a clearer photo.");

        var description = (result.Description ?? string.Empty).Trim();
        if (description.Length > 120) description = description[..120].Trim();
        var date = PlausibleScanDate(result.Date);
        var category = categories.FirstOrDefault(c =>
                string.Equals(c, result.Category, StringComparison.OrdinalIgnoreCase))
            ?? categories.FirstOrDefault(c => string.Equals(c, "Other", StringComparison.OrdinalIgnoreCase))
            ?? categories[0];
        var ledgerCategory = ValidReceiptLedgerCategories.FirstOrDefault(c =>
                string.Equals(c, result.LedgerCategory, StringComparison.OrdinalIgnoreCase))
            ?? "Essentials";
        var rawItems = result.Items ?? [];
        var rawCharges = result.Charges ?? [];
        var items = rawItems
            .Take(MaxSplitItems)
            .Select(item => new ReceiptSplitItem(
                string.IsNullOrWhiteSpace(item.Name) ? "Unclear item" : item.Name.Trim()[..Math.Min(item.Name.Trim().Length, 120)],
                item.Quantity > 0 ? Math.Clamp(decimal.Truncate(item.Quantity), 1, MaxSplitQuantity) : 1,
                PlausibleMoney(item.UnitPrice),
                PlausibleMoney(item.LineTotal),
                Math.Clamp(item.Confidence, 0, 1)))
            .ToList();
        // A charge that named specific items but whose whole scope fell outside the kept items
        // is reported as covering everything, which would quietly move it onto the wrong lines.
        var chargeScopeLost = false;
        var charges = rawCharges
            .Take(MaxSplitCharges)
            .Select((charge, index) =>
            {
                var eligible = (charge.EligibleItemIndexes ?? [])
                    .Where(itemIndex => itemIndex >= 0 && itemIndex < items.Count)
                    .Distinct()
                    .ToList();
                if (eligible.Count == 0 && (charge.EligibleItemIndexes?.Count ?? 0) > 0) chargeScopeLost = true;
                return new ReceiptSplitCharge(
                    string.IsNullOrWhiteSpace(charge.Label) ? "Other charge" : charge.Label.Trim()[..Math.Min(charge.Label.Trim().Length, 80)],
                    charge.Kind is "tax" or "service" or "tip" or "discount" or "rounding" or "other"
                        ? charge.Kind : "other",
                    charge.Operation is "add" or "subtract" or "included"
                        ? charge.Operation : charge.Kind == "discount" ? "subtract" : "add",
                    charge.Basis == "runningTotal" ? "runningTotal" : "subtotal",
                    PlausibleMoney(charge.Amount),
                    // No tax, charge or discount on a receipt runs past the whole bill.
                    charge.RatePercent is >= 0 and <= 100 ? charge.RatePercent : null,
                    charge.Sequence >= 0 ? charge.Sequence : index,
                    eligible,
                    Math.Clamp(charge.Confidence, 0, 1));
            })
            .OrderBy(charge => charge.Sequence)
            .ToList();
        var warnings = (result.Warnings ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Take(10)
            .ToList();
        var fieldConfidence = result.FieldConfidence ?? new ReceiptSplitFieldConfidence(0, 0, 0, 0, 0);

        // Capping the extraction is a form of truncation: without saying so the review sheet
        // would present a partial receipt as a complete one.
        var itemsDropped = rawItems.Count > items.Count;
        var chargesDropped = rawCharges.Count > charges.Count;
        var truncated = result.Truncated || itemsDropped || chargesDropped;
        if (itemsDropped)
            warnings.Add($"Only the first {items.Count} lines were kept. Check for missing items before calculating your share.");
        if (chargesDropped)
            warnings.Add($"Only the first {charges.Count} receipt charges were kept.");
        if (chargeScopeLost)
            warnings.Add("A charge listed items that could not be matched, so it is spread over every line. Check it before calculating your share.");
        if (items.Count == 0)
            warnings.Add("No line items were confidently extracted. Add them manually before calculating your share.");
        if (string.IsNullOrWhiteSpace(description) && items.Count == 0 && result.Total == null)
            return ScanOutcome.Failed("Could not read item details from the receipt. Please try a clearer photo.");

        return ScanOutcome.Ok(result with
        {
            Description = description,
            Date = date,
            Currency = NormalizeScanCurrency(result.Currency),
            Subtotal = PlausibleMoney(result.Subtotal),
            Total = PlausibleMoney(result.Total),
            Category = category,
            LedgerCategory = ledgerCategory,
            Items = items,
            Charges = charges,
            Truncated = truncated,
            FieldConfidence = new ReceiptSplitFieldConfidence(
                Math.Clamp(fieldConfidence.Description, 0, 1),
                Math.Clamp(fieldConfidence.Date, 0, 1),
                Math.Clamp(fieldConfidence.Currency, 0, 1),
                Math.Clamp(fieldConfidence.Subtotal, 0, 1),
                Math.Clamp(fieldConfidence.Total, 0, 1)),
            Warnings = warnings,
            Confidence = Math.Clamp(result.Confidence, 0, 1)
        });
    }

    private const string InvestmentScanSystemInstruction = @"Extract one investment activity or cash movement from a broker confirmation, statement, or screenshot.
Only these activity types are supported: Buy, Sell, Dividend, FeeTax, Deposit, Withdrawal, Conversion.
Rules:
- Choose an accountId or instrumentId only from the supplied options and only when the image clearly supports the match. Never pick the nearest option.
- symbol, instrumentName and accountName are what the image prints for the investment and for the broker or account, whether or not they match an option.
- activityCount is how many separate activities the image shows. When there are several, extract the most prominent one only and never add amounts of different activities together.
- Use FeeTax for a standalone broker fee or tax charge, not fees/taxes attached to a buy, sell, or dividend.
- Use Deposit or Withdrawal for money moved into or out of the broker account.
- Use Conversion only for an exchange between two currencies; currency/cashAmount are the source leg and toCurrency/toAmount are the destination leg.
- cashAmount is the positive gross trade amount, gross dividend, standalone charge, deposit, withdrawal, or source conversion amount.
- For Buy, Sell, and Dividend, inspect the whole confirmation for attached costs. Put commissions, platform fees, and other broker fees in fees; put stamp duty, withholding tax, and other taxes in taxes. Do not fold them into cashAmount.
- netAmount is the printed total that left or reached the cash balance after those costs, such as Total Amount, Net Amount or Amount Credited. A printed total is netAmount, not cashAmount, whenever costs are shown.
- currency is the currency the amounts are printed in. If the image shows the trade in two currencies, use the figures in the investment's own currency.
- fees and taxes are separate non-negative amounts; use 0 only when the image clearly shows none, otherwise null.
- Return null for every field that is unclear, absent, or not applicable. Never guess.
- For dropdown fields, choose the single most confident supported option; otherwise return null.
- tradeDate is the date the order was executed, never the settlement date. For a dividend use the payment date, not the ex-date or record date.
- Dates must be YYYY-MM-DD and must be visibly supported by the image. When day and month could be read either way round, decide from the other dates, the language and the market shown; set dateUnclear to true if that does not settle it, or if the year is not shown.";

    private async Task<ScanOutcome> ScanInvestmentImageAsync(
        string base64Image,
        string mimeType,
        CancellationToken cancellationToken)
    {
        if (!_aiClient.IsConfigured)
            return ScanOutcome.Failed("Investment scanning is not configured for this app.");

        var accounts = await _context.InvestmentAccounts.AsNoTracking()
            .Where(value => !value.IsArchived)
            .OrderBy(value => value.Name)
            .Select(value => new { id = value.Id, name = value.Name, baseCurrency = value.BaseCurrency })
            .ToListAsync(cancellationToken);
        var instruments = await _context.InvestmentInstruments.AsNoTracking()
            .Where(value => !value.IsArchived)
            .OrderBy(value => value.Symbol)
            .Select(value => new
            {
                id = value.Id,
                symbol = value.Symbol,
                name = value.Name,
                currency = value.Currency,
                exchange = value.Exchange
            })
            .ToListAsync(cancellationToken);
        if (accounts.Count == 0)
            return ScanOutcome.Failed("Add an investment account before scanning activity.");

        var context = JsonSerializer.Serialize(new { accounts, instruments });
        string text;
        try
        {
            text = await _aiClient.GenerateTextAsync(
                [AiPart.FromImage(mimeType, base64Image), AiPart.FromText($"Available options JSON: {context}")],
                new AiGenerationOptions(
                    Feature: "investment-ocr",
                    Temperature: 0,
                    MaxOutputTokens: InvestmentOutputTokens,
                    SystemInstruction: InvestmentScanSystemInstruction,
                    OutputJsonSchema: AiResponseSchemas.InvestmentActivityScan,
                    ThinkingLevel: "low",
                    ModelConfigurationKey: "OpenAiModels:ReceiptOcr",
                    Timeout: ReceiptReadTimeout),
                cancellationToken);
        }
        catch (AiClientException ex)
        {
            return ScanOutcome.Failed(ex.Message, ex.IsTransient);
        }

        using var resultDoc = JsonDocument.Parse(text);
        var root = resultDoc.RootElement;
        string? ReadString(string name) =>
            root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
        decimal? ReadNonNegative(string name, bool positive = false)
        {
            if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
                return null;
            // A misread run of digits can be a number no amount can hold; that is unreadable, not a crash.
            if (!property.TryGetDecimal(out var value) || value > FinancialConstants.MaxInvestmentAmount) return null;
            return positive ? value > 0 ? value : null : value >= 0 ? value : null;
        }

        var rawType = ReadString("type");
        // A scan reads no split ratio, so a split is entered by hand rather than half-filled here.
        var supportedTypes = InvestmentKinds.TransactionTypes.Where(value => value != "Split")
            .Concat(["Deposit", "Withdrawal", "Conversion"]);
        var type = supportedTypes.FirstOrDefault(value =>
            string.Equals(value, rawType, StringComparison.OrdinalIgnoreCase));
        Guid? accountId = Guid.TryParse(ReadString("accountId"), out var parsedAccount) &&
            accounts.Any(value => value.id == parsedAccount) ? parsedAccount : null;
        Guid? instrumentId = Guid.TryParse(ReadString("instrumentId"), out var parsedInstrument) &&
            instruments.Any(value => value.id == parsedInstrument) ? parsedInstrument : null;
        string? tradeDate = null;
        if (DateOnly.TryParseExact(ReadString("tradeDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsedDate) &&
            parsedDate <= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)))
        {
            tradeDate = parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        var confidence = root.TryGetProperty("confidence", out var confidenceProperty) &&
            confidenceProperty.ValueKind == JsonValueKind.Number
                ? Math.Clamp(confidenceProperty.GetDouble(), 0, 1)
                : 0.5;
        string? ReadLabel(string name, int length)
        {
            var value = ReadString(name)?.Trim();
            return string.IsNullOrEmpty(value) ? null : value[..Math.Min(value.Length, length)];
        }

        var (figures, figureChecks) = InvestmentScanReview.Reconcile(type, new InvestmentScanFigures(
            ReadNonNegative("units", positive: true),
            ReadNonNegative("unitPrice", positive: true),
            ReadNonNegative("cashAmount", positive: true),
            ReadNonNegative("fees"),
            ReadNonNegative("taxes"),
            ReadNonNegative("netAmount", positive: true)));
        var symbol = ReadLabel("symbol", 32);
        var checks = figureChecks.ToList();
        var currency = ReadString("currency")?.Trim().ToUpperInvariant();
        var toCurrency = ReadString("toCurrency")?.Trim().ToUpperInvariant();
        var toAmount = ReadNonNegative("toAmount", positive: true);
        // The cash form's currency pickers are backed by CurrencyCatalog, and the API rejects
        // anything outside it. A merely three-letter code the model read off a statement would
        // land in the dropdown as an option that does not exist and cannot be saved.
        if (!CurrencyCatalog.Contains(currency)) currency = null;
        if (!CurrencyCatalog.Contains(toCurrency)) toCurrency = null;
        var belongsToInvestment = type is not ("Deposit" or "Withdrawal" or "Conversion");
        if (belongsToInvestment)
        {
            // The printed code is firmer evidence than the model's choice from the list.
            instrumentId = InvestmentScanReview.MatchSymbol(symbol, currency,
                instruments.Select(value => (value.id, value.symbol, value.currency)).ToList()) ?? instrumentId;
            var tradedIn = instruments.FirstOrDefault(value => value.id == instrumentId)?.currency;
            if (tradedIn is not null && currency is not null && tradedIn != currency)
                checks.Add(InvestmentScanCheck.CurrencyDiffers);
        }
        if (tradeDate is not null && root.TryGetProperty("dateUnclear", out var unclear) && unclear.ValueKind == JsonValueKind.True)
            checks.Add(InvestmentScanCheck.DateUnclear);
        var activityCount = root.TryGetProperty("activityCount", out var countProperty) &&
            countProperty.ValueKind == JsonValueKind.Number
                ? (int)Math.Clamp(countProperty.GetDouble(), 1, 999)
                : 1;
        if (activityCount > 1) checks.Add(InvestmentScanCheck.SeveralActivities);

        var result = new InvestmentActivityScanResult(
            type,
            accountId,
            instrumentId,
            tradeDate,
            figures.Units,
            figures.UnitPrice,
            figures.Gross,
            figures.Fees,
            figures.Taxes,
            currency,
            toCurrency,
            toAmount,
            confidence,
            symbol,
            ReadLabel("instrumentName", 200),
            ReadLabel("accountName", 120),
            activityCount,
            checks);
        if (result.Type is null && result.AccountId is null && result.InstrumentId is null &&
            result.TradeDate is null && result.Units is null && result.UnitPrice is null &&
            result.CashAmount is null && result.Fees is null && result.Taxes is null &&
            result.Currency is null && result.ToCurrency is null && result.ToAmount is null)
        {
            return ScanOutcome.Failed("Could not identify investment activity in this image. Please try a clearer image.");
        }

        return ScanOutcome.Ok(result);
    }

    /// <summary>
    /// A figure the app could save. A misread reference or card number can come back as a number
    /// no amount column holds, and filling the form with it only failed later, at Save.
    /// </summary>
    private static decimal? PlausibleMoney(decimal? value) =>
        value is >= 0 and <= FinancialConstants.MaxMoneyAmount ? value : null;

    /// <summary>
    /// A printed date that has already happened. A misread year (2062 for 2026) used to fill the
    /// form with a future date that nothing on screen called out. A day ahead is allowed for time
    /// zones, the same as an investment scan.
    /// </summary>
    private static string? PlausibleScanDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) &&
        parsed <= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1))
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// The printed currency as an ISO code the app knows, or null. Ringgit is usually printed "RM",
    /// and a sheet that compared that to MYR warned about a foreign receipt that was not foreign.
    /// A bare "$" could be several currencies, so it is left unread rather than guessed.
    /// </summary>
    private static string? NormalizeScanCurrency(string? value)
    {
        var code = value?.Trim().ToUpperInvariant();
        if (code is "RM" or "MYR" or "RINGGIT") return "MYR";
        if (code is "S$" or "SG$") return "SGD";
        return CurrencyCatalog.Contains(code) ? code : null;
    }

    /// <summary>What one scan came to: the parsed result, or why it failed.</summary>
    /// <param name="Result">The parsed scan, when it worked.</param>
    /// <param name="ErrorMessage">Why it failed, in words the app shows.</param>
    /// <param name="Transient">The AI provider was busy or out of reach, so the same image can be read later.</param>
    private sealed record ScanOutcome(object? Result, string? ErrorMessage, bool Transient = false)
    {
        public static ScanOutcome Ok(object result) => new(result, null);
        public static ScanOutcome Failed(string message, bool transient = false) => new(null, message, transient);
    }
}
