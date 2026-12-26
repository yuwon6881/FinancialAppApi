using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Models;

/// <summary>
/// One limit that several reliefs of a tax year count towards together. A relief joins through
/// <see cref="TaxReliefCategoryLimit.SharedCapId"/> and keeps its own limit inside it. Rows live in
/// the same year as the categories they group and are copied with them.
/// </summary>
public sealed class TaxReliefSharedCap : IUserOwnedEntity
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [Required]
    [StringLength(80)]
    public string CapId { get; set; } = string.Empty;

    [Required]
    [StringLength(120)]
    public string Name { get; set; } = string.Empty;

    [Precision(18, 2)]
    public decimal Limit { get; set; }

    [Required]
    public int TaxYear { get; set; }
}
