using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.StorefrontModule.Application.Services;

/// <summary>A critical notification on the platform enterprise's bell, authored by its service account.</summary>
internal static class PlatformAlert
{
    public static async Task RaiseAsync(AppDbContext context, Guid? platformEnterpriseId, string title, string body, DateTime now)
    {
        if (platformEnterpriseId is not { } platform)
            return;

        var author = await context.User.AsNoTracking()
            .Where(u => u.EnterpriseId == platform && u.IsServiceAccount)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync();
        if (author == null)
            return;

        context.Notification.Add(new Notification
        {
            Id = Guid.NewGuid(),
            EnterpriseId = platform,
            Title = title,
            Body = body,
            Severity = EnumNotificationSeverity.Critical,
            CreatedByUserId = author.Value,
            CreatedAt = now,
            IsActive = true
        });
        await context.SaveChangesAsync();
    }
}
