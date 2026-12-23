using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Shared.Entities;

[Index(nameof(StripeEventId), IsUnique = true)]
public sealed class SaasStripeWebhookEvent : BaseEntity
{
    [MaxLength(255)] public string StripeEventId { get; set; } = string.Empty;
    [MaxLength(80)] public string Type { get; set; } = string.Empty;
    public DateTime ProcessedAtUtc { get; set; }
}
