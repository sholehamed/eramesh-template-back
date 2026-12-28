using Domain.Shared.Entities;

namespace Modules.System.Identity.Domain.Entities;

/// <summary>
/// Platform-issued prepaid value. Distinct from a price discount. A code
/// may settle exactly one order; its cleartext is never persisted.
/// </summary>
public sealed class CatalogPaymentCode : AuditableEntity
{
    public string Title { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "IRR";
    public DateTime StartsAtUtc { get; set; }
    public DateTime EndsAtUtc { get; set; }
    public bool IsActive { get; set; } = true;
    public Guid? RedeemedOrderId { get; set; }
    public DateTime? RedeemedAtUtc { get; set; }
}
