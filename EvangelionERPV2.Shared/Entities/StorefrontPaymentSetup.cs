using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Shared.Entities;

[Index(nameof(ShopperId), nameof(RequestId), IsUnique = true)]
[Index(nameof(StripeSetupIntentId), IsUnique = true)]
[Table("StorefrontPaymentSetup")]
public sealed class StorefrontPaymentSetup : BaseEntity
{
    public Guid ShopperId { get; set; }

    public Guid RequestId { get; set; }

    [MaxLength(255)]
    public string StripeSetupIntentId { get; set; } = string.Empty;

    [MaxLength(24)]
    public string? Name { get; set; }

    public bool Consent { get; set; }

    public Guid? SavedPaymentMethodId { get; set; }
}
