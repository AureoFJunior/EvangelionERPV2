using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Shared.Entities;

[Index(nameof(ShopperId), IsUnique = true)]
[Table("StorefrontPaymentProfile")]
public sealed class StorefrontPaymentProfile : BaseEntity
{
    public Guid ShopperId { get; set; }

    [MaxLength(255)]
    public string StripeCustomerId { get; set; } = string.Empty;

    // Sticky deletion barrier: setup/confirm must refuse to recreate payment state once cleanup starts.
    public bool IsDeleting { get; set; }
}
