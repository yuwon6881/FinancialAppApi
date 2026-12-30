using System.ComponentModel.DataAnnotations;

namespace FinancialAppApi.Models
{
    // A dated savings commitment funded out of the Rewards bucket (finished commitments from before
    // that rule may still read Essentials). It is deliberately not a fifth budget bucket: the four ledger
    // allocations remain unchanged, and a goal is purely an earmark on money the user already has.
    // The governing invariant is enforced in SavingsGoalService:
    //
    //     SUM(EarmarkedAmount of active goals in a bucket) <= current bucket balance
    //
    // so a goal can never lay claim to money that is not there, and
    // (bucketBalance - SUM(earmarked)) is the genuinely unclaimed remainder for that bucket.
    public class SavingsGoal : IUserOwnedEntity
    {
        [Key]
        public int Id { get; set; }

        [Required]
        public string UserId { get; set; } = string.Empty;

        [Required]
        [StringLength(200)]
        public string Name { get; set; } = string.Empty;

        /// <summary>What the goal needs in total, e.g. 1200 for a car service.</summary>
        [Required]
        public decimal TargetAmount { get; set; }

        /// <summary>
        /// How much of the selected budget pool is currently claimed by this goal. Only ever changed by an
        /// explicit operation (create, contribute, per-cycle funding, complete) -- never derived on
        /// read, so the number the user saw last is the number that is still there.
        /// </summary>
        [Required]
        public decimal EarmarkedAmount { get; set; }

        /// <summary>Which existing budget bucket holds this goal's earmark.</summary>
        [Required]
        [StringLength(20)]
        public string FundingBucket { get; set; } = SavingsGoalFundingBucket.Rewards;

        /// <summary>The date the money needs to be ready. Drives the required-per-cycle pace.</summary>
        [Required]
        public DateTime TargetDate { get; set; }

        /// <summary>High/Medium/Low. Decides who gets funded first when a cycle cannot cover every goal.</summary>
        [Required]
        [StringLength(10)]
        public string Priority { get; set; } = "Medium";

        /// <summary>active | completed. Completed goals spend their earmark and stop being paced.</summary>
        [Required]
        [StringLength(16)]
        public string Status { get; set; } = SavingsGoalStatus.Active;

        /// <summary>
        /// A repeating commitment (quarterly car service, annual insurance). On completion the
        /// target date rolls forward by <see cref="RecurrenceMonths"/> and the earmark resets to
        /// zero instead of the goal closing, so the user does not re-create it four times a year.
        /// </summary>
        [Required]
        public bool IsRecurring { get; set; }

        [Required]
        public int RecurrenceMonths { get; set; } = 12;

        /// <summary>
        /// The original calendar day for a recurring goal. Month ends are clamped to the last
        /// valid day for that month, but this anchor is retained so a goal created on the 31st can
        /// return to the 31st when a later month has one.
        /// </summary>
        public int? RecurrenceDayOfMonth { get; set; }

        /// <summary>
        /// Cycle key ("yyyy-MM") that <see cref="CycleFundedAmount"/> is measured against. A key
        /// that is not the current cycle means the tally has rolled over and counts as zero.
        /// </summary>
        [StringLength(7)]
        public string? CycleFundedKey { get; set; }

        /// <summary>
        /// Net amount added to this goal's earmark during <see cref="CycleFundedKey"/>, from every
        /// source: automatic per-cycle funding *and* manual top-ups, less any releases.
        ///
        /// This is what makes "Fund this cycle" precise rather than a once-per-cycle latch. The
        /// outstanding amount for a goal is `requiredPerCycle - CycleFundedAmount`, so:
        /// a goal already topped up by hand is skipped, releasing money makes it fundable again,
        /// and a second tap after a full funding round contributes nothing. Floored at zero so
        /// releasing money that was set aside in an *earlier* cycle cannot inflate this cycle's
        /// entitlement.
        /// </summary>
        [Required]
        public decimal CycleFundedAmount { get; set; }

        [Required]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public DateTime? CompletedAt { get; set; }

        /// <summary>
        /// The completion that may still be reversed by deleting its generated ledger row. Any
        /// subsequent edit or funding change clears this marker so an old delete cannot overwrite
        /// newer goal state.
        /// </summary>
        [StringLength(200)]
        public string? LastCompletionTransactionId { get; set; }

        // Client-supplied idempotency key for offline creates, same rationale as WishlistItem:
        // the int PK is server-generated, so a lost-response retry needs a stable client key to
        // dedupe against instead of inserting a second goal.
        [StringLength(64)]
        public string? ClientKey { get; set; }

        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public decimal? CompletedAmount { get; set; }
    }

    public static class SavingsGoalStatus
    {
        public const string Active = "active";
        public const string Completed = "completed";
    }

    // Stored as a string with a database check constraint rather than a CLR enum, matching the
    // project's existing string-backed domain values.
    public static class SavingsGoalFundingBucket
    {
        public const string Essentials = "Essentials";
        public const string Growth = "Growth";
        public const string Stability = "Stability";
        public const string Rewards = "Rewards";

        /// <summary>
        /// Every ledger bucket. Spending from any of them waits on commitment funding and completion,
        /// and older commitments are still read from whichever bucket they name.
        /// </summary>
        public static readonly string[] Values = [Essentials, Growth, Stability, Rewards];

        /// <summary>
        /// The buckets a commitment may be funded from. Stability is safety money and Growth is for
        /// investing, so setting money aside there for a purchase would work against both.
        /// </summary>
        public static readonly string[] CommitmentBuckets = [Essentials, Rewards];

        public const string CommitmentBucketMessage =
            "Commitments can only be funded from Essentials or Rewards. Stability is your safety money and Growth is for investing.";
    }
}
