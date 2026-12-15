using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Shared.Entities;

[Index(nameof(ShopperId))]
[Index(nameof(StripePaymentMethodId), IsUnique = true)]
[Table("StorefrontPaymentMethod")]
public sealed class StorefrontSavedPaymentMethodRecord : BaseEntity
{
    public Guid ShopperId { get; set; }

    [MaxLength(255)]
    public string StripeCustomerId { get; set; } = string.Empty;

    [MaxLength(255)]
    public string StripePaymentMethodId { get; set; } = string.Empty;

    [MaxLength(24)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(32)]
    public string? Brand { get; set; }

    [MaxLength(4)]
    public string? LastFour { get; set; }

    public int? ExpMonth { get; set; }

    public int? ExpYear { get; set; }

    public bool IsDefault { get; set; }
}
