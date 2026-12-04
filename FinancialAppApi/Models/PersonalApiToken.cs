using System.ComponentModel.DataAnnotations;

namespace FinancialAppApi.Models;

public sealed class PersonalApiToken : IUserOwnedEntity
{
    public Guid Id { get; init; }
    public string UserId { get; set; } = "";
    [MaxLength(80)] public string Name { get; init; } = "";
    [MaxLength(64)] public string Hash { get; init; } = "";
    public bool CanAddInvestmentActivity { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? LastUsedAt { get; set; }
}
