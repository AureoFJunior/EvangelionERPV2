using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Shared.Entities;

[Index(nameof(StripeEventId), IsUnique = true)]
[Table("StorefrontStripeWebhookEvent")]
public sealed class StorefrontStripeWebhookEvent : BaseEntity
{
    [MaxLength(255)] public string StripeEventId { get; set; } = string.Empty;
    // Holds the refund id (re_…) for refund.updated / charge.refund.updated events.
    [MaxLength(255)] public string StripeCheckoutSessionId { get; set; } = string.Empty;
    [MaxLength(40)] public string Type { get; set; } = string.Empty;
    public DateTime ProcessedAt { get; set; }
}
