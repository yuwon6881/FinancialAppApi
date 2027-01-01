using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Services.SavingsGoals;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services.Accounts;

public enum LedgerAccountMutationStatus
{
    Success,
    NotFound,
    Invalid,
    Conflict,
}

public sealed record LedgerAccountMutation(
    string Id,
    string Name,
    string Bucket,
    string Kind,
    bool IsArchived,
    decimal OpeningAmount = 0m,
    decimal? CreditLimit = null,
    // An absent limit keeps the stored one; a client that predates credit cards must not erase it.
    bool HasCreditLimit = false,
    int? StatementDay = null,
    // Absent keeps the stored statement day, exactly like the limit.
    bool HasStatementDay = false);

public sealed record LedgerAccountMutationResult(
    LedgerAccountMutationStatus Status,
    LedgerAccount? Account = null,
    string? Message = null,
    int ActivityCount = 0);

public sealed record LedgerAccountReconcileTarget(
    string? Id,
    string Name,
    string? Kind,
    bool IsArchived,
    decimal ExpectedCurrent,
    decimal Target,
    string? ExpectedName = null,
    string? ExpectedKind = null,
    bool? ExpectedIsArchived = null,
    decimal? CreditLimit = null,
    bool HasCreditLimit = false);

public sealed record LedgerAccountReconcileRequest(
    string OperationId,
    string Bucket,
    decimal ExpectedBucketTotal,
    IReadOnlyList<LedgerAccountReconcileTarget> Targets,
    string? Description = null,
    decimal? ExpectedCommitted = null);

public sealed record LedgerAccountReconcileTransaction(
    string Id,
    DateTime Date,
    string Description,
    string Category,
    string LedgerCategory,
    decimal Amount,
    string? AccountId,
    string? CounterAccountId,
    bool IsAccountBalanceAdjustment = false,
    string? StabilityReloadIntent = null,
    int? StabilityRepaymentCycles = null);

public sealed record LedgerAccountReconcileResult(
    LedgerAccountMutationStatus Status,
    string? Message = null,
    IReadOnlyList<LedgerAccount>? Accounts = null,
    IReadOnlyList<LedgerAccountReconcileTransaction>? Transactions = null);

public sealed partial class LedgerAccountService
{
    private readonly AppDbContext _context;
    private readonly LedgerAccountBalanceService _balanceService;
    private readonly CycleBalanceService _cycleBalanceService;
    private readonly FinancialClock _clock;
    private readonly ISharedPoolMutationLock _sharedPoolMutationLock;

    public LedgerAccountService(
        AppDbContext context,
        LedgerAccountBalanceService balanceService,
        CycleBalanceService cycleBalanceService,
        FinancialClock? clock = null,
        ISharedPoolMutationLock? sharedPoolMutationLock = null)
    {
        _context = context;
        _balanceService = balanceService;
        _cycleBalanceService = cycleBalanceService;
        _clock = clock ?? FinancialClock.Utc;
        _sharedPoolMutationLock = sharedPoolMutationLock ?? new SharedPoolMutationLock(context);
    }

    public async Task<IReadOnlyList<LedgerAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) =>
        await _context.LedgerAccounts
            .AsNoTracking()
            .OrderBy(account => account.Bucket)
            .ThenBy(account => account.Name)
            .ThenBy(account => account.Id)
            .ToListAsync(cancellationToken);

    public Task<IReadOnlyDictionary<string, decimal>> GetBalancesAsync(
        IReadOnlyCollection<LedgerAccount> accounts,
        CancellationToken cancellationToken = default,
        DateTime? throughExclusive = null) =>
        _balanceService.GetBalancesAsync(accounts, cancellationToken, throughExclusive);

    public Task<IReadOnlyDictionary<string, CardStatement>> GetCardStatementsAsync(
        IReadOnlyCollection<LedgerAccount> accounts,
        CancellationToken cancellationToken = default) =>
        new CardStatementService(_context, _clock).GetStatementsAsync(accounts, cancellationToken);

    public Task<LedgerAccountBalanceSnapshot> GetBalanceSnapshotAsync(
        IReadOnlyCollection<LedgerAccount> accounts,
        DateTime throughExclusive,
        CancellationToken cancellationToken = default,
        int? cycleDay = null,
        bool includeCurrent = true) =>
        _balanceService.GetBalanceSnapshotAsync(accounts, throughExclusive, cancellationToken, cycleDay, includeCurrent);

    public async Task<LedgerAccountMutationResult> CreateAsync(
        LedgerAccountMutation mutation,
        CancellationToken cancellationToken = default)
    {
        var validation = Validate(mutation);
        if (validation is not null) return Invalid(validation);
        var openingAmount = RoundMoney(mutation.OpeningAmount);
        await using var poolLease = openingAmount < 0m
            ? await _sharedPoolMutationLock.AcquireAsync(cancellationToken)
            : null;

        var id = string.IsNullOrWhiteSpace(mutation.Id)
            ? $"acct-{Guid.NewGuid():N}"
            : mutation.Id.Trim();
        var existing = await _context.LedgerAccounts.FirstOrDefaultAsync(account => account.Id == id, cancellationToken);
        if (existing != null)
        {
            var sameShape = string.Equals(existing.Name, mutation.Name.Trim(), StringComparison.Ordinal)
                && string.Equals(existing.Bucket, NormalizeBucket(mutation.Bucket), StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.Kind, LedgerAccountKind.Normalize(mutation.Kind), StringComparison.OrdinalIgnoreCase);
            return sameShape
                ? new LedgerAccountMutationResult(LedgerAccountMutationStatus.Success, existing)
                : Conflict("An account with this id already exists.");
        }
        if (await _context.LedgerAccounts.AnyAsync(
                account => account.Name.ToLower() == mutation.Name.Trim().ToLower(),
                cancellationToken))
            return Conflict("An account with this name already exists.");

        var now = _clock.UtcNow;
        var today = _clock.Today;
        var account = new LedgerAccount
        {
            Id = id,
            Name = mutation.Name.Trim(),
            Bucket = NormalizeBucket(mutation.Bucket),
            Kind = LedgerAccountKind.Normalize(mutation.Kind),
            // Undoing the deletion of a closed account brings it back closed. One that opens with
            // money in it is in use.
            IsArchived = mutation.IsArchived && openingAmount == 0m,
            CreditLimit = LedgerAccountKind.IsCreditCard(mutation.Kind) && mutation.HasCreditLimit
                ? RoundLimit(mutation.CreditLimit)
                : null,
            StatementDay = LedgerAccountKind.IsCreditCard(mutation.Kind) && mutation.HasStatementDay
                ? mutation.StatementDay
                : null,
            CreatedAt = now,
            UpdatedAt = now,
        };

        _context.LedgerAccounts.Add(account);
        if (openingAmount != 0m)
        {
            _context.Transactions.Add(new Transaction
            {
                Id = $"{account.Id}-opening",
                Date = TransactionDate.StartOfDate(today),
                PostedAt = now,
                Description = $"Opening Balance — {account.Name}",
                Category = "Adjustment",
                LedgerCategory = account.Bucket,
                Amount = openingAmount,
                ExcludeFromAutocomplete = true,
                IsAccountBalanceAdjustment = true,
                AccountId = account.Id,
                StabilityReloadIntent = StabilityReloadIntent.NotRequired,
            });
        }

        if (openingAmount == 0m)
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        else
        {
            var (year, month) = CategoryAttributionService.GetCycleYearAndMonthIndexForDate(
                today,
                await GetCycleDayAsync(cancellationToken));
            if (!_context.Database.IsRelational())
            {
                await _context.SaveChangesAsync(cancellationToken);
                await _cycleBalanceService.InvalidateFromAsync(year, month, cancellationToken);
                return new LedgerAccountMutationResult(LedgerAccountMutationStatus.Success, account);
            }
            await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                // Leave pending entities in their original state until the commit succeeds, so the
                // whole write can be replayed together if the transaction fails.
                await _context.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
                await _cycleBalanceService.InvalidateFromAsync(year, month, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                _context.ChangeTracker.AcceptAllChanges();
            });
        }
        return new LedgerAccountMutationResult(LedgerAccountMutationStatus.Success, account);
    }

    public async Task<LedgerAccountMutationResult> UpdateAsync(
        string id,
        LedgerAccountMutation mutation,
        CancellationToken cancellationToken = default,
        LedgerAccountMutation? seen = null)
    {
        var account = await _context.LedgerAccounts.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (account is null) return new(LedgerAccountMutationStatus.NotFound);
        if (seen is not null) mutation = WithChangesMadeElsewhere(mutation, seen, account);
        var validation = Validate(mutation);
        if (validation is not null) return Invalid(validation);
        if (await _context.LedgerAccounts.AnyAsync(
                candidate => candidate.Id != id && candidate.Name.ToLower() == mutation.Name.Trim().ToLower(),
                cancellationToken))
            return Conflict("An account with this name already exists.");

        var nextBucket = NormalizeBucket(mutation.Bucket);
        var activityCount = await _context.Transactions.CountAsync(
            transaction => transaction.AccountId == id || transaction.CounterAccountId == id,
            cancellationToken);
        if (!string.Equals(account.Bucket, nextBucket, StringComparison.OrdinalIgnoreCase) && activityCount > 0)
        {
            return new(
                LedgerAccountMutationStatus.Conflict,
                account,
                "An account with ledger activity cannot move to another bucket.",
                activityCount);
        }

        var oldBucket = account.Bucket;
        var bucketChanged = !string.Equals(oldBucket, nextBucket, StringComparison.OrdinalIgnoreCase);
        var recurringUsesAccount = await _context.RecurringPayments.AnyAsync(
            payment => payment.AccountId == id,
            cancellationToken);
        if (bucketChanged && recurringUsesAccount)
            return Conflict("A recurring payment uses this account. Reassign it before moving the account.");
        if (mutation.IsArchived && !account.IsArchived && await _context.RecurringPayments.AnyAsync(
                    payment => payment.AccountId == id && payment.Active,
                cancellationToken))
            return Conflict("An active recurring payment uses this account. Reassign it before closing the account.");
        if (bucketChanged && !account.IsArchived)
        {
            var hasOtherLiveAccount = await _context.LedgerAccounts.AnyAsync(
                candidate => candidate.Id != id
                    && candidate.Bucket == account.Bucket
                    && !candidate.IsArchived,
                cancellationToken);
            if (!hasOtherLiveAccount)
                return Conflict("Every bucket needs one open account. Add another before moving this one.");
        }
        if (mutation.IsArchived && !account.IsArchived)
        {
            var hasOtherLiveAccount = await _context.LedgerAccounts.AnyAsync(
                candidate => candidate.Id != id
                    && candidate.Bucket == account.Bucket
                    && !candidate.IsArchived,
                cancellationToken);
            if (!hasOtherLiveAccount)
                return Conflict("Every bucket needs one open account. Add another before closing this one.");
            // A balance below zero is owed money (a card) or a shortfall the bucket still counts (an
            // overdrawn non-card); closing the account would hide it either way.
            var closingBalances = await _balanceService.GetBalancesAsync([account], cancellationToken);
            if (closingBalances.GetValueOrDefault(account.Id) <= -0.005m)
                return Conflict(LedgerAccountKind.IsCreditCard(account.Kind)
                    ? "Pay off this card before closing it."
                    : NegativeAccountCloseMessage);
        }
        // Only a card may sit below zero, so a card still owing cannot become another kind.
        if (LedgerAccountKind.IsCreditCard(account.Kind) && !LedgerAccountKind.IsCreditCard(mutation.Kind))
        {
            var balances = await _balanceService.GetBalancesAsync([account], cancellationToken);
            if (balances.GetValueOrDefault(account.Id) < 0m)
                return Invalid(NegativeBalanceMessage);
        }
        account.Name = mutation.Name.Trim();
        account.Bucket = nextBucket;
        account.Kind = LedgerAccountKind.Normalize(mutation.Kind);
        account.IsArchived = mutation.IsArchived;
        if (!LedgerAccountKind.IsCreditCard(account.Kind))
        {
            account.CreditLimit = null;
            account.StatementDay = null;
        }
        else
        {
            if (mutation.HasCreditLimit) account.CreditLimit = RoundLimit(mutation.CreditLimit);
            if (mutation.HasStatementDay) account.StatementDay = mutation.StatementDay;
        }
        account.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);
        return new(LedgerAccountMutationStatus.Success, account);
    }

    public async Task<LedgerAccountMutationResult> DeleteAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var account = await _context.LedgerAccounts.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (account is null) return new(LedgerAccountMutationStatus.NotFound);
        var activityCount = await _context.Transactions.CountAsync(
            transaction => transaction.AccountId == id || transaction.CounterAccountId == id,
            cancellationToken);
        if (activityCount > 0)
        {
            return new(
                LedgerAccountMutationStatus.Conflict,
                account,
                $"This account has {activityCount} ledger transaction{(activityCount == 1 ? "" : "s")}. Archive it instead of deleting it.",
                activityCount);
        }

        if (await _context.RecurringPayments.AnyAsync(payment => payment.AccountId == id, cancellationToken))
            return Conflict("A recurring payment uses this account. Reassign it before deleting the account.");
        if (!account.IsArchived && !await _context.LedgerAccounts.AnyAsync(
                candidate => candidate.Id != id
                    && candidate.Bucket == account.Bucket
                    && !candidate.IsArchived,
                cancellationToken))
            return Conflict("Every bucket needs one open account. Add another before deleting this one.");

        _context.LedgerAccounts.Remove(account);
        await _context.SaveChangesAsync(cancellationToken);
        return new(LedgerAccountMutationStatus.Success, account);
    }

    /// <summary>
    /// The edit as it applies to the account now: what it left as the device had it is taken from the
    /// account, so a limit or a name changed on another device meanwhile is not put back.
    /// </summary>
    private static LedgerAccountMutation WithChangesMadeElsewhere(
        LedgerAccountMutation edit, LedgerAccountMutation seen, LedgerAccount account)
    {
        static bool Same(string? left, string? right) =>
            string.Equals(left?.Trim(), right?.Trim(), StringComparison.Ordinal);
        var keepsLimit = edit.HasCreditLimit && seen.HasCreditLimit && RoundLimit(edit.CreditLimit) == RoundLimit(seen.CreditLimit);
        var keepsDay = edit.HasStatementDay && seen.HasStatementDay && edit.StatementDay == seen.StatementDay;
        return edit with
        {
            Name = Same(edit.Name, seen.Name) ? account.Name : edit.Name,
            Bucket = Same(edit.Bucket, seen.Bucket) ? account.Bucket : edit.Bucket,
            Kind = Same(edit.Kind, seen.Kind) ? account.Kind : edit.Kind,
            IsArchived = edit.IsArchived == seen.IsArchived ? account.IsArchived : edit.IsArchived,
            HasCreditLimit = edit.HasCreditLimit && !keepsLimit,
            HasStatementDay = edit.HasStatementDay && !keepsDay,
        };
    }

    private async Task<int> GetCycleDayAsync(CancellationToken cancellationToken) =>
        (await _context.FinancialSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken))?.CycleDay
        ?? FinancialConstants.DefaultCycleDay;

    private static string? Validate(LedgerAccountMutation mutation)
    {
        if (string.IsNullOrWhiteSpace(mutation.Name) || mutation.Name.Trim().Length > FinancialConstants.MaxNameLength)
            return NameMessage;
        if (!FinancialConstants.BudgetCategories.Contains(mutation.Bucket, StringComparer.OrdinalIgnoreCase))
            return $"Account bucket must be one of: {string.Join(", ", FinancialConstants.BudgetCategories)}.";
        if (!LedgerAccountKind.IsValid(mutation.Kind))
            return $"Account type must be one of: {string.Join(", ", LedgerAccountKind.Values)}.";
        if (!LedgerAccountKind.IsAllowedInBucket(mutation.Kind, mutation.Bucket))
            return CreditCardBucketMessage;
        // A card opens with what is already owed on it, which is a negative balance.
        var isCard = LedgerAccountKind.IsCreditCard(mutation.Kind);
        if (mutation.OpeningAmount > FinancialConstants.MaxMoneyAmount)
            return $"Opening amount cannot exceed {FinancialConstants.MaxMoneyAmountLabel}.";
        if (isCard && mutation.OpeningAmount < -FinancialConstants.MaxMoneyAmount)
            return $"Opening credit card balance cannot be below -{FinancialConstants.MaxMoneyAmountLabel}.";
        if (!isCard && mutation.OpeningAmount < 0m)
            return "Opening amount cannot be negative.";
        return ValidateCreditLimit(mutation.Kind, mutation.CreditLimit, mutation.HasCreditLimit)
            ?? ValidateStatementDay(mutation.Kind, mutation.StatementDay, mutation.HasStatementDay);
    }

    internal static string? ValidateStatementDay(string? kind, int? statementDay, bool hasStatementDay)
    {
        if (!hasStatementDay || statementDay is null) return null;
        if (!LedgerAccountKind.IsCreditCard(kind))
            return "Only a credit card has a statement day.";
        if (statementDay is < 1 or > LedgerAccountKind.MaxStatementDay)
            return "Choose a statement day from 1 to 31.";
        return null;
    }

    private static readonly string NameMessage =
        $"Account name is required and must be {FinancialConstants.MaxNameLength} characters or fewer.";

    internal const string CreditCardBucketMessage =
        "Credit cards can only be added to Essentials or Rewards.";

    internal static string? ValidateCreditLimit(string? kind, decimal? creditLimit, bool hasCreditLimit)
    {
        if (!hasCreditLimit || creditLimit is null) return null;
        if (!LedgerAccountKind.IsCreditCard(kind))
            return "Only a credit card can have a credit limit.";
        if (MoneyRounding.RoundMoney(creditLimit.Value) <= 0m || creditLimit > LedgerAccountKind.MaxCreditLimit)
            return "Enter a credit limit above zero.";
        return null;
    }

    private static decimal? RoundLimit(decimal? value) =>
        value is null ? null : MoneyRounding.RoundMoney(value.Value);

    private static string NormalizeBucket(string value) =>
        FinancialConstants.BudgetCategories.First(bucket => bucket.Equals(value, StringComparison.OrdinalIgnoreCase));

    private static LedgerAccountMutationResult Invalid(string message) =>
        new(LedgerAccountMutationStatus.Invalid, Message: message);

    private static LedgerAccountMutationResult Conflict(string message) =>
        new(LedgerAccountMutationStatus.Conflict, Message: message);
}
