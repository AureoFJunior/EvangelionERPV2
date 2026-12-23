using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Shared.Entities;

[Index(nameof(CheckoutId), nameof(EnterpriseId), IsUnique = true)]
[Table("StorefrontPaymentTransfer")]
public sealed class StorefrontPaymentTransfer : BaseEntity
{
    public Guid CheckoutId { get; set; }
    public Guid EnterpriseId { get; set; }
    [MaxLength(255)] public string StripeTransferId { get; set; } = string.Empty;
    [MaxLength(255)] public string StripeConnectedAccountId { get; set; } = string.Empty;
    public long AmountMinor { get; set; }
}
