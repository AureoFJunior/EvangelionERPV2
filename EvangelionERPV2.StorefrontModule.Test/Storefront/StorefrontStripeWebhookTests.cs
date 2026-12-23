using EvangelionERPV2.TestSupport;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EvangelionERPV2.StorefrontModule.Test;

/// <summary>Real (non-simulated) Stripe checkouts: the webhook settles, transfers and refunds through a mocked provider.</summary>
public sealed class StorefrontStripeWebhookTests : IDisposable
{
    private readonly StorefrontTestContext _database = new();
    private readonly Mock<IStripeCheckoutProvider> _stripe = new(MockBehavior.Strict);
    private readonly Clock _clock = new();

    public StorefrontStripeWebhookTests() =>
        _stripe.Setup(provider => provider.FindRefundAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StripeRefundSnapshot?)null);

    public void Dispose() => _database.Dispose();

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);
    }

    private StorefrontCheckoutService Service() =>
        _database.CreateCheckoutService(_clock, simulate: false, stripeCheckout: _stripe.Object, stripeEnabled: true);

    private async Task<(Enterprise Aurora, Enterprise Traco, StorefrontCheckout Checkout)> StripeCheckoutAsync(decimal penStockAtPayment = 5,
        StorefrontPaymentMethod method = StorefrontPaymentMethod.Pix, int installments = 1)
    {
        var aurora = Build.ListedShop("aurora", "Cerâmica Aurora");
        var traco = Build.ListedShop("traco", "Papelaria Traço");
        aurora.StripeConnectedAccountId = "acct_aurora";
        traco.StripeConnectedAccountId = "acct_traco";
        var mug = Build.Item(aurora, "Caneca", 79m);
        var pen = Build.Item(traco, "Lapiseira", 58m);
        await _database.SeedAsync(aurora, traco, mug, pen);
        _stripe.Setup(provider => provider.ValidateConnectedAccountsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _stripe.Setup(provider => provider.CreateSessionAsync(It.IsAny<StorefrontCheckout>(), It.IsAny<StorefrontQuoteDTO>(),
                It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", "cs_1_secret", "pi_1", "unpaid"));

        var created = await Service().CreateAsync(new StorefrontCheckoutRequestDTO(
            [new StorefrontCartLineDTO(mug.Id, 1), new StorefrontCartLineDTO(pen.Id, 2)],
            new StorefrontCustomerDTO("ana@example.com", "Ana Souza", "52998224725", "11987654321", false),
            new StorefrontAddressDTO("01310100", "Avenida Paulista", "1000", null, "Bela Vista", "São Paulo", "SP"),
            method, 235m, null, installments));
        using var context = _database.CreateContext();
        if (penStockAtPayment != 5)
            await context.Product.Where(p => p.Id == pen.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.StorageQuantity, penStockAtPayment));
        return (aurora, traco, await context.StorefrontCheckout.AsNoTracking().SingleAsync(c => c.Id == created.Checkout!.Id));
    }

    private void Delivers(string payload, StripeCheckoutWebhookSnapshot snapshot) =>
        _stripe.Setup(provider => provider.VerifyWebhookAsync(payload, "sig", It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);

    private static StripeCheckoutWebhookSnapshot Paid(StorefrontCheckout checkout, string eventId = "evt_paid") =>
        new(eventId, "checkout.session.completed", "cs_1", "pi_1", "paid",
            StripeCheckoutProvider.ToMinor(checkout.TotalWithInterest ?? checkout.TotalValue), "brl", checkout.Id.ToString());

    private static StripeCheckoutWebhookSnapshot RefundEvent(string eventId, string refundId, string status, string? checkoutId) =>
        new(eventId, "charge.refund.updated", null, "pi_1", "", 13600, "brl", null, null, new StripeRefundSnapshot(refundId, status, checkoutId));

    private void TransfersSucceed(long feeMinor = 1000)
    {
        _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>())).ReturnsAsync(feeMinor);
        _stripe.Setup(provider => provider.CreateTransferAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), "pi_1",
                It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid _, string destination, string _, long _, CancellationToken _) => $"tr_{destination}");
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task PaidWebhook_TransfersToTheStoreThatShipped_AndKeepsAPendingRefundForTheOutOfStockStore(CommitFault fault)
    {
        var (aurora, traco, checkout) = await StripeCheckoutAsync(penStockAtPayment: 0);
        TransfersSucceed();
        _stripe.Setup(provider => provider.CreateRefundAsync(checkout.Id, traco.Id, "pi_1", 13600, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeRefundSnapshot("re_traco", "pending", checkout.Id.ToString()));
        Delivers("paid", Paid(checkout));

        _database.Commits.Fault = fault;
        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Equal((int)StorefrontCheckoutStatus.Paid, (await context.StorefrontCheckout.SingleAsync()).Status);
        var transfer = await context.StorefrontPaymentTransfers.SingleAsync();
        Assert.Equal((aurora.Id, "acct_aurora", "tr_acct_aurora", 9900L - 421), (transfer.EnterpriseId, transfer.StripeConnectedAccountId,
            transfer.StripeTransferId, transfer.AmountMinor));
        var refund = await context.StorefrontPaymentRefunds.SingleAsync();
        Assert.Equal((traco.Id, "re_traco", "pending", 13600L), (refund.EnterpriseId, refund.StripeRefundId, refund.Status, refund.AmountMinor));
        Assert.Equal([aurora.Id], await context.Order.Select(o => o.EnterpriseId!.Value).ToListAsync());
        Assert.Equal(fault != CommitFault.None, _database.Commits.Failed > 0);
    }

    [Fact]
    public async Task ARefundStripeAlreadyMade_WhoseRowWasNeverSaved_StaysARefundAfterARestock()
    {
        var (aurora, traco, checkout) = await StripeCheckoutAsync();
        TransfersSucceed();
        _stripe.Setup(provider => provider.FindRefundAsync(checkout.Id, traco.Id, "pi_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeRefundSnapshot("re_traco", "succeeded", checkout.Id.ToString()));
        _stripe.Setup(provider => provider.CreateRefundAsync(checkout.Id, traco.Id, "pi_1", 13600, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeRefundSnapshot("re_traco", "succeeded", checkout.Id.ToString()));
        Delivers("paid", Paid(checkout));

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Equal([aurora.Id], await context.Order.Select(o => o.EnterpriseId!.Value).ToListAsync());
        Assert.Equal([aurora.Id], await context.StorefrontPaymentTransfers.Select(t => t.EnterpriseId).ToListAsync());
        var refund = await context.StorefrontPaymentRefunds.SingleAsync();
        Assert.Equal((traco.Id, "re_traco"), (refund.EnterpriseId, refund.StripeRefundId));
        Assert.Equal((int)StorefrontCheckoutStatus.Paid, (await context.StorefrontCheckout.SingleAsync()).Status);
    }

    [Fact]
    public async Task ARecordedLiveRefund_KeepsTheStoreRefunded_EvenWhenStockCameBack()
    {
        var (aurora, traco, checkout) = await StripeCheckoutAsync();
        await _database.SeedAsync(new StorefrontPaymentRefund
        {
            Id = Guid.NewGuid(), CheckoutId = checkout.Id, EnterpriseId = traco.Id, StripeRefundId = "re_traco", Status = "pending", AmountMinor = 13600
        });
        TransfersSucceed();
        Delivers("paid", Paid(checkout));

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Equal([aurora.Id], await context.Order.Select(o => o.EnterpriseId!.Value).ToListAsync());
        Assert.Equal([aurora.Id], await context.StorefrontPaymentTransfers.Select(t => t.EnterpriseId).ToListAsync());
        _stripe.Verify(provider => provider.CreateRefundAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResumePayment_HandsBackTheStillOpenSession_WithoutOpeningAnother()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", "cs_1_secret", "pi_1", "unpaid", "open"));

        var resumed = await Service().ResumePaymentAsync(checkout.Id);

        Assert.Equal(("cs_1_secret", "https://checkout.stripe.com/cs_1"), (resumed!.PaymentClientSecret, resumed.PaymentUrl));
        _stripe.Verify(provider => provider.CreateSessionAsync(It.IsAny<StorefrontCheckout>(), It.IsAny<StorefrontQuoteDTO>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AStripePixCheckoutPastThePixDeadline_StaysAwaitingPayment_AndResumable_WhileItsSessionIsOpen()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        using (var context = _database.CreateContext())
            await context.StorefrontCheckout.Where(c => c.Id == checkout.Id).ExecuteUpdateAsync(set => set
                .SetProperty(c => c.CreatedAt, new DateTime(2026, 9, 30, 11, 0, 0))
                .SetProperty(c => c.PixExpiresAt, new DateTime(2026, 9, 30, 11, 30, 0)));
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", "cs_1_secret", "pi_1", "unpaid", "open"));

        var read = (await Service().GetAsync(checkout.Id))!;
        Assert.Equal((StorefrontCheckoutStatus.AwaitingPayment, (StorefrontPixDTO?)null), (read.Status, read.Pix));
        Assert.Equal("cs_1_secret", (await Service().ResumePaymentAsync(checkout.Id))!.PaymentClientSecret);
    }

    [Fact]
    public async Task ResumePayment_ExpiresTheCheckout_WhenStripeSaysTheSessionExpired_AndStripeIsOff()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", null, "pi_1", "unpaid", "expired"));

        var resumed = await _database.CreateCheckoutService(_clock, simulate: false, stripeCheckout: _stripe.Object, stripeEnabled: false)
            .ResumePaymentAsync(checkout.Id);

        Assert.Equal((StorefrontCheckoutStatus.Expired, (string?)null), (resumed!.Status, resumed.PaymentClientSecret));
    }

    private async Task AgeAsync(Guid checkoutId, int hours)
    {
        using var context = _database.CreateContext();
        await context.StorefrontCheckout.Where(c => c.Id == checkoutId).ExecuteUpdateAsync(set => set
            .SetProperty(c => c.CreatedAt, new DateTime(2026, 9, 30, 12, 0, 0).AddHours(-hours))
            .SetProperty(c => c.UpdatedAt, (DateTime?)null));
    }

    private async Task<StorefrontCheckout> SavedAsync()
    {
        using var context = _database.CreateContext();
        return await context.StorefrontCheckout.AsNoTracking().SingleAsync();
    }

    private void SessionIs(string status, string paymentStatus = "unpaid", long? amount = null, string? checkoutId = null) =>
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", null, "pi_1", paymentStatus, status,
                amount, "brl", checkoutId, "payment"));

    [Fact]
    public async Task CreatingACheckout_NeverAsksStripeAboutOldOnes()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        await AgeAsync(checkout.Id, 27);

        await Service().CreateAsync(new StorefrontCheckoutRequestDTO([],
            new StorefrontCustomerDTO("ana@example.com", "Ana Souza", "52998224725", "11987654321", false),
            new StorefrontAddressDTO("01310100", "Avenida Paulista", "1000", null, "Bela Vista", "São Paulo", "SP"),
            StorefrontPaymentMethod.Pix, 0m, null, 1));

        _stripe.Verify(provider => provider.GetSessionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal((int)StorefrontCheckoutStatus.AwaitingPayment, (await SavedAsync()).Status);
    }

    [Fact]
    public async Task TheReconcileSweep_ExpiresAStripeCheckoutPast26Hours_OnceStripeSaysItsSessionExpired_AndAPaymentStillSettles()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        await AgeAsync(checkout.Id, 25);
        Assert.Equal(0, await Service().ReconcileAbandonedStripeCheckoutsAsync(CancellationToken.None));
        await AgeAsync(checkout.Id, 27);
        SessionIs("expired");

        Assert.Equal(1, await Service().ReconcileAbandonedStripeCheckoutsAsync(CancellationToken.None));
        Assert.Equal((int)StorefrontCheckoutStatus.Expired, (await SavedAsync()).Status);

        TransfersSucceed();
        Delivers("paid", Paid(checkout));
        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);
        Assert.Equal((int)StorefrontCheckoutStatus.Paid, (await SavedAsync()).Status);
    }

    [Theory]
    [InlineData("open")]
    [InlineData(null)]
    public async Task TheReconcileSweep_TouchesACheckoutItSkips_SoTheQueueMovesOn(string? status)
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        await AgeAsync(checkout.Id, 27);
        if (status is null)
            _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        else
            SessionIs(status);

        Assert.Equal(1, await Service().ReconcileAbandonedStripeCheckoutsAsync(CancellationToken.None));
        Assert.Equal(0, await Service().ReconcileAbandonedStripeCheckoutsAsync(CancellationToken.None));

        var saved = await SavedAsync();
        Assert.Equal(((int)StorefrontCheckoutStatus.AwaitingPayment, new DateTime(2026, 9, 30, 12, 0, 0)), (saved.Status, saved.UpdatedAt));
    }

    [Fact]
    public async Task TheReconcileSweep_SettlesACheckoutPaidAtStripeWhoseWebhookNeverArrived()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        await AgeAsync(checkout.Id, 27);
        TransfersSucceed();
        SessionIs("complete", "paid", StripeCheckoutProvider.ToMinor(checkout.TotalWithInterest ?? checkout.TotalValue), checkout.Id.ToString());

        await Service().ReconcileAbandonedStripeCheckoutsAsync(CancellationToken.None);

        var saved = await SavedAsync();
        Assert.Equal(((int)StorefrontCheckoutStatus.Paid, "pi_1"), (saved.Status, saved.StripePaymentIntentId));
        using var context = _database.CreateContext();
        Assert.Equal("reconcile:cs_1", (await context.StorefrontStripeWebhookEvents.SingleAsync()).StripeEventId);
    }

    [Fact]
    public async Task TheReconcileSweep_RefusesAPaidSessionWhoseAmountDoesNotMatch_AndLeavesTheCheckoutAwaitingPayment()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        await AgeAsync(checkout.Id, 27);
        SessionIs("complete", "paid", 1, checkout.Id.ToString());

        Assert.Equal(1, await Service().ReconcileAbandonedStripeCheckoutsAsync(CancellationToken.None));

        Assert.Equal((int)StorefrontCheckoutStatus.AwaitingPayment, (await SavedAsync()).Status);
        using var context = _database.CreateContext();
        Assert.False(await context.StorefrontStripeWebhookEvents.AnyAsync());
    }

    [Fact]
    public async Task ResumePayment_ReplacesAnExpiredSession_OnTheSameCheckout()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", null, "pi_1", "unpaid", "expired"));
        string? replacing = null;
        _stripe.Setup(provider => provider.CreateSessionAsync(It.Is<StorefrontCheckout>(c => c.Id == checkout.Id), It.IsAny<StorefrontQuoteDTO>(),
                It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .Callback((StorefrontCheckout c, StorefrontQuoteDTO _, string _, string? _, CancellationToken _) => replacing = c.StripeCheckoutSessionId)
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_2", "https://checkout.stripe.com/cs_2", "cs_2_secret", "pi_2", "unpaid", "open"));

        var resumed = await Service().ResumePaymentAsync(checkout.Id);

        Assert.Equal(("cs_2_secret", "cs_1"), (resumed!.PaymentClientSecret, replacing));
        using var context = _database.CreateContext();
        var saved = await context.StorefrontCheckout.SingleAsync();
        Assert.Equal(("cs_2", "pi_2", checkout.Id), (saved.StripeCheckoutSessionId, saved.StripePaymentIntentId, saved.Id));
    }

    [Fact]
    public async Task ResumePayment_GivesNoSecret_OnceTheCheckoutIsNoLongerAwaitingPayment_AndNothingForAnUnknownId()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        using (var context = _database.CreateContext())
            await context.StorefrontCheckout.ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, (int)StorefrontCheckoutStatus.Declined));

        var resumed = await Service().ResumePaymentAsync(checkout.Id);

        Assert.Null(resumed!.PaymentClientSecret);
        Assert.Null(await Service().ResumePaymentAsync(Guid.NewGuid()));
        _stripe.Verify(provider => provider.GetSessionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<StorefrontCheckout> ExpiredByStripeAsync(Action<string>? replacing = null,
        StorefrontPaymentMethod method = StorefrontPaymentMethod.Card)
    {
        var (_, _, checkout) = await StripeCheckoutAsync(method: method, installments: method == StorefrontPaymentMethod.Card ? 3 : 1);
        Delivers("expired", new StripeCheckoutWebhookSnapshot("evt_expired", "checkout.session.expired", "cs_1", null, "unpaid",
            StripeCheckoutProvider.ToMinor(checkout.TotalWithInterest ?? checkout.TotalValue), "brl", checkout.Id.ToString()));
        await Service().HandleStripeWebhookAsync("expired", "sig", CancellationToken.None);
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", null, null, "unpaid", "expired"));
        _stripe.Setup(provider => provider.CreateSessionAsync(It.Is<StorefrontCheckout>(c => c.Id == checkout.Id), It.IsAny<StorefrontQuoteDTO>(),
                It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .Callback((StorefrontCheckout c, StorefrontQuoteDTO _, string _, string? _, CancellationToken _) => replacing?.Invoke(c.StripeCheckoutSessionId!))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_2", "https://checkout.stripe.com/cs_2", "cs_2_secret", null, "unpaid", "open"));
        return checkout;
    }

    [Theory]
    [InlineData(StorefrontPaymentMethod.Card)]
    [InlineData(StorefrontPaymentMethod.Pix)]
    public async Task ResumePayment_AfterStripesExpiredEvent_ReopensAStillValidCheckoutWithANewSession(StorefrontPaymentMethod method)
    {
        string? replacing = null;
        var checkout = await ExpiredByStripeAsync(id => replacing = id, method);
        using (var before = _database.CreateContext())
            Assert.Equal((int)StorefrontCheckoutStatus.Expired, (await before.StorefrontCheckout.SingleAsync()).Status);

        var resumed = await Service().ResumePaymentAsync(checkout.Id);

        Assert.Equal((StorefrontCheckoutStatus.AwaitingPayment, "cs_2_secret", "cs_1"), (resumed!.Status, resumed.PaymentClientSecret, replacing));
        using var context = _database.CreateContext();
        var saved = await context.StorefrontCheckout.SingleAsync();
        Assert.Equal(((int)StorefrontCheckoutStatus.AwaitingPayment, "cs_2"), (saved.Status, saved.StripeCheckoutSessionId));
        Assert.True(saved.PixExpiresAt is null || saved.PixExpiresAt > new DateTime(2026, 9, 30, 12, 0, 0));
    }

    public static TheoryData<string> CartChanges => new() { "price", "stock", "store" };

    [Theory]
    [MemberData(nameof(CartChanges))]
    public async Task ResumePayment_AfterStripesExpiredEvent_LeavesItExpired_WhenTheCartNoLongerHolds(string change)
    {
        var checkout = await ExpiredByStripeAsync();
        using (var context = _database.CreateContext())
        {
            var pen = await context.Product.SingleAsync(p => p.Name == "Lapiseira");
            if (change == "price") await context.Product.Where(p => p.Id == pen.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.DefaultValue, 60m));
            if (change == "stock") await context.Product.Where(p => p.Id == pen.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.StorageQuantity, 0m));
            if (change == "store") await context.Enterprise.Where(e => e.Id == pen.EnterpriseId)
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.StripeConnectedAccountId, (string?)null));
        }

        var resumed = await Service().ResumePaymentAsync(checkout.Id);

        Assert.Equal((StorefrontCheckoutStatus.Expired, (string?)null), (resumed!.Status, resumed.PaymentClientSecret));
        using var check = _database.CreateContext();
        Assert.Equal("cs_1", (await check.StorefrontCheckout.SingleAsync()).StripeCheckoutSessionId);
    }

    [Fact]
    public async Task ResumePayment_BeforeStripesExpiredEventArrives_ExpiresTheCheckoutWhenTheCartNoLongerHolds()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", null, "pi_1", "unpaid", "expired"));
        using (var context = _database.CreateContext())
            await context.Product.Where(p => p.Name == "Lapiseira").ExecuteUpdateAsync(set => set.SetProperty(p => p.DefaultValue, 60m));

        var resumed = await Service().ResumePaymentAsync(checkout.Id);

        Assert.Equal((StorefrontCheckoutStatus.Expired, (string?)null), (resumed!.Status, resumed.PaymentClientSecret));
        using var check = _database.CreateContext();
        var saved = await check.StorefrontCheckout.SingleAsync();
        Assert.Equal(((int)StorefrontCheckoutStatus.Expired, "cs_1"), (saved.Status, saved.StripeCheckoutSessionId));
        _stripe.Verify(provider => provider.CreateSessionAsync(It.IsAny<StorefrontCheckout>(), It.IsAny<StorefrontQuoteDTO>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResumePayment_GivesNoSecret_ForASessionStripeAlreadyCompleted()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        _stripe.Setup(provider => provider.GetSessionAsync("cs_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", "cs_1_secret", "pi_1", "paid", "complete"));

        Assert.Null((await Service().ResumePaymentAsync(checkout.Id))!.PaymentClientSecret);
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task DuplicateDelivery_IsAcknowledgedWithoutSettlingTwice(CommitFault fault)
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        TransfersSucceed();
        Delivers("paid", Paid(checkout));

        _database.Commits.Fault = fault;
        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);
        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Single(await context.StorefrontStripeWebhookEvents.ToListAsync());
        Assert.Equal(2, await context.Order.CountAsync());
        Assert.Equal(1, (await context.StorefrontCheckout.SingleAsync()).SettleAttempts);
        _stripe.Verify(provider => provider.CreateTransferAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal(fault != CommitFault.None, _database.Commits.Failed > 0);
    }

    [Fact]
    public async Task ASettlementThatThrows_LeavesTheEventUnrecorded_SoStripesRedeliveryFinishesIt()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>())).ReturnsAsync(1000);
        _stripe.SetupSequence(provider => provider.CreateTransferAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), "pi_1",
                It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Stripe unavailable"))
            .ReturnsAsync("tr_1")
            .ReturnsAsync("tr_2");
        Delivers("paid", Paid(checkout));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None));
        using (var context = _database.CreateContext())
        {
            Assert.Empty(await context.StorefrontStripeWebhookEvents.ToListAsync());
            Assert.Equal((int)StorefrontCheckoutStatus.Settling, (await context.StorefrontCheckout.SingleAsync()).Status);
        }

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var check = _database.CreateContext();
        Assert.Equal((int)StorefrontCheckoutStatus.Paid, (await check.StorefrontCheckout.SingleAsync()).Status);
        Assert.Equal(2, await check.StorefrontPaymentTransfers.CountAsync());
        Assert.Equal(2, await check.Order.CountAsync());
    }

    [Fact]
    public async Task RefundWebhook_RecordsAFailedRefundAndAlertsThePlatform()
    {
        var (_, traco, checkout) = await StripeCheckoutAsync();
        await _database.SeedAsync(
            new User
            {
                Id = Guid.NewGuid(), FirstName = "Limen", LastName = "Storefront", UserName = "limen", Password = "x", Email = "s@limen.local",
                ProfilePicture = "", PhoneNumber = "", IsServiceAccount = true, EnterpriseId = StorefrontTestContext.PlatformEnterpriseId, IsActive = true
            },
            new StorefrontPaymentRefund
            {
                Id = Guid.NewGuid(), CheckoutId = checkout.Id, EnterpriseId = traco.Id, StripeRefundId = "re_traco", Status = "pending", AmountMinor = 13600
            });
        Delivers("failed", RefundEvent("evt_refund_failed", "re_traco", "failed", checkout.Id.ToString()));
        Delivers("late-pending", RefundEvent("evt_refund_pending", "re_traco", "pending", checkout.Id.ToString()));

        await Service().HandleStripeWebhookAsync("failed", "sig", CancellationToken.None);
        await Service().HandleStripeWebhookAsync("late-pending", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Equal("failed", (await context.StorefrontPaymentRefunds.SingleAsync()).Status);
        var alert = await context.Notification.SingleAsync();
        Assert.Equal(EnumNotificationSeverity.Critical, alert.Severity);
        Assert.Contains("re_traco", alert.Body);
    }

    [Fact]
    public async Task RefundWebhook_ForAKnownCheckoutBeforeTheRefundIsRecorded_FailsSoStripeRetries_AndAForeignRefundIsIgnored()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        Delivers("early", RefundEvent("evt_refund_early", "re_unknown", "succeeded", checkout.Id.ToString()));
        Delivers("foreign", RefundEvent("evt_refund_foreign", "re_dashboard", "succeeded", null));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().HandleStripeWebhookAsync("early", "sig", CancellationToken.None));
        await Service().HandleStripeWebhookAsync("foreign", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Equal(["evt_refund_foreign"], await context.StorefrontStripeWebhookEvents.Select(e => e.StripeEventId).ToListAsync());
    }

    public static TheoryData<string?, string?, string?> UnknownSessions => new()
    {
        { "cs_1", "subscription", "checkout" },
        { "cs_1", "payment", null },
        { "cs_never_created", "payment", "checkout" },
        { null, null, null }
    };

    [Theory]
    [MemberData(nameof(UnknownSessions))]
    public async Task ACheckoutSessionThisErpDoesNotOwn_IsRecordedAndIgnored(string? sessionId, string? mode, string? checkoutId)
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        Delivers("other", new StripeCheckoutWebhookSnapshot("evt_other", "checkout.session.completed", sessionId, "pi_other", "paid", 23500, "brl",
            checkoutId is null ? null : checkout.Id.ToString(), mode));

        await Service().HandleStripeWebhookAsync("other", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Single(await context.StorefrontStripeWebhookEvents.ToListAsync());
        Assert.Equal((int)StorefrontCheckoutStatus.AwaitingPayment, (await context.StorefrontCheckout.SingleAsync()).Status);
        Assert.Empty(await context.Order.ToListAsync());
    }

    [Fact]
    public async Task EachStoreIsPaidItsShareOfTheCharge_LessItsShareOfTheStripeFee()
    {
        var (aurora, traco, checkout) = await StripeCheckoutAsync();
        TransfersSucceed(feeMinor: 1000);
        Delivers("paid", Paid(checkout));

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        _stripe.Verify(provider => provider.CreateTransferAsync(checkout.Id, aurora.Id, "acct_aurora", "pi_1", 9900 - 421, It.IsAny<CancellationToken>()));
        _stripe.Verify(provider => provider.CreateTransferAsync(checkout.Id, traco.Id, "acct_traco", "pi_1", 13600 - 579, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task InstallmentInterestIsSplitAcrossStores_AndAnOutOfStockRefundReturnsTheStoresInterestToo()
    {
        var (aurora, traco, checkout) = await StripeCheckoutAsync(penStockAtPayment: 0, method: StorefrontPaymentMethod.Card, installments: 3);
        var charged = StripeCheckoutProvider.ToMinor(checkout.TotalWithInterest!.Value);
        Assert.True(charged > 23500);
        var auroraShare = charged * 9900 / 23500;
        var tracoShare = charged - auroraShare;
        TransfersSucceed(feeMinor: 0);
        _stripe.Setup(provider => provider.CreateRefundAsync(checkout.Id, traco.Id, "pi_1", tracoShare, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeRefundSnapshot("re_traco", "succeeded", checkout.Id.ToString()));
        Delivers("paid", Paid(checkout));

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        var transfer = await context.StorefrontPaymentTransfers.SingleAsync();
        var refund = await context.StorefrontPaymentRefunds.SingleAsync();
        Assert.Equal((aurora.Id, auroraShare), (transfer.EnterpriseId, transfer.AmountMinor));
        Assert.Equal((traco.Id, tracoShare), (refund.EnterpriseId, refund.AmountMinor));
        Assert.True(refund.AmountMinor > 13600);
        Assert.Equal(charged, transfer.AmountMinor + refund.AmountMinor);
    }

    [Theory]
    [InlineData(100L, new long[] { 1, 1, 1 }, new long[] { 33, 33, 34 })]
    [InlineData(1000L, new long[] { 9900, 13600 }, new long[] { 421, 579 })]
    [InlineData(24317L, new long[] { 9900, 13600 }, new long[] { 10244, 14073 })]
    [InlineData(1L, new long[] { 5000, 5000 }, new long[] { 0, 1 })]
    [InlineData(0L, new long[] { 9900, 13600 }, new long[] { 0, 0 })]
    [InlineData(101L, new long[] { 30, 70, 0 }, new long[] { 30, 71, 0 })]
    public void AllocateMinor_GivesTheRemainderToTheLastStore_OrTheHeaviestWhenTheLastWeighsNothing(long total, long[] weights, long[] expected)
    {
        var parts = StorefrontCheckoutService.AllocateMinor(total, weights);

        Assert.Equal(expected, parts);
        Assert.Equal(total, parts.Sum());
    }

    [Fact]
    public async Task ATinyStoreWhoseFeeShareCoversItsShare_GetsNoTransfer_AndSettlementStillCompletes()
    {
        var big = Build.ListedShop("big", "Loja Grande");
        var tiny = Build.ListedShop("tiny", "Loja Mínima");
        big.StripeConnectedAccountId = "acct_big";
        tiny.StripeConnectedAccountId = "acct_tiny";
        tiny.StorefrontShippingFee = 0m;
        var sofa = Build.Item(big, "Sofá", 9980m);
        var sticker = Build.Item(tiny, "Adesivo", 0.01m);
        await _database.SeedAsync(big, tiny, sofa, sticker);
        _stripe.Setup(provider => provider.ValidateConnectedAccountsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _stripe.Setup(provider => provider.CreateSessionAsync(It.IsAny<StorefrontCheckout>(), It.IsAny<StorefrontQuoteDTO>(),
                It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", "cs_1_secret", "pi_1", "unpaid"));
        var created = await Service().CreateAsync(new StorefrontCheckoutRequestDTO(
            [new StorefrontCartLineDTO(sofa.Id, 1), new StorefrontCartLineDTO(sticker.Id, 1)],
            new StorefrontCustomerDTO("ana@example.com", "Ana Souza", "52998224725", "11987654321", false),
            new StorefrontAddressDTO("01310100", "Avenida Paulista", "1000", null, "Bela Vista", "São Paulo", "SP"),
            StorefrontPaymentMethod.Pix, 10000.01m, null));
        StorefrontCheckout checkout;
        using (var read = _database.CreateContext())
            checkout = await read.StorefrontCheckout.AsNoTracking().SingleAsync(c => c.Id == created.Checkout!.Id);
        TransfersSucceed(feeMinor: 39999);
        Delivers("paid", Paid(checkout));

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        Assert.Equal((int)StorefrontCheckoutStatus.Paid, (await context.StorefrontCheckout.SingleAsync()).Status);
        var transfers = await context.StorefrontPaymentTransfers.ToListAsync();
        Assert.Equal((0L, ""), transfers.Where(t => t.EnterpriseId == tiny.Id).Select(t => (t.AmountMinor, t.StripeTransferId)).Single());
        Assert.Equal(1000000L - 39998, transfers.Single(t => t.EnterpriseId == big.Id).AmountMinor);
        _stripe.Verify(provider => provider.CreateTransferAsync(It.IsAny<Guid>(), tiny.Id, It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASweepStoppedByShutdown_LeavesTheCheckoutSettling_WithoutCountingAnAttempt()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        using (var context = _database.CreateContext())
            await context.StorefrontCheckout.ExecuteUpdateAsync(set => set
                .SetProperty(c => c.Status, (int)StorefrontCheckoutStatus.Settling)
                .SetProperty(c => c.UpdatedAt, new DateTime(2026, 9, 30, 11, 0, 0)));
        using var shutdown = new CancellationTokenSource();
        TransfersSucceed();
        _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>()))
            .Callback(shutdown.Cancel)
            .ReturnsAsync(1000L);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().RetryStuckSettlementsAsync(TimeSpan.Zero, shutdown.Token));

        using var check = _database.CreateContext();
        var saved = await check.StorefrontCheckout.SingleAsync();
        Assert.Equal(((int)StorefrontCheckoutStatus.Settling, 0), (saved.Status, saved.SettleAttempts));
        Assert.Equal(1, await check.StorefrontPaymentTransfers.CountAsync());
    }

    private async Task SeedServiceAccountAsync() => await _database.SeedAsync(new User
    {
        Id = Guid.NewGuid(), FirstName = "Limen", LastName = "Storefront", UserName = "limen", Password = "x", Email = "s@limen.local",
        ProfilePicture = "", PhoneNumber = "", IsServiceAccount = true, EnterpriseId = StorefrontTestContext.PlatformEnterpriseId, IsActive = true
    });

    [Fact]
    public async Task WhenTheAlertItselfFails_TheSettlementsOwnErrorIsWhatSurfaces()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        await SeedServiceAccountAsync();
        using (var context = _database.CreateContext())
        {
            await context.StorefrontCheckout.ExecuteUpdateAsync(set => set.SetProperty(c => c.SettleAttempts, StorefrontCheckoutService.MaxSettleAttempts - 1));
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER notification_down BEFORE INSERT ON Notification BEGIN SELECT RAISE(ABORT, 'notifications down'); END;");
        }
        _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Stripe unavailable"));
        Delivers("paid", Paid(checkout));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None));

        Assert.Equal("Stripe unavailable", thrown.Message);
        using var check = _database.CreateContext();
        Assert.Equal(StorefrontCheckoutService.MaxSettleAttempts, (await check.StorefrontCheckout.SingleAsync()).SettleAttempts);
    }

    [Fact]
    public async Task WhenForgettingTheEventFails_TheSettlementsOwnErrorIsWhatSurfaces()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        using (var context = _database.CreateContext())
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER webhook_event_kept BEFORE DELETE ON StorefrontStripeWebhookEvent BEGIN SELECT RAISE(ABORT, 'delete refused'); END;");
        _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Stripe unavailable"));
        Delivers("paid", Paid(checkout));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None));

        Assert.Equal("Stripe unavailable", thrown.Message);
    }

    [Fact]
    public async Task AStripeTransferThatDoesNotMatchTheShare_FailsEachSettlement_AndAlertsThePlatformOnce()
    {
        var (aurora, _, checkout) = await StripeCheckoutAsync();
        await SeedServiceAccountAsync();
        TransfersSucceed();
        _stripe.Setup(provider => provider.CreateTransferAsync(checkout.Id, aurora.Id, "acct_aurora", "pi_1", It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StripeAdoptionMismatchException("Stripe transfer tr_x is 1, the store's share is 9479."));
        Delivers("paid", Paid(checkout));

        await Assert.ThrowsAsync<StripeAdoptionMismatchException>(() => Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None));
        await Assert.ThrowsAsync<StripeAdoptionMismatchException>(() => Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None));

        using var context = _database.CreateContext();
        Assert.Equal((int)StorefrontCheckoutStatus.Settling, (await context.StorefrontCheckout.SingleAsync()).Status);
        Assert.Empty(await context.StorefrontPaymentTransfers.ToListAsync());
        var alert = await context.Notification.SingleAsync();
        Assert.Equal(EnumNotificationSeverity.Critical, alert.Severity);
        Assert.Contains("tr_x", alert.Body);
    }

    [Fact]
    public async Task AMismatchWhoseAlertFails_StillSurfacesTheMismatch()
    {
        var (aurora, _, checkout) = await StripeCheckoutAsync();
        await SeedServiceAccountAsync();
        using (var context = _database.CreateContext())
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER notification_down BEFORE INSERT ON Notification BEGIN SELECT RAISE(ABORT, 'notifications down'); END;");
        TransfersSucceed();
        _stripe.Setup(provider => provider.CreateTransferAsync(checkout.Id, aurora.Id, "acct_aurora", "pi_1", It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StripeAdoptionMismatchException("Stripe transfer tr_x is 1, the store's share is 9479."));
        Delivers("paid", Paid(checkout));

        await Assert.ThrowsAsync<StripeAdoptionMismatchException>(() => Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None));
    }

    [Fact]
    public async Task ASecondSettleOfTheSameCheckout_WhileOneRuns_IsSkipped()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        TransfersSucceed();
        var second = Service();
        var fees = 0;
        int? skippedTried = null;
        _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (++fees == 1)
                    skippedTried = await second.RetryStuckSettlementsAsync(TimeSpan.Zero, CancellationToken.None);
                return 1000L;
            });
        Delivers("paid", Paid(checkout));

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        var saved = await context.StorefrontCheckout.SingleAsync();
        Assert.Equal((1, 2, (int)StorefrontCheckoutStatus.Paid, 1, (DateTime?)null),
            (skippedTried, fees, saved.Status, saved.SettleAttempts, saved.SettlingUntil));
        Assert.Equal(2, await context.StorefrontPaymentTransfers.CountAsync());
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ARunThatLostItsClaim_StopsWithoutMovingMoney_ErrorOrAnAttempt(bool stealBeforeTransfer, int transfers)
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        TransfersSucceed();
        var thief = DateTime.UtcNow.AddHours(1);
        async Task StealAsync()
        {
            using var other = _database.CreateContext();
            await other.StorefrontCheckout.ExecuteUpdateAsync(set => set.SetProperty(c => c.SettlingUntil, thief));
        }
        if (stealBeforeTransfer)
            _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>()))
                .Returns(async () => { await StealAsync(); return 1000L; });
        else
            _stripe.Setup(provider => provider.CreateTransferAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), "pi_1",
                    It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Returns(async () => { await StealAsync(); return "tr_1"; });
        Delivers("paid", Paid(checkout));

        await Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None);

        using var context = _database.CreateContext();
        var saved = await context.StorefrontCheckout.SingleAsync();
        Assert.Equal(((int)StorefrontCheckoutStatus.Settling, 0), (saved.Status, saved.SettleAttempts));
        Assert.Equal(thief, saved.SettlingUntil!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(transfers, await context.StorefrontPaymentTransfers.CountAsync());
        Assert.Single(await context.Order.ToListAsync());
    }

    [Fact]
    public async Task AClaimLeftByARunThatDied_LapsesAndTheNextRunSettles()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        using (var context = _database.CreateContext())
            await context.StorefrontCheckout.ExecuteUpdateAsync(set => set
                .SetProperty(c => c.Status, (int)StorefrontCheckoutStatus.Settling)
                .SetProperty(c => c.UpdatedAt, new DateTime(2026, 9, 30, 11, 0, 0))
                .SetProperty(c => c.SettlingUntil, DateTime.UtcNow.AddMinutes(-1)));
        TransfersSucceed();

        Assert.Equal(1, await Service().RetryStuckSettlementsAsync(TimeSpan.Zero, CancellationToken.None));

        using var check = _database.CreateContext();
        Assert.Equal((int)StorefrontCheckoutStatus.Paid, (await check.StorefrontCheckout.SingleAsync()).Status);
    }

    [Fact]
    public async Task ASettleWhileAnotherRunHoldsTheClaim_ChangesNothing()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        using (var context = _database.CreateContext())
            await context.StorefrontCheckout.ExecuteUpdateAsync(set => set
                .SetProperty(c => c.Status, (int)StorefrontCheckoutStatus.Settling)
                .SetProperty(c => c.UpdatedAt, new DateTime(2026, 9, 30, 11, 0, 0))
                .SetProperty(c => c.SettlingUntil, DateTime.UtcNow.AddMinutes(1)));

        var read = await Service().GetAsync(checkout.Id);

        Assert.Equal(StorefrontCheckoutStatus.Settling, read!.Status);
        using var check = _database.CreateContext();
        Assert.Equal(0, (await check.StorefrontCheckout.SingleAsync()).SettleAttempts);
        Assert.Empty(await check.Order.ToListAsync());
    }

    [Fact]
    public async Task ASettlementThatKeepsThrowing_CountsEachAttempt_StopsBeingSweptAtTheLimit_AndAlertsThePlatformOnce()
    {
        var (_, _, checkout) = await StripeCheckoutAsync();
        await _database.SeedAsync(new User
        {
            Id = Guid.NewGuid(), FirstName = "Limen", LastName = "Storefront", UserName = "limen", Password = "x", Email = "s@limen.local",
            ProfilePicture = "", PhoneNumber = "", IsServiceAccount = true, EnterpriseId = StorefrontTestContext.PlatformEnterpriseId, IsActive = true
        });
        _stripe.Setup(provider => provider.GetChargeFeeAsync("pi_1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Stripe has not reported the charge's balance transaction yet."));
        Delivers("paid", Paid(checkout));
        async Task<int> AttemptsAsync()
        {
            using var context = _database.CreateContext();
            return (await context.StorefrontCheckout.SingleAsync()).SettleAttempts;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().HandleStripeWebhookAsync("paid", "sig", CancellationToken.None));
        Assert.Equal(1, await AttemptsAsync());
        Assert.Equal(1, await Service().RetryStuckSettlementsAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.Equal(2, await AttemptsAsync());
        Assert.Equal(1, await Service().RetryStuckSettlementsAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.Equal(StorefrontCheckoutService.MaxSettleAttempts, await AttemptsAsync());
        Assert.Equal(0, await Service().RetryStuckSettlementsAsync(TimeSpan.Zero, CancellationToken.None));

        using var check = _database.CreateContext();
        Assert.Equal((int)StorefrontCheckoutStatus.Settling, (await check.StorefrontCheckout.SingleAsync()).Status);
        var alert = await check.Notification.SingleAsync();
        Assert.Equal(EnumNotificationSeverity.Critical, alert.Severity);
        Assert.Contains("Cerâmica Aurora", alert.Body);
    }
}
