using Microsoft.AspNetCore.Mvc;
using FinancialAppApi.Database;
using FinancialAppApi.Models;
using FinancialAppApi.Filters;
using FinancialAppApi.Services;
using FinancialAppApi.Contracts;

namespace FinancialAppApi.Controllers;

[ApiController]
[Route("api/recurring-payments")]
[AuthorizeToken]
[RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.Recurring, RefreshSliceNames.Loans)]
public class RecurringPaymentsController : ControllerBase
{
    private readonly RecurringPaymentService _recurringPaymentService;
    private readonly RecurringPaymentPayEarlyService _payEarlyService;
    private readonly RecurringOccurrenceSettlementService? _settlementService;

    public RecurringPaymentsController(
        RecurringPaymentService recurringPaymentService,
        RecurringPaymentPayEarlyService payEarlyService,
        RecurringOccurrenceSettlementService? settlementService = null)
    {
        _recurringPaymentService = recurringPaymentService;
        _payEarlyService = payEarlyService;
        _settlementService = settlementService;
    }

    // GET: api/recurring-payments
    [HttpGet]
    [AllowPersonalApiToken]
    public async Task<ActionResult<IEnumerable<RecurringPaymentDto>>> GetRecurringPayments()
    {
        return Ok(await BuildRecurringPaymentDtosAsync(
            _recurringPaymentService, _payEarlyService, HttpContext.RequestAborted));
    }

    // Shared with BootstrapController so the composite boot payload cannot drift from what
    // this endpoint returns. Kept here, next to the mapper it uses.
    internal static async Task<List<RecurringPaymentDto>> BuildRecurringPaymentDtosAsync(
        RecurringPaymentService recurringPaymentService,
        RecurringPaymentPayEarlyService payEarlyService,
        CancellationToken cancellationToken)
    {
        var list = await recurringPaymentService.GetRecurringPaymentsAsync(cancellationToken);
        var nextUnpaid = await payEarlyService.GetNextUnpaidRowsAsync(list, cancellationToken);
        var recent = list.Any(x => x.AmountMode != RecurringPaymentAmountMode.Fixed)
            ? await recurringPaymentService.RecentAsync(cancellationToken) : null;
        var result = new List<RecurringPaymentDto>(list.Count);
        foreach (var payment in list)
        {
            var dto = MapToDto(payment);
            if (nextUnpaid.TryGetValue(payment.Id, out var occurrence))
            {
                dto.NextDueDate = occurrence.OccurrenceDate.ToString("yyyy-MM-dd");
                if (payment.LinkedLoanId != null && occurrence.ScheduledAmount is { } amount && amount != Math.Abs(payment.Amount))
                    dto.NextScheduledAmount = ObfuscationHelper.Obfuscate(amount);
            }
            if (payment.AmountMode != RecurringPaymentAmountMode.Fixed)
                dto.RecentBills = recent![payment.Id]
                    .ToDictionary(x => x.Date.ToString("yyyy-MM-dd"), x => ObfuscationHelper.Obfuscate(x.Amount));
            result.Add(dto);
        }
        return result;
    }

    // POST: api/recurring-payments
    [HttpPost]
    public async Task<ActionResult<RecurringPaymentDto>> PostRecurringPayment(RecurringPaymentDto dto)
    {
        if (!TryNormalizeFrequency(dto.Frequency, out var frequency))
        {
            return BadRequest(new { message = "Frequency must be Monthly or Annually." });
        }
        if (!ObfuscationHelper.TryDeobfuscate(dto.Amount, out var decodedAmount) || decodedAmount == 0m)
        {
            return BadRequest(new { message = "Amount must be a valid non-zero value." });
        }
        if (!RecurringPaymentAmountMode.IsSupported(dto.AmountMode))
            return BadRequest(new { message = "Choose a supported billing amount." });
        var roundedAmount = Math.Round(decodedAmount, 2, MidpointRounding.AwayFromZero);
        if (Math.Abs(roundedAmount) > FinancialConstants.MaxMoneyAmount)
        {
            return BadRequest(new { message = $"Amount cannot exceed {FinancialConstants.MaxMoneyAmountLabel}." });
        }
        if (!TryNormalizePaymentMode(dto.PaymentMode, out var paymentMode))
        {
            return BadRequest(new { message = "Payment mode must be AutoDeduct or Manual." });
        }

        var payment = new RecurringPayment
        {
            Id = string.IsNullOrWhiteSpace(dto.Id) ? $"rec-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}" : dto.Id,
            Name = dto.Name,
            AmountMode = dto.AmountMode,
            Amount = roundedAmount,
            Frequency = frequency,
            Category = dto.Category,
            LedgerCategory = dto.LedgerCategory,
            AccountId = dto.AccountId ?? string.Empty,
            NextDueDate = dto.NextDueDate,
            DueDate = dto.DueDate,
            StartDate = dto.StartDate,
            Active = dto.Active,
            EndDate = dto.EndDate,
            PaymentMode = paymentMode
        };

        var result = await _recurringPaymentService.CreateRecurringPaymentAsync(payment, HttpContext.RequestAborted);
        if (result.Status is CreateRecurringPaymentStatus.InvalidCategory or CreateRecurringPaymentStatus.InvalidAccount)
        {
            return BadRequest(new { code = result.Code, message = result.Message, missingBuckets = result.MissingBuckets });
        }
        if (result.Status == CreateRecurringPaymentStatus.Existing)
        {
            return Ok(MapToDto(result.Payment!, result.LinkedLoanId, result.LinkedLoanName));
        }

        return CreatedAtAction(nameof(GetRecurringPayments), new { id = payment.Id }, MapToDto(payment));
    }

    // PUT: api/recurring-payments/{id}/toggle
    [HttpPut("{id}/toggle")]
    public async Task<IActionResult> ToggleActive(string id, [FromBody] ToggleActiveDto? dto = null)
    {
        var result = await _recurringPaymentService.ToggleActiveAsync(id, dto?.Active, HttpContext.RequestAborted);
        if (result.Status == ToggleRecurringPaymentStatus.NotFound)
        {
            return NotFound();
        }
        if (result.Status == ToggleRecurringPaymentStatus.HasPartialPayments)
            return Conflict(new { message = result.Message });
        if (result.Status == ToggleRecurringPaymentStatus.InvalidAccount)
            return BadRequest(new { code = result.Code, message = result.Message, missingBuckets = result.MissingBuckets });

        return Ok(MapToDto(result.Payment!, result.LinkedLoanId, result.LinkedLoanName));
    }

    // PUT: api/recurring-payments/{id}
    [HttpPut("{id}")]
    public async Task<IActionResult> PutRecurringPayment(string id, RecurringPaymentDto dto)
    {
        if (id != dto.Id)
        {
            return BadRequest("ID mismatch");
        }

        if (!TryNormalizeFrequency(dto.Frequency, out var frequency))
        {
            return BadRequest(new { message = "Frequency must be Monthly or Annually." });
        }
        if (!ObfuscationHelper.TryDeobfuscate(dto.Amount, out var decodedAmount) || decodedAmount == 0m)
        {
            return BadRequest(new { message = "Amount must be a valid non-zero value." });
        }
        if (!RecurringPaymentAmountMode.IsSupported(dto.AmountMode))
            return BadRequest(new { message = "Choose a supported billing amount." });
        var roundedAmount = Math.Round(decodedAmount, 2, MidpointRounding.AwayFromZero);
        if (Math.Abs(roundedAmount) > FinancialConstants.MaxMoneyAmount)
        {
            return BadRequest(new { message = $"Amount cannot exceed {FinancialConstants.MaxMoneyAmountLabel}." });
        }
        if (!TryNormalizePaymentMode(dto.PaymentMode, out var paymentMode))
        {
            return BadRequest(new { message = "Payment mode must be AutoDeduct or Manual." });
        }

        var updated = new RecurringPayment
        {
            Id = dto.Id,
            Name = dto.Name,
            AmountMode = dto.AmountMode,
            Amount = roundedAmount,
            Frequency = frequency,
            Category = dto.Category,
            LedgerCategory = dto.LedgerCategory,
            AccountId = dto.AccountId ?? string.Empty,
            NextDueDate = dto.NextDueDate,
            DueDate = dto.DueDate,
            StartDate = dto.StartDate,
            EndDate = dto.EndDate,
            Active = dto.Active,
            PaymentMode = paymentMode
        };

        var result = await _recurringPaymentService.UpdateRecurringPaymentAsync(id, updated, HttpContext.RequestAborted);
        if (result.Status == UpdateRecurringPaymentStatus.NotFound)
        {
            return NotFound();
        }
        if (result.Status == UpdateRecurringPaymentStatus.HasPartialPayments)
            return Conflict(new { message = result.Message });
        if (result.Status is UpdateRecurringPaymentStatus.InvalidCategory
            or UpdateRecurringPaymentStatus.InvalidLoanTerm
            or UpdateRecurringPaymentStatus.InvalidAccount)
        {
            return BadRequest(new { code = result.Code, message = result.Message, missingBuckets = result.MissingBuckets });
        }

        return Ok(MapToDto(result.Payment!, result.LinkedLoanId, result.LinkedLoanName));
    }

    // DELETE: api/recurring-payments/{id}
    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteRecurringPayment(string id)
    {
        var result = await _recurringPaymentService.DeleteRecurringPaymentAsync(id, HttpContext.RequestAborted);
        if (result.Status == DeleteRecurringPaymentStatus.NotFound)
        {
            return NotFound();
        }
        if (result.Status == DeleteRecurringPaymentStatus.HasPartialPayments)
            return Conflict(new { message = result.Message });
        if (result.Status == DeleteRecurringPaymentStatus.LinkedToLoan)
        {
            var message = result.LoanName == null
                ? "This recurring bill is linked to a loan and cannot be deleted."
                : $"This recurring bill is linked to {result.LoanName} and cannot be deleted.";
            return Conflict(new { message });
        }

        return NoContent();
    }

    // PUT: api/recurring-payments/{id}/reminder
    [HttpPut("{id}/reminder")]
    [RefreshSlices(RefreshSliceNames.Recurring)]
    public async Task<IActionResult> PutReminder(string id, RecurringPaymentReminderDto dto)
    {
        var result = await _recurringPaymentService.UpdateReminderAsync(
            id, dto.Enabled, dto.Mode, dto.LeadDays, HttpContext.RequestAborted);

        if (result.Status == UpdateReminderStatus.NotFound)
        {
            return NotFound();
        }
        if (result.Status is UpdateReminderStatus.InvalidMode or UpdateReminderStatus.InvalidLeadDays)
        {
            return BadRequest(new { message = result.Message });
        }

        var payment = result.Payment!;
        return Ok(new RecurringPaymentReminderDto
        {
            Enabled = payment.PushReminderEnabled,
            Mode = payment.PushReminderMode,
            LeadDays = payment.PushReminderLeadDays
        });
    }

    // POST: api/recurring-payments/{id}/pay-early
    [HttpPost("{id}/pay-early")]
    [RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.Recurring, RefreshSliceNames.Loans)]
    public async Task<IActionResult> PostPayEarly(string id, PayEarlyRequestDto dto)
    {
        if (!DateOnly.TryParseExact(dto.OccurrenceDate, "yyyy-MM-dd", out var occurrenceDate))
        {
            return BadRequest(new { message = "occurrenceDate must use yyyy-MM-dd format." });
        }

        var result = await _payEarlyService.PayEarlyAsync(
            id,
            occurrenceDate,
            HttpContext.RequestAborted,
            dto.ClientKey,
            accountId: dto.AccountId);

        return result.Status switch
        {
            PayEarlyStatus.PaymentNotFound => NotFound(),
            PayEarlyStatus.PaymentInactive => BadRequest(new { message = result.Message }),
            PayEarlyStatus.AutomaticPayment => BadRequest(new { message = result.Message }),
            PayEarlyStatus.NoUpcomingOccurrence => BadRequest(new { message = result.Message }),
            PayEarlyStatus.InvalidAccount => BadRequest(new { code = result.Code, message = result.Message, missingBuckets = result.MissingBuckets }),
            PayEarlyStatus.Conflict => Conflict(new { message = result.Message }),
            _ => Ok(new
            {
                transaction = TransactionsController.MapToDto(result.Transaction!),
                settledOccurrenceDate = result.SettledOccurrenceDate!.Value.ToString("yyyy-MM-dd"),
                nextOccurrenceDate = result.NextOccurrenceDate?.ToString("yyyy-MM-dd")
            })
        };
    }

    [HttpPost("{id}/occurrences/{occurrenceDate}/settle")]
    [RefreshSlices(RefreshSliceNames.Core, RefreshSliceNames.Recurring, RefreshSliceNames.Loans)]
    public async Task<IActionResult> PostSettlement(
        string id,
        string occurrenceDate,
        RecurringOccurrenceSettlementDto dto)
    {
        if (_settlementService == null) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (!DateOnly.TryParseExact(occurrenceDate, "yyyy-MM-dd", out var parsedOccurrence))
        {
            return BadRequest(new { message = "occurrenceDate must use yyyy-MM-dd format." });
        }
        DateOnly? paidDate = null;
        if (!string.IsNullOrWhiteSpace(dto.PaidDate))
        {
            if (!DateOnly.TryParseExact(dto.PaidDate, "yyyy-MM-dd", out var parsedPaidDate))
            {
                return BadRequest(new { message = "paidDate must use yyyy-MM-dd format." });
            }
            paidDate = parsedPaidDate;
        }

        decimal? requestedAmount = null;
        if (!string.IsNullOrWhiteSpace(dto.Amount))
        {
            if (!ObfuscationHelper.TryDeobfuscate(dto.Amount, out var parsedAmount) || parsedAmount < 0.01m)
            {
                return BadRequest(new { message = "Amount must be a valid positive number of at least 0.01." });
            }
            var roundedSettlementAmount = Math.Round(parsedAmount, 2, MidpointRounding.AwayFromZero);
            if (roundedSettlementAmount > FinancialConstants.MaxMoneyAmount)
            {
                return BadRequest(new { message = $"Settlement amount cannot exceed {FinancialConstants.MaxMoneyAmountLabel}." });
            }
            requestedAmount = roundedSettlementAmount;
        }

        var result = await _settlementService.SettleAsync(
            id,
            parsedOccurrence,
            dto.Status,
            paidDate,
            dto.ClientKey,
            HttpContext.RequestAborted,
            dto.TransactionId,
            dto.PostedAt,
            dto.AccountId,
            requestedAmount, dto.ConfirmVariable,
            new StabilityReloadAnswer(dto.StabilityReloadIntent, dto.StabilityRepaymentCycles));
        return result.Status switch
        {
            RecurringSettlementStatus.NotFound => NotFound(),
            RecurringSettlementStatus.Invalid => BadRequest(new { code = result.Code, message = result.Message, missingBuckets = result.MissingBuckets }),
            RecurringSettlementStatus.AutomaticPayment => BadRequest(new { code = result.Code, message = result.Message }),
            RecurringSettlementStatus.Conflict => Conflict(new { message = result.Message }),
            _ => Ok(new
            {
                occurrence = MapOccurrence(result.Occurrence!),
                transaction = result.Transaction == null ? null : TransactionsController.MapToDto(result.Transaction),
                nextOccurrenceDate = result.NextOccurrenceDate?.ToString("yyyy-MM-dd")
            })
        };
    }

    private static object MapOccurrence(RecurringPaymentOccurrence occurrence) => new
    {
        id = occurrence.Id,
        recurringPaymentId = occurrence.RecurringPaymentId,
        name = occurrence.Name,
        amount = occurrence.ScheduledAmount.HasValue
            ? ObfuscationHelper.Obfuscate(occurrence.ScheduledAmount.Value)
            : null,
        scheduledAmount = occurrence.ScheduledAmount.HasValue
            ? ObfuscationHelper.Obfuscate(occurrence.ScheduledAmount.Value)
            : null,
        category = occurrence.Category,
        ledgerCategory = occurrence.LedgerCategory,
        dueDate = occurrence.OccurrenceDate.ToString("yyyy-MM-dd"),
        isPaid = occurrence.Status == RecurringOccurrenceStatus.Paid,
        isDiscarded = occurrence.Status == RecurringOccurrenceStatus.Discarded,
        isPartiallyPaid = occurrence.Status == RecurringOccurrenceStatus.PartiallyPaid,
        status = occurrence.Status,
        paidDate = occurrence.PaidDate?.ToString("yyyy-MM-dd")
    };

    internal static RecurringPaymentDto MapToDto(RecurringPaymentProjection rp) => new()
    {
        Id = rp.Id,
        Name = rp.Name,
        AmountMode = rp.AmountMode,
        Amount = ObfuscationHelper.Obfuscate(rp.Amount),
        Frequency = rp.Frequency,
        Category = rp.Category,
        LedgerCategory = rp.LedgerCategory,
        NextDueDate = rp.NextDueDate,
        DueDate = rp.DueDate,
        StartDate = rp.StartDate,
        Active = rp.Active,
        EndDate = rp.EndDate,
        ReminderEnabled = rp.ReminderEnabled,
        ReminderMode = rp.ReminderMode,
        ReminderLeadDays = rp.ReminderLeadDays,
        PaymentMode = rp.PaymentMode,
        AccountId = rp.AccountId,
        LinkedLoanId = rp.LinkedLoanId,
        LinkedLoanName = rp.LinkedLoanName
    };

    // The write-path overload (POST/PUT/toggle responses). It deliberately mirrors every field the
    // projection overload above returns except the loan link, which it cannot see from the entity
    // alone -- callers that know it pass it in, so a create/edit response never reports a loan-linked
    // bill as unlinked and silently disarms the client's "cannot delete" guard.
    internal static RecurringPaymentDto MapToDto(
        RecurringPayment rp,
        string? linkedLoanId = null,
        string? linkedLoanName = null) => new()
    {
        LinkedLoanId = linkedLoanId,
        LinkedLoanName = linkedLoanName,
        Id = rp.Id,
        Name = rp.Name,
        AmountMode = rp.AmountMode,
        Amount = ObfuscationHelper.Obfuscate(rp.Amount),
        Frequency = rp.Frequency,
        Category = rp.Category,
        LedgerCategory = rp.LedgerCategory,
        NextDueDate = rp.NextDueDate,
        DueDate = rp.DueDate,
        StartDate = rp.StartDate,
        Active = rp.Active,
        EndDate = rp.EndDate,
        ReminderEnabled = rp.PushReminderEnabled,
        ReminderMode = rp.PushReminderMode,
        ReminderLeadDays = rp.PushReminderLeadDays,
        PaymentMode = rp.PaymentMode,
        AccountId = rp.AccountId
    };

    private static bool TryNormalizeFrequency(string? value, out string frequency)
    {
        if (string.Equals(value, "Monthly", StringComparison.OrdinalIgnoreCase))
        {
            frequency = "Monthly";
            return true;
        }
        if (string.Equals(value, "Annually", StringComparison.OrdinalIgnoreCase))
        {
            frequency = "Annually";
            return true;
        }

        frequency = string.Empty;
        return false;
    }

    private static bool TryNormalizePaymentMode(string? value, out string paymentMode)
    {
        if (string.Equals(value, RecurringPaymentMode.AutoDeduct, StringComparison.OrdinalIgnoreCase))
        {
            paymentMode = RecurringPaymentMode.AutoDeduct;
            return true;
        }
        if (string.Equals(value, RecurringPaymentMode.Manual, StringComparison.OrdinalIgnoreCase))
        {
            paymentMode = RecurringPaymentMode.Manual;
            return true;
        }

        paymentMode = string.Empty;
        return false;
    }
}

public class ToggleActiveDto
{
    public bool? Active { get; set; }
}

public class RecurringPaymentReminderDto
{
    public bool Enabled { get; set; }
    public string Mode { get; set; } = "Once";
    public int LeadDays { get; set; } = 1;
}

public class PayEarlyRequestDto
{
    public string OccurrenceDate { get; set; } = string.Empty;
    public string? ClientKey { get; set; }
    public string? AccountId { get; set; }
}

public class RecurringOccurrenceSettlementDto
{
    public bool ConfirmVariable { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Amount { get; set; }
    public string? PaidDate { get; set; }
    public string? ClientKey { get; set; }
    public string? TransactionId { get; set; }
    public DateTime? PostedAt { get; set; }
    public string? AccountId { get; set; }
    public string? StabilityReloadIntent { get; set; }
    public int? StabilityRepaymentCycles { get; set; }
}

public class RecurringPaymentDto
{
    public string AmountMode { get; set; } = RecurringPaymentAmountMode.Fixed;
    public Dictionary<string, string>? RecentBills { get; set; }
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Amount { get; set; } = string.Empty;
    public string Frequency { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string LedgerCategory { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string? NextScheduledAmount { get; set; }
    public string? NextDueDate { get; set; }
    public int DueDate { get; set; }
    public string StartDate { get; set; } = string.Empty;
    public bool Active { get; set; }
    public string? EndDate { get; set; }
    public bool ReminderEnabled { get; set; }
    public string ReminderMode { get; set; } = "Once";
    public int ReminderLeadDays { get; set; } = 1;
    public string PaymentMode { get; set; } = RecurringPaymentMode.Manual;
    public string? LinkedLoanId { get; set; }
    public string? LinkedLoanName { get; set; }
}
