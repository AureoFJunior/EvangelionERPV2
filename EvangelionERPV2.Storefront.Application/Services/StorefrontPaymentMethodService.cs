using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Interface;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SavedPaymentMethodEntity = EvangelionERPV2.Shared.Entities.StorefrontSavedPaymentMethodRecord;

namespace EvangelionERPV2.StorefrontModule.Application.Services;

public sealed class StorefrontPaymentMethodService(
    AppDbContext context,
    IStripeSavedCardProvider stripe,
    IConfiguration configuration) : IStorefrontPaymentMethodService
{
    private static readonly TimeSpan SetupLifetime = TimeSpan.FromHours(24);

    private string? PublishableKey => configuration["Storefront:SavedCards:StripeTest:PublishableKey"];

    private bool Enabled =>
        bool.TryParse(configuration["Storefront:SavedCards:StripeTest:Enabled"], out var enabled) && enabled &&
        PublishableKey?.StartsWith("pk_test_", StringComparison.Ordinal) == true;

    public async Task<StorefrontPaymentMethodsDTO> ListAsync(Guid shopperId, CancellationToken cancellationToken)
    {
        if (!Enabled || shopperId == Guid.Empty) return new StorefrontPaymentMethodsDTO(false, []);
        var saved = await context.StorefrontSavedPaymentMethods.AsNoTracking()
            .Where(method => method.ShopperId == shopperId)
            .OrderByDescending(method => method.IsDefault)
            .ThenByDescending(method => method.CreatedAt)
            .ToListAsync(cancellationToken);
        return new StorefrontPaymentMethodsDTO(true, saved.Select(ToDto).ToList());
    }

    public async Task<StorefrontPaymentSetupDTO?> SetupAsync(
        StorefrontPaymentSetupRequestDTO request, CancellationToken cancellationToken)
    {
        if (!Enabled) return null;
        if (request.ShopperId == Guid.Empty || request.RequestId == Guid.Empty || !request.Consent)
            throw new ArgumentException("A valid shopper, request id, and saved-card consent are required.");

        var name = NormalizeName(request.Name);
        if (await IsDeletingAsync(request.ShopperId, cancellationToken)) return null;
        var existing = await FindSetupAsync(request.ShopperId, request.RequestId, cancellationToken);
        if (existing is not null)
        {
            if (existing.Name != name || !existing.Consent || existing.SavedPaymentMethodId.HasValue)
                throw new InvalidOperationException("This saved-card setup request has already been used.");
            var profile = await context.StorefrontPaymentProfile.AsNoTracking()
                .SingleOrDefaultAsync(item => item.ShopperId == request.ShopperId, cancellationToken);
            if (profile is null || profile.IsDeleting) return null;
            var intent = await stripe.GetSetupIntentAsync(existing.StripeSetupIntentId, cancellationToken);
            return intent.CustomerId == profile.StripeCustomerId && !string.IsNullOrWhiteSpace(intent.ClientSecret)
                ? new StorefrontPaymentSetupDTO(intent.Id, intent.ClientSecret, PublishableKey!)
                : null;
        }

        var customerId = await GetOrCreateCustomerAsync(request.ShopperId, cancellationToken);
        var created = await stripe.CreateSetupIntentAsync(customerId, request.ShopperId, request.RequestId, cancellationToken);
        if (created.CustomerId != customerId || string.IsNullOrWhiteSpace(created.ClientSecret) ||
            !string.Equals(created.Status, "requires_payment_method", StringComparison.Ordinal))
            throw new InvalidOperationException("Stripe did not create a usable card setup.");

        var pending = new StorefrontPaymentSetup
        {
            Id = Guid.NewGuid(),
            ShopperId = request.ShopperId,
            RequestId = request.RequestId,
            StripeSetupIntentId = created.Id,
            Name = name,
            Consent = true,
            CreatedAt = DateTime.UtcNow
        };
        var stored = await context.InTransactionAsync<(bool Done, StorefrontPaymentSetupDTO? Setup)>(async (transaction, token) =>
        {
            if (await IsDeletingAsync(request.ShopperId, token)) return (true, null);
            context.StorefrontPaymentSetup.Add(pending);
            try
            {
                await context.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
                return (true, new StorefrontPaymentSetupDTO(created.Id, created.ClientSecret, PublishableKey!));
            }
            catch (DbUpdateException)
            {
                context.Entry(pending).State = EntityState.Detached;
                return (false, null);
            }
        }, cancellationToken, System.Data.IsolationLevel.Serializable);
        if (stored.Done) return stored.Setup;

        var replay = await FindSetupAsync(request.ShopperId, request.RequestId, cancellationToken);
        if (replay is null || replay.Name != name || replay.SavedPaymentMethodId.HasValue)
            throw new InvalidOperationException("This saved-card setup request has already been used.");
        var replayIntent = await stripe.GetSetupIntentAsync(replay.StripeSetupIntentId, cancellationToken);
        if (replayIntent.CustomerId != customerId || string.IsNullOrWhiteSpace(replayIntent.ClientSecret))
            throw new InvalidOperationException("Stripe did not return a usable card setup.");
        return new StorefrontPaymentSetupDTO(replayIntent.Id, replayIntent.ClientSecret, PublishableKey!);
    }

    public async Task<StorefrontPaymentMethodDTO?> ConfirmAsync(
        StorefrontPaymentConfirmRequestDTO request, CancellationToken cancellationToken)
    {
        if (!Enabled || request.ShopperId == Guid.Empty || string.IsNullOrWhiteSpace(request.SetupIntentId)) return null;

        var pending = await context.StorefrontPaymentSetup.AsNoTracking().SingleOrDefaultAsync(
            setup => setup.ShopperId == request.ShopperId && setup.StripeSetupIntentId == request.SetupIntentId,
            cancellationToken);
        if (pending is null || !pending.Consent || DateTime.UtcNow - pending.CreatedAt > SetupLifetime) return null;
        if (pending.SavedPaymentMethodId is { } savedId)
        {
            var existing = await context.StorefrontSavedPaymentMethods.AsNoTracking()
                .SingleOrDefaultAsync(method => method.Id == savedId && method.ShopperId == request.ShopperId, cancellationToken);
            return existing is null ? null : ToDto(existing);
        }

        var profile = await context.StorefrontPaymentProfile.AsNoTracking()
            .SingleOrDefaultAsync(item => item.ShopperId == request.ShopperId, cancellationToken);
        if (profile is null || profile.IsDeleting) return null;
        var intent = await stripe.GetSetupIntentAsync(pending.StripeSetupIntentId, cancellationToken);
        if (!string.Equals(intent.Status, "succeeded", StringComparison.Ordinal) ||
            intent.CustomerId != profile.StripeCustomerId || string.IsNullOrWhiteSpace(intent.PaymentMethodId)) return null;

        var card = await stripe.GetPaymentMethodAsync(intent.PaymentMethodId, cancellationToken);
        if (!string.Equals(card.Type, "card", StringComparison.Ordinal) || card.CustomerId != profile.StripeCustomerId) return null;
        await stripe.SetAllowRedisplayAsync(card.Id, cancellationToken);

        var saved = await context.InTransactionAsync<(bool Done, StorefrontPaymentMethodDTO? Method)>(async (transaction, token) =>
        {
            if (await IsDeletingAsync(request.ShopperId, token)) return (true, null);
            var setup = await context.StorefrontPaymentSetup.SingleOrDefaultAsync(item => item.Id == pending.Id, token);
            if (setup is null) return (true, null);
            if (!setup.SavedPaymentMethodId.HasValue)
            {
                var hasDefault = await context.StorefrontSavedPaymentMethods.AnyAsync(
                    method => method.ShopperId == request.ShopperId && method.IsDefault, token);
                var method = new SavedPaymentMethodEntity
                {
                    Id = Guid.NewGuid(),
                    ShopperId = request.ShopperId,
                    StripeCustomerId = profile.StripeCustomerId,
                    StripePaymentMethodId = card.Id,
                    Name = setup.Name ?? DefaultName(card),
                    Brand = card.Brand,
                    LastFour = card.LastFour,
                    ExpMonth = card.ExpMonth,
                    ExpYear = card.ExpYear,
                    IsDefault = !hasDefault,
                    CreatedAt = DateTime.UtcNow
                };
                context.StorefrontSavedPaymentMethods.Add(method);
                setup.SavedPaymentMethodId = method.Id;
                try
                {
                    await context.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                    return (true, ToDto(method));
                }
                catch (DbUpdateException)
                {
                    context.Entry(method).State = EntityState.Detached;
                    context.Entry(setup).State = EntityState.Detached;
                }
            }
            return (false, null);
        }, cancellationToken, System.Data.IsolationLevel.Serializable);
        if (saved.Done) return saved.Method;

        var replay = await context.StorefrontSavedPaymentMethods.AsNoTracking()
            .SingleOrDefaultAsync(item => item.ShopperId == request.ShopperId && item.StripePaymentMethodId == card.Id, cancellationToken);
        return replay is null ? throw new InvalidOperationException("The saved card could not be stored; try again.") : ToDto(replay);
    }

    private Task<bool> IsDeletingAsync(Guid shopperId, CancellationToken cancellationToken) =>
        context.StorefrontPaymentProfile.AnyAsync(profile => profile.ShopperId == shopperId && profile.IsDeleting, cancellationToken);

    private Task<StorefrontPaymentSetup?> FindSetupAsync(Guid shopperId, Guid requestId, CancellationToken cancellationToken) =>
        context.StorefrontPaymentSetup.AsNoTracking()
            .SingleOrDefaultAsync(setup => setup.ShopperId == shopperId && setup.RequestId == requestId, cancellationToken);

    public async Task<bool> SetDefaultAsync(Guid shopperId, Guid id, CancellationToken cancellationToken)
    {
        if (!Enabled) return false;
        return await context.InTransactionAsync(async (transaction, token) =>
        {
            var selected = await context.StorefrontSavedPaymentMethods.SingleOrDefaultAsync(
                method => method.Id == id && method.ShopperId == shopperId, token);
            if (selected is null) return false;
            if (selected.IsDefault) return true;

            var current = await context.StorefrontSavedPaymentMethods
                .Where(method => method.ShopperId == shopperId && method.IsDefault)
                .ToListAsync(token);
            foreach (var method in current) method.IsDefault = false;
            await context.SaveChangesAsync(token);
            selected.IsDefault = true;
            await context.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return true;
        }, cancellationToken);
    }

    public async Task<bool> RemoveAsync(Guid shopperId, Guid id, CancellationToken cancellationToken)
    {
        if (!Enabled) return false;
        var method = await context.StorefrontSavedPaymentMethods.SingleOrDefaultAsync(
            item => item.Id == id && item.ShopperId == shopperId, cancellationToken);
        if (method is null) return true;

        await stripe.DetachPaymentMethodAsync(method.StripePaymentMethodId, cancellationToken);
        return await context.InTransactionAsync(async (transaction, token) =>
        {
            var removed = await context.StorefrontSavedPaymentMethods.SingleOrDefaultAsync(
                item => item.Id == id && item.ShopperId == shopperId, token);
            if (removed is null) return true;
            if (removed.IsDefault)
            {
                var fallback = await context.StorefrontSavedPaymentMethods
                    .Where(item => item.ShopperId == shopperId && item.Id != id)
                    .OrderByDescending(item => item.CreatedAt)
                    .FirstOrDefaultAsync(token);
                removed.IsDefault = false;
                await context.SaveChangesAsync(token);
                if (fallback is not null) fallback.IsDefault = true;
            }
            context.StorefrontSavedPaymentMethods.Remove(removed);
            await context.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return true;
        }, cancellationToken);
    }

    public async Task RemoveAllAsync(Guid shopperId, CancellationToken cancellationToken)
    {
        var profile = await context.InTransactionAsync(async (gate, token) =>
        {
            var marked = await context.StorefrontPaymentProfile.SingleOrDefaultAsync(item => item.ShopperId == shopperId, token);
            if (marked is null) return null;
            if (!marked.IsDeleting)
            {
                marked.IsDeleting = true;
                await context.SaveChangesAsync(token);
            }
            await gate.CommitAsync(token);
            return marked;
        }, cancellationToken, System.Data.IsolationLevel.Serializable);
        if (profile is null) return;

        var methods = await context.StorefrontSavedPaymentMethods
            .Where(item => item.ShopperId == shopperId)
            .ToListAsync(cancellationToken);
        var setups = await context.StorefrontPaymentSetup.Where(item => item.ShopperId == shopperId).ToListAsync(cancellationToken);
        var knownPaymentMethodIds = methods.Select(method => method.StripePaymentMethodId).ToHashSet(StringComparer.Ordinal);
        foreach (var setup in setups.Where(item => !item.SavedPaymentMethodId.HasValue))
        {
            var intent = await stripe.GetSetupIntentForCleanupAsync(setup.StripeSetupIntentId, cancellationToken);
            if (intent.CustomerId != profile.StripeCustomerId)
                throw new InvalidOperationException("Saved-card setup belongs to a different Stripe customer.");
            if (intent.Status == "succeeded" && !string.IsNullOrWhiteSpace(intent.PaymentMethodId))
            {
                if (!knownPaymentMethodIds.Contains(intent.PaymentMethodId))
                    await stripe.DetachPaymentMethodAsync(intent.PaymentMethodId, cancellationToken);
            }
            else if (intent.Status is not ("canceled" or "succeeded"))
            {
                await stripe.CancelSetupIntentAsync(setup.StripeSetupIntentId, cancellationToken);
            }
        }
        foreach (var method in methods)
            await stripe.DetachPaymentMethodAsync(method.StripePaymentMethodId, cancellationToken);
        await stripe.DeleteCustomerAsync(profile.StripeCustomerId, cancellationToken);

        context.StorefrontSavedPaymentMethods.RemoveRange(methods);
        context.StorefrontPaymentSetup.RemoveRange(setups);
        context.StorefrontPaymentProfile.Remove(profile);
        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task<string> GetOrCreateCustomerAsync(Guid shopperId, CancellationToken cancellationToken)
    {
        var profile = await context.StorefrontPaymentProfile.SingleOrDefaultAsync(item => item.ShopperId == shopperId, cancellationToken);
        if (profile is not null) return profile.StripeCustomerId;

        var customerId = await stripe.CreateCustomerAsync(shopperId, cancellationToken);
        profile = new StorefrontPaymentProfile { Id = Guid.NewGuid(), ShopperId = shopperId, StripeCustomerId = customerId };
        context.StorefrontPaymentProfile.Add(profile);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            context.Entry(profile).State = EntityState.Detached;
            var existing = await context.StorefrontPaymentProfile.AsNoTracking()
                .SingleOrDefaultAsync(item => item.ShopperId == shopperId, cancellationToken);
            if (existing is null) throw;
            return existing.StripeCustomerId;
        }
        return customerId;
    }

    private static string? NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var normalized = name.Trim();
        if (normalized.Length > 24) throw new ArgumentException("Card name must be 24 characters or fewer.");
        return normalized;
    }

    private static string DefaultName(StripeSavedCardSnapshot card)
    {
        var label = string.Join(" ", new[] { card.Brand, card.LastFour is null ? null : $"···· {card.LastFour}" }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        return label.Length > 24 ? label[..24] : label.Length > 0 ? label : "Cartão salvo";
    }

    private static StorefrontPaymentMethodDTO ToDto(SavedPaymentMethodEntity method) => new(
        method.Id, method.Brand, method.LastFour, method.ExpMonth, method.ExpYear, method.Name, method.IsDefault, method.CreatedAt);
}
