using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Shared.Entities;

[Index(nameof(CheckoutId), nameof(EnterpriseId), IsUnique = true)]
[Table("StorefrontPaymentRefund")]
public sealed class StorefrontPaymentRefund : BaseEntity
{
    public Guid CheckoutId { get; set; }
    public Guid EnterpriseId { get; set; }
    [MaxLength(255)] public string StripeRefundId { get; set; } = string.Empty;
    public long AmountMinor { get; set; }
    [MaxLength(40)] public string Status { get; set; } = "succeeded";
}
