using System.ComponentModel.DataAnnotations;

namespace FinancialAppApi.Models;

// Records an accepted push send. The dispatcher serializes sends for the account, and the
// unique index keeps each occurrence, offset, subscription and delivery kind distinct.
public class PushReminderDelivery : IUserOwnedEntity
{
    [Key]
    public string Id { get; set; } = string.Empty;

    [Required]
    public string UserId { get; set; } = string.Empty;

    [Required]
    public string RecurringPaymentId { get; set; } = string.Empty;

    [Required]
    public DateOnly OccurrenceDate { get; set; }

    // Days remaining until the occurrence is due, as observed at claim time (0 = due today).
    [Required]
    public int ActualOffsetDays { get; set; }

    [Required]
    public string SubscriptionId { get; set; } = string.Empty;

    // What this claim covers. A shortfall alert and an ordinary reminder are different messages
    // answering different questions, so they claim separately: without this column a shortfall
    // claimed at offset 1 satisfied the offset-agnostic "Once" reminder lookup, and the reminder
    // the user actually configured was silently dropped.
    [Required]
    [StringLength(20)]
    public string Kind { get; set; } = PushReminderDeliveryKind.Reminder;

    [Required]
    public DateTime SentAt { get; set; }
}

public static class PushReminderDeliveryKind
{
    public const string Reminder = "Reminder";
    public const string Shortfall = "Shortfall";
}
