using EvangelionERPV2.TestSupport;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EvangelionERPV2.StorefrontModule.Test;

public sealed class StorefrontPaymentMethodTests : IDisposable
{
    private static readonly Guid ShopperId = Guid.Parse("40000000-0000-4000-8000-000000000001");
    private readonly StorefrontTestContext database = new();

    public void Dispose() => database.Dispose();

    [Fact]
    public async Task Setup_IsDisabledByDefaultAndRequiresExplicitConsent()
    {
        var stripe = new Mock<IStripeSavedCardProvider>(MockBehavior.Strict);
        var disabled = database.CreatePaymentMethodService(stripe.Object, enabled: false);
        Assert.False((await disabled.ListAsync(ShopperId, CancellationToken.None)).Enabled);
        Assert.Null(await disabled.SetupAsync(Request(Guid.NewGuid(), "Cartão pessoal", consent: true), CancellationToken.None));

        var enabled = database.CreatePaymentMethodService(stripe.Object);
        await Assert.ThrowsAsync<ArgumentException>(() => enabled.SetupAsync(
            Request(Guid.NewGuid(), "Cartão pessoal", consent: false), CancellationToken.None));
        stripe.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task Setup_IsIdempotentAndBindsAliasAndConsentToPendingIntent(CommitFault fault)
    {
        var requestId = Guid.NewGuid();
        var intent = new StripeSetupIntentSnapshot("seti_test", "seti_test_secret", "cus_test", "requires_payment_method", null);
        var stripe = new Mock<IStripeSavedCardProvider>(MockBehavior.Strict);
        stripe.Setup(provider => provider.CreateCustomerAsync(ShopperId, It.IsAny<CancellationToken>())).ReturnsAsync("cus_test");
        stripe.Setup(provider => provider.CreateSetupIntentAsync("cus_test", ShopperId, requestId, It.IsAny<CancellationToken>())).ReturnsAsync(intent);
        stripe.Setup(provider => provider.GetSetupIntentAsync("seti_test", It.IsAny<CancellationToken>())).ReturnsAsync(intent);

        var service = database.CreatePaymentMethodService(stripe.Object);
        database.Commits.Fault = fault;
        var first = await service.SetupAsync(Request(requestId, "  Cartão pessoal  ", consent: true), CancellationToken.None);
        var replay = await service.SetupAsync(Request(requestId, "Cartão pessoal", consent: true), CancellationToken.None);
        var changedName = Request(requestId, "Outro cartão", consent: true);

        Assert.Equal(first, replay);
        Assert.Equal("seti_test_secret", replay?.ClientSecret);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetupAsync(changedName, CancellationToken.None));
        stripe.Verify(provider => provider.CreateCustomerAsync(ShopperId, It.IsAny<CancellationToken>()), Times.Once);
        stripe.Verify(provider => provider.CreateSetupIntentAsync("cus_test", ShopperId, requestId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(fault != CommitFault.None, database.Commits.Failed > 0);
    }

    [Fact]
    public async Task Setup_RacingTheSameRequestWhileStripeAnswers_ReturnsTheWinnersIntent()
    {
        var requestId = Guid.NewGuid();
        var intent = new StripeSetupIntentSnapshot("seti_race", "seti_race_secret", "cus_test", "requires_payment_method", null);
        var stripe = new Mock<IStripeSavedCardProvider>(MockBehavior.Strict);
        stripe.Setup(provider => provider.CreateCustomerAsync(ShopperId, It.IsAny<CancellationToken>())).ReturnsAsync("cus_test");
        stripe.Setup(provider => provider.CreateSetupIntentAsync("cus_test", ShopperId, requestId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await database.SeedAsync(new StorefrontPaymentSetup
                {
                    Id = Guid.NewGuid(), ShopperId = ShopperId, RequestId = requestId, StripeSetupIntentId = "seti_race",
                    Name = "Cartão pessoal", Consent = true, CreatedAt = DateTime.UtcNow
                });
                return intent;
            });
        stripe.Setup(provider => provider.GetSetupIntentAsync("seti_race", It.IsAny<CancellationToken>())).ReturnsAsync(intent);

        var result = await database.CreatePaymentMethodService(stripe.Object)
            .SetupAsync(Request(requestId, "Cartão pessoal", consent: true), CancellationToken.None);

        Assert.Equal("seti_race_secret", result?.ClientSecret);
        using var context = database.CreateContext();
        Assert.Single(await context.StorefrontPaymentSetup.ToListAsync());
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task Confirm_RequiresSucceededIntentAndMatchingCustomerThenPersistsOnce(CommitFault fault)
    {
        var requestId = Guid.NewGuid();
        var pending = new StripeSetupIntentSnapshot("seti_test", "seti_secret", "cus_test", "requires_payment_method", null);
        var succeeded = pending with { Status = "succeeded", PaymentMethodId = "pm_test" };
        var stripe = new Mock<IStripeSavedCardProvider>(MockBehavior.Strict);
        stripe.Setup(provider => provider.CreateCustomerAsync(ShopperId, It.IsAny<CancellationToken>())).ReturnsAsync("cus_test");
        stripe.Setup(provider => provider.CreateSetupIntentAsync("cus_test", ShopperId, requestId, It.IsAny<CancellationToken>())).ReturnsAsync(pending);
        stripe.Setup(provider => provider.GetSetupIntentAsync("seti_test", It.IsAny<CancellationToken>())).ReturnsAsync(succeeded);
        stripe.Setup(provider => provider.GetPaymentMethodAsync("pm_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeSavedCardSnapshot("pm_test", "card", "cus_test", "visa", "4242", 12, 2030));
        stripe.Setup(provider => provider.SetAllowRedisplayAsync("pm_test", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var service = database.CreatePaymentMethodService(stripe.Object);
        database.Commits.Fault = fault;
        await service.SetupAsync(Request(requestId, "Cartão pessoal", consent: true), CancellationToken.None);
        var created = await service.ConfirmAsync(new StorefrontPaymentConfirmRequestDTO(ShopperId, "seti_test"), CancellationToken.None);
        var replay = await service.ConfirmAsync(new StorefrontPaymentConfirmRequestDTO(ShopperId, "seti_test"), CancellationToken.None);
        var listed = await service.ListAsync(ShopperId, CancellationToken.None);

        Assert.NotNull(created);
        Assert.Equal(created, replay);
        Assert.Equal(("visa", "4242", 12, 2030, "Cartão pessoal", true),
            (created.Brand, created.LastFour, created.ExpMonth, created.ExpYear, created.Name, created.IsDefault));
        Assert.Single(listed.Methods);
        stripe.Verify(provider => provider.GetPaymentMethodAsync("pm_test", It.IsAny<CancellationToken>()), Times.Once);
        stripe.Verify(provider => provider.SetAllowRedisplayAsync("pm_test", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(fault != CommitFault.None, database.Commits.Failed > 0);
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task DefaultAndRemove_AreShopperScopedAndPromoteNextMethod(CommitFault fault)
    {
        var first = Card(ShopperId, "pm_first", "Visa", "1111", isDefault: true, createdAt: DateTime.UtcNow.AddMinutes(-1));
        var second = Card(ShopperId, "pm_second", "Mastercard", "2222", isDefault: false, createdAt: DateTime.UtcNow);
        await database.SeedAsync(first, second);
        var stripe = new Mock<IStripeSavedCardProvider>(MockBehavior.Strict);
        stripe.Setup(provider => provider.DetachPaymentMethodAsync("pm_second", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var service = database.CreatePaymentMethodService(stripe.Object);
        database.Commits.Fault = fault;
        Assert.False(await service.SetDefaultAsync(Guid.NewGuid(), second.Id, CancellationToken.None));
        Assert.True(await service.SetDefaultAsync(ShopperId, second.Id, CancellationToken.None));
        Assert.True(await service.RemoveAsync(Guid.NewGuid(), second.Id, CancellationToken.None));
        Assert.True(await service.RemoveAsync(ShopperId, second.Id, CancellationToken.None));
        var listed = await service.ListAsync(ShopperId, CancellationToken.None);

        Assert.Single(listed.Methods);
        Assert.Equal(first.Id, listed.Methods[0].Id);
        Assert.True(listed.Methods[0].IsDefault);
        stripe.Verify(provider => provider.DetachPaymentMethodAsync("pm_second", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(fault != CommitFault.None, database.Commits.Failed > 0);
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task RemoveAll_FailurePreservesRowsAndRetryCleansEvenWhenFeatureFlagIsOff(CommitFault fault)
    {
        var payment = Card(ShopperId, "pm_test", "Visa", "4242", isDefault: true, createdAt: DateTime.UtcNow);
        var profile = new StorefrontPaymentProfile
        {
            Id = Guid.NewGuid(), ShopperId = ShopperId, StripeCustomerId = "cus_test"
        };
        var setup = new StorefrontPaymentSetup
        {
            Id = Guid.NewGuid(), ShopperId = ShopperId, RequestId = Guid.NewGuid(),
            StripeSetupIntentId = "seti_test", Consent = true
        };
        await database.SeedAsync(payment, profile, setup);
        var stripe = new Mock<IStripeSavedCardProvider>(MockBehavior.Strict);
        stripe.Setup(provider => provider.GetSetupIntentForCleanupAsync("seti_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeSetupIntentSnapshot("seti_test", null, "cus_test", "requires_payment_method", null));
        stripe.Setup(provider => provider.CancelSetupIntentAsync("seti_test", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        stripe.SetupSequence(provider => provider.DetachPaymentMethodAsync("pm_test", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Stripe unavailable"))
            .Returns(Task.CompletedTask);
        stripe.Setup(provider => provider.DeleteCustomerAsync("cus_test", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var service = database.CreatePaymentMethodService(stripe.Object, enabled: false);
        database.Commits.Fault = fault;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAllAsync(ShopperId, CancellationToken.None));
        using (var context = database.CreateContext())
        {
            Assert.Single(await context.StorefrontSavedPaymentMethods.ToListAsync());
            Assert.Single(await context.StorefrontPaymentSetup.ToListAsync());
            Assert.True((await context.StorefrontPaymentProfile.SingleAsync()).IsDeleting);
        }

        await service.RemoveAllAsync(ShopperId, CancellationToken.None);
        await service.RemoveAllAsync(ShopperId, CancellationToken.None);
        using (var context = database.CreateContext())
        {
            Assert.Empty(await context.StorefrontSavedPaymentMethods.ToListAsync());
            Assert.Empty(await context.StorefrontPaymentSetup.ToListAsync());
            Assert.Empty(await context.StorefrontPaymentProfile.ToListAsync());
        }

        stripe.Verify(provider => provider.DetachPaymentMethodAsync("pm_test", It.IsAny<CancellationToken>()), Times.Exactly(2));
        stripe.Verify(provider => provider.DeleteCustomerAsync("cus_test", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(fault != CommitFault.None, database.Commits.Failed > 0);
    }

    private static StorefrontPaymentSetupRequestDTO Request(Guid requestId, string? name, bool consent) =>
        new(ShopperId, requestId, name, consent);

    private static StorefrontSavedPaymentMethodRecord Card(
        Guid shopperId, string stripeId, string brand, string lastFour, bool isDefault, DateTime createdAt) => new()
    {
        Id = Guid.NewGuid(),
        ShopperId = shopperId,
        StripeCustomerId = "cus_test",
        StripePaymentMethodId = stripeId,
        Name = brand,
        Brand = brand,
        LastFour = lastFour,
        IsDefault = isDefault,
        CreatedAt = createdAt
    };
}
