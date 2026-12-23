using System.Text;
using System.Text.Json;
using EvangelionERPV2.OrderModule.Application.Interface;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Interface;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace EvangelionERPV2.StorefrontModule.Application.Services
{
    public sealed class StorefrontCheckoutService : IStorefrontCheckoutService
    {
        public static readonly TimeSpan PixLifetime = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan WithdrawalWindow = TimeSpan.FromDays(7);

        /// <summary>After this many tries a store whose order still fails is handed to a person.</summary>
        public const int MaxSettleAttempts = 3;

        /// <summary>
        /// Reads poll every few seconds; a store that failed is retried 1, then 2 minutes later, so a
        /// passing database hiccup has time to clear before the attempts run out.
        /// </summary>
        public static TimeSpan SettleRetryDelay(int attempts) => TimeSpan.FromMinutes(attempts);

        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly IOrderService<Order> _orderService;
        private readonly TimeProvider _clock;
        private readonly Guid? _platformEnterpriseId;
        private readonly StorefrontInstallments _installments;
        private readonly IStripeCheckoutProvider? _stripeCheckout;
        private readonly bool _stripeCheckoutEnabled;
        private readonly bool _stripeTestWithoutConnectTransfers;
        private readonly string? _stripeSiteUrl;

        public StorefrontCheckoutService(AppDbContext context, IOrderService<Order> orderService, IConfiguration configuration, TimeProvider? clock = null, IStripeCheckoutProvider? stripeCheckout = null)
        {
            _context = context;
            _configuration = configuration;
            _orderService = orderService;
            _clock = clock ?? TimeProvider.System;
            _platformEnterpriseId = Guid.TryParse(configuration["Storefront:PlatformEnterpriseId"], out var platform) ? platform : null;
            SimulationEnabled = bool.TryParse(configuration["Storefront:SimulatePayments"], out var simulate) && simulate;
            _stripeCheckoutEnabled = bool.TryParse(configuration["Storefront:Checkout:StripeTest:Enabled"], out var stripeEnabled) && stripeEnabled;
            _stripeTestWithoutConnectTransfers = bool.TryParse(configuration["Storefront:Checkout:StripeTest:SkipConnectTransfers"], out var skipTransfers) && skipTransfers;
            if (_stripeTestWithoutConnectTransfers &&
                !string.Equals(configuration["ASPNETCORE_ENVIRONMENT"], "Development", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Skipping Stripe Connect transfers is only allowed in Development.");
            _stripeSiteUrl = configuration["Storefront:Checkout:StripeTest:SiteUrl"];
            _stripeCheckout = stripeCheckout;
            _installments = new StorefrontInstallments(configuration);
        }

        public bool SimulationEnabled { get; }

        public bool PaymentsAvailable => SimulationEnabled || (_stripeCheckoutEnabled && _stripeCheckout is not null);

        private DateTime Now => _clock.GetUtcNow().UtcDateTime;

        #region Quote and checkout

        public async Task<StorefrontQuoteDTO> QuoteAsync(IReadOnlyList<StorefrontCartLineDTO> lines)
        {
            var aggregatedLines = lines
                .GroupBy(line => line.ProductId)
                .Select(group => new StorefrontCartLineDTO(group.Key, group.Sum(line => line.Quantity)))
                .ToList();
            var ids = aggregatedLines.Select(line => line.ProductId).ToList();
            var products = await StorefrontService.Published(_context)
                .Include(p => p.Enterprise)
                .Where(p => ids.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id);

            var groupIds = products.Values.Where(p => p.VariantGroupId != null).Select(p => p.VariantGroupId!.Value).Distinct().ToList();
            var familiesWithPicture = groupIds.Count == 0
                ? []
                : (await _context.ProductVariantGroup.AsNoTracking()
                    .Where(g => groupIds.Contains(g.Id) && g.PictureAdress != null && g.PictureAdress != "")
                    .Select(g => new { g.Id, g.EnterpriseId })
                    .ToListAsync())
                .Select(g => (g.Id, g.EnterpriseId))
                .ToHashSet();

            var priced = new List<(StorefrontQuoteLineDTO Line, Enterprise? Store)>();
            foreach (var input in aggregatedLines)
            {
                if (!products.TryGetValue(input.ProductId, out var product))
                {
                    priced.Add((new StorefrontQuoteLineDTO(input.ProductId, "", 0, 0, 0, "gone"), null));
                    continue;
                }

                var maxPerOrder = StorefrontService.IsAvailable(product.IsService, product.StorageQuantity)
                    ? StorefrontService.MaxPerOrder(product.IsService, product.StorageQuantity)
                    : 0;
                var (quantity, issue) = maxPerOrder < 1
                    ? (0, "out-of-stock")
                    : input.Quantity > maxPerOrder
                        ? (maxPerOrder, "quantity-reduced")
                        : (input.Quantity, (string?)null);

                var name = string.IsNullOrWhiteSpace(product.VariantLabel) ? product.Name : $"{product.Name} — {product.VariantLabel}";
                var familyPictureId = product.VariantGroupId is { } groupId && familiesWithPicture.Contains((groupId, product.EnterpriseId!.Value))
                    ? groupId
                    : (Guid?)null;
                priced.Add((new StorefrontQuoteLineDTO(product.Id, name, product.DefaultValue, quantity,
                    Math.Round(product.DefaultValue * quantity, 2), issue,
                    !string.IsNullOrEmpty(product.PictureAdress), familyPictureId), product.Enterprise));
            }

            var stores = priced
                .Where(p => p.Store != null)
                .GroupBy(p => p.Store!.Id)
                .Select(group =>
                {
                    var store = group.First().Store!;
                    var subtotal = group.Sum(p => p.Line.LineTotal);
                    return new StorefrontQuoteStoreDTO(
                        store.StorefrontSlug!,
                        store.Name,
                        group.Select(p => p.Line).ToList(),
                        subtotal,
                        subtotal > 0 ? store.StorefrontShippingFee : 0,
                        store.StorefrontHandlingDays + store.StorefrontDeliveryDaysMin,
                        store.StorefrontHandlingDays + store.StorefrontDeliveryDaysMax,
                        store.Id);
                })
                .ToList();

            var gone = priced.Where(p => p.Store == null).Select(p => p.Line).ToList();
            if (gone.Count > 0)
                stores.Add(new StorefrontQuoteStoreDTO("", "", gone, 0, 0, 0, 0));

            var total = stores.Sum(s => s.Subtotal + s.Shipping);
            return new StorefrontQuoteDTO(stores, stores.Sum(s => s.Subtotal), stores.Sum(s => s.Shipping), total, _installments.Plans(total));
        }

        private async Task EnsureStoreConnectAccountsAsync(StorefrontQuoteDTO quote)
        {
            // Local Stripe test checkouts can exercise embedded card payment and order creation without
            // seller onboarding. The test-mode Stripe key is enforced by StripeCheckoutProvider; these
            // checkouts are marked simulated so settlement never attempts a real seller transfer.
            if (_stripeTestWithoutConnectTransfers) return;

            var ids = quote.Stores.Where(store => store.Subtotal + store.Shipping > 0)
                .Select(store => store.EnterpriseId).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
            if (ids.Count == 0) throw new InvalidOperationException("No payable stores were found for this checkout.");
            var connected = await _context.Enterprise.AsNoTracking()
                .Where(enterprise => ids.Contains(enterprise.Id))
                .Select(enterprise => new { enterprise.Id, enterprise.StripeConnectedAccountId })
                .ToListAsync();
            if (connected.Count != ids.Count || connected.Any(store => string.IsNullOrWhiteSpace(store.StripeConnectedAccountId)))
                throw new InvalidOperationException("Every store in this checkout must have a connected Stripe account.");
            await _stripeCheckout!.ValidateConnectedAccountsAsync(connected.Select(store => store.StripeConnectedAccountId!).ToList(), CancellationToken.None);
        }

        /// <summary>
        /// Re-prices in the ERP; a quote with an issue, or one that moved from what the shopper saw, is
        /// handed back instead of charged (spec D7, §11.13).
        /// </summary>
        public async Task<StorefrontCheckoutResultDTO> CreateAsync(StorefrontCheckoutRequestDTO request)
        {
            if (!PaymentsAvailable)
                throw new InvalidOperationException("No payment provider is connected yet.");

            await ExpireAbandonedAsync();

            var quote = await QuoteAsync(request.Lines);
            var hasIssues = quote.Stores.SelectMany(s => s.Lines).Any(l => l.Issue != null);
            if (hasIssues || quote.Total <= 0 || Math.Round(quote.Total, 2) != Math.Round(request.ExpectedTotal, 2))
                return new StorefrontCheckoutResultDTO(null, quote);

            // Pix is always à vista (I1); a card plan the quote no longer offers is a changed offer, not an error.
            var plan = request.PaymentMethod == StorefrontPaymentMethod.Card
                ? quote.Installments?.FirstOrDefault(p => p.Count == request.Installments)
                : null;
            if (request.PaymentMethod == StorefrontPaymentMethod.Card ? plan == null : request.Installments != 1)
                return new StorefrontCheckoutResultDTO(null, quote);

            if (_stripeCheckoutEnabled)
            {
                if (_stripeCheckout is null || !Uri.TryCreate(_stripeSiteUrl, UriKind.Absolute, out var siteUri) ||
                    (siteUri.Scheme != Uri.UriSchemeHttps && !(siteUri.Scheme == Uri.UriSchemeHttp && siteUri.IsLoopback &&
                        string.Equals(_configuration["ASPNETCORE_ENVIRONMENT"], "Development", StringComparison.OrdinalIgnoreCase))) )
                    throw new InvalidOperationException("Stripe Checkout return URL must use HTTPS (or local HTTP during development).");
                await EnsureStoreConnectAccountsAsync(quote);
            }

            var now = Now;
            var checkout = new StorefrontCheckout
            {
                Id = Guid.NewGuid(),
                ShopperId = request.ShopperId,
                Email = request.Customer.Email.Trim().ToLowerInvariant(),
                Status = (int)StorefrontCheckoutStatus.AwaitingPayment,
                PaymentMethod = (int)request.PaymentMethod,
                TotalValue = quote.Total,
                Installments = plan?.Count ?? 1,
                InstallmentValue = plan?.Value,
                InterestMonthly = plan?.MonthlyRate,
                CetAnnual = plan?.CetAnnual,
                TotalWithInterest = plan?.Total,
                QuoteJson = JsonSerializer.Serialize(quote),
                CustomerJson = JsonSerializer.Serialize(request.Customer),
                AddressJson = JsonSerializer.Serialize(request.Address),
                Simulated = !_stripeCheckoutEnabled || _stripeTestWithoutConnectTransfers,
                CreatedAt = now,
                IsActive = true
            };

            if (request.PaymentMethod == StorefrontPaymentMethod.Pix)
                (checkout.PixCode, checkout.PixExpiresAt) = NewPix(checkout.Id, quote.Total, now);

            _context.StorefrontCheckout.Add(checkout);
            await _context.SaveChangesAsync();

            if (_stripeCheckoutEnabled)
            {
                var session = await OpenStripeSessionAsync(checkout, quote);
                return new StorefrontCheckoutResultDTO(WithSession(checkout, session), null);
            }

            return new StorefrontCheckoutResultDTO(ToDto(checkout), null);
        }

        private async Task<StripeCheckoutSessionSnapshot> OpenStripeSessionAsync(StorefrontCheckout checkout, StorefrontQuoteDTO quote)
        {
            var stripeCustomerId = checkout.ShopperId is { } shopperId
                ? await _context.StorefrontPaymentProfile.AsNoTracking()
                    .Where(profile => profile.ShopperId == shopperId && !profile.IsDeleting)
                    .Select(profile => profile.StripeCustomerId).SingleOrDefaultAsync()
                : null;
            var deletingProfile = checkout.ShopperId is { } deletingShopperId && await _context.StorefrontPaymentProfile
                .AnyAsync(profile => profile.ShopperId == deletingShopperId && profile.IsDeleting);
            if (deletingProfile) throw new InvalidOperationException("Saved payment account cleanup is in progress.");
            var session = await _stripeCheckout!.CreateSessionAsync(checkout, quote, _stripeSiteUrl!, stripeCustomerId, CancellationToken.None);
            checkout.StripeCheckoutSessionId = session.Id;
            checkout.StripePaymentIntentId = session.PaymentIntentId;
            checkout.StripePaymentStatus = session.PaymentStatus;
            await _context.SaveChangesAsync();
            return session;
        }

        private StorefrontCheckoutDTO WithSession(StorefrontCheckout checkout, StripeCheckoutSessionSnapshot session) => ToDto(checkout) with
        {
            PaymentUrl = session.Url,
            PaymentClientSecret = session.ClientSecret,
            PaymentPublishableKey = _configuration["Storefront:SavedCards:StripeTest:PublishableKey"]
        };

        public async Task<StorefrontCheckoutDTO?> ResumePaymentAsync(Guid id)
        {
            var checkout = await _context.StorefrontCheckout.FirstOrDefaultAsync(c => c.Id == id);
            if (checkout == null)
                return null;
            var expiredUnpaid = checkout.Status == (int)StorefrontCheckoutStatus.Expired && checkout.StripePaymentStatus != "paid";
            if (_stripeCheckout is null || checkout.StripeCheckoutSessionId is not { } sessionId ||
                (checkout.Status != (int)StorefrontCheckoutStatus.AwaitingPayment && !expiredUnpaid))
                return ToDto(checkout);

            var session = await _stripeCheckout.GetSessionAsync(sessionId, CancellationToken.None);
            if (session.Status == "expired" && !_stripeCheckoutEnabled && checkout.Status != (int)StorefrontCheckoutStatus.Expired)
            {
                checkout.Status = (int)StorefrontCheckoutStatus.Expired;
                checkout.UpdatedAt = Now;
                await _context.SaveChangesAsync();
            }
            if (session.Status == "expired" && _stripeCheckoutEnabled)
            {
                if (await RevalidateQuoteAsync(checkout, Read<StorefrontQuoteDTO>(checkout.QuoteJson)) is not { } quote)
                {
                    if (checkout.Status != (int)StorefrontCheckoutStatus.Expired)
                    {
                        checkout.Status = (int)StorefrontCheckoutStatus.Expired;
                        checkout.UpdatedAt = Now;
                        await _context.SaveChangesAsync();
                    }
                    return ToDto(checkout);
                }
                checkout.QuoteJson = JsonSerializer.Serialize(quote);
                checkout.Status = (int)StorefrontCheckoutStatus.AwaitingPayment;
                if (checkout.PixCode != null)
                    (checkout.PixCode, checkout.PixExpiresAt) = NewPix(checkout.Id, quote.Total, Now);
                checkout.UpdatedAt = Now;
                session = await OpenStripeSessionAsync(checkout, quote);
            }
            return session.Status == "open" && checkout.Status == (int)StorefrontCheckoutStatus.AwaitingPayment
                ? WithSession(checkout, session)
                : ToDto(checkout);
        }

        /// <summary>
        /// The checkout's cart priced again as <see cref="CreateAsync"/> would: null when a line has an issue, a price,
        /// shipping or the card plan moved, or a store can no longer take Stripe payments.
        /// </summary>
        private async Task<StorefrontQuoteDTO?> RevalidateQuoteAsync(StorefrontCheckout checkout, StorefrontQuoteDTO stored)
        {
            var quote = await QuoteAsync(stored.Stores.SelectMany(store => store.Lines)
                .Select(line => new StorefrontCartLineDTO(line.ProductId, line.Quantity)).ToList());
            static IEnumerable<string> Shape(StorefrontQuoteDTO q) => q.Stores.SelectMany(store =>
                store.Lines.Select(line => $"{store.Slug}|{store.Shipping}|{line.ProductId}|{line.Quantity}|{line.UnitPrice}"));
            if (quote.Stores.SelectMany(store => store.Lines).Any(line => line.Issue != null) ||
                Math.Round(quote.Total, 2) != Math.Round(checkout.TotalValue, 2) || !Shape(quote).SequenceEqual(Shape(stored)))
                return null;
            if (checkout.PaymentMethod == (int)StorefrontPaymentMethod.Card &&
                quote.Installments?.FirstOrDefault(plan => plan.Count == checkout.Installments)?.Total != (checkout.TotalWithInterest ?? checkout.TotalValue))
                return null;
            try
            {
                await EnsureStoreConnectAccountsAsync(quote);
            }
            catch (InvalidOperationException exception)
            {
                Log.Logger.Information(exception, "Limen checkout [{CheckoutId}] cannot be resumed: a store cannot take Stripe payments", checkout.Id);
                return null;
            }
            return quote;
        }

        public async Task<StorefrontCheckoutDTO?> GetAsync(Guid id)
        {
            var checkout = await _context.StorefrontCheckout.FirstOrDefaultAsync(c => c.Id == id);
            if (checkout == null)
                return null;

            if (checkout.Status == (int)StorefrontCheckoutStatus.Settling && checkout.SettleAttempts < MaxSettleAttempts &&
                Now >= (checkout.UpdatedAt ?? checkout.CreatedAt) + SettleRetryDelay(checkout.SettleAttempts))
                return ToDto(await SettleAsync(id, refundLastStore: false));

            return ToDto(await ExpireAsync(checkout));
        }

        public async Task<int> RetryStuckSettlementsAsync(TimeSpan olderThan, CancellationToken cancellationToken)
        {
            var cutoff = Now - olderThan;
            var stuck = await _context.StorefrontCheckout.AsNoTracking()
                .Where(c => c.Status == (int)StorefrontCheckoutStatus.Settling && c.SettleAttempts < MaxSettleAttempts &&
                    (c.UpdatedAt ?? c.CreatedAt) <= cutoff)
                .OrderBy(c => c.UpdatedAt ?? c.CreatedAt)
                .Select(c => c.Id)
                .Take(50)
                .ToListAsync(cancellationToken);
            foreach (var id in stuck)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await SettleAsync(id, refundLastStore: false, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    Log.Logger.Error(exception, "Limen checkout [{CheckoutId}] is still Settling after the sweep retried it", id);
                    _context.ChangeTracker.Clear();
                }
            }
            return stuck.Count;
        }

        public async Task<StorefrontCheckoutDTO?> RenewPixAsync(Guid id)
        {
            var checkout = await _context.StorefrontCheckout.FirstOrDefaultAsync(c => c.Id == id);
            if (checkout == null || !checkout.Simulated || !string.IsNullOrWhiteSpace(checkout.StripeCheckoutSessionId) ||
                checkout.PaymentMethod != (int)StorefrontPaymentMethod.Pix ||
                checkout.Status is (int)StorefrontCheckoutStatus.Paid or (int)StorefrontCheckoutStatus.Settling)
                return null;

            (checkout.PixCode, checkout.PixExpiresAt) = NewPix(checkout.Id, checkout.TotalValue, Now);
            checkout.Status = (int)StorefrontCheckoutStatus.AwaitingPayment;
            checkout.UpdatedAt = Now;
            await _context.SaveChangesAsync();
            return ToDto(checkout);
        }

        public async Task<StorefrontCheckoutDTO?> SimulateAsync(Guid id, StorefrontSimulatedOutcome outcome)
        {
            if (!SimulationEnabled)
                return null;

            var checkout = await _context.StorefrontCheckout.FirstOrDefaultAsync(c => c.Id == id);
            if (checkout == null || !checkout.Simulated || !string.IsNullOrWhiteSpace(checkout.StripeCheckoutSessionId))
                return null;

            checkout = await ExpireAsync(checkout);
            if (checkout.Status == (int)StorefrontCheckoutStatus.Paid)
                return ToDto(checkout);

            // The money is taken: whatever the simulator is asked, only the orders are left to create.
            if (checkout.Status == (int)StorefrontCheckoutStatus.Settling)
                return ToDto(await SettleAsync(id, refundLastStore: false));

            switch (outcome)
            {
                case StorefrontSimulatedOutcome.Approve:
                case StorefrontSimulatedOutcome.PixPaid:
                    return ToDto(await SettleAsync(id, refundLastStore: false));
                case StorefrontSimulatedOutcome.OutOfStock:
                    return ToDto(await SettleAsync(id, refundLastStore: true));
                case StorefrontSimulatedOutcome.Decline:
                    checkout.Status = (int)StorefrontCheckoutStatus.Declined;
                    checkout.DeclineCode = "card_declined";
                    break;
                case StorefrontSimulatedOutcome.InsufficientFunds:
                    checkout.Status = (int)StorefrontCheckoutStatus.Declined;
                    checkout.DeclineCode = "insufficient_funds";
                    break;
                case StorefrontSimulatedOutcome.PixExpire:
                    checkout.Status = (int)StorefrontCheckoutStatus.Expired;
                    if (checkout.PixCode != null)
                        checkout.PixExpiresAt = Now;
                    break;
            }

            checkout.UpdatedAt = Now;
            await _context.SaveChangesAsync();
            return ToDto(checkout);
        }

        /// <summary>
        /// One order per store, each through <c>OrderService.CreateAsync</c> (its own transaction, stock
        /// movements and balance), and the checkout's outcomes written after each — the PDV's
        /// write-ahead shape, so a retry resumes rather than sells twice. A store whose stock no longer
        /// covers its lines gets its share refunded instead (spec §7.2). A store whose order fails for any
        /// other reason gets no outcome: the checkout stays Settling and the next read or settle retries it
        /// (review spec L1).
        /// </summary>
        /// <summary>How long one settle run holds its checkout; a run that dies is taken over after this.</summary>
        public const int SettleClaimSeconds = 120;

        /// <summary>
        /// Settles only while holding the checkout's claim, so the webhook, a shopper's read and the sweep never settle
        /// one checkout at once. Another run holding it means this one returns the checkout as it stands.
        /// </summary>
        private async Task<StorefrontCheckout> SettleAsync(Guid id, bool refundLastStore, CancellationToken cancellationToken = default)
        {
            var claimed = await _context.StorefrontCheckout
                .Where(c => c.Id == id && (c.SettlingUntil == null || c.SettlingUntil < DateTime.UtcNow))
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.SettlingUntil, c => DateTime.UtcNow.AddSeconds(SettleClaimSeconds)),
                    CancellationToken.None);
            if (claimed == 0)
            {
                Log.Logger.Information("Limen checkout [{CheckoutId}] is being settled by another run; skipped", id);
                return await _context.StorefrontCheckout.AsNoTracking().FirstAsync(c => c.Id == id, CancellationToken.None);
            }

            var held = await HeldUntilAsync(id);
            async Task<bool> RenewClaimAsync()
            {
                if (await _context.StorefrontCheckout.Where(c => c.Id == id && c.SettlingUntil == held)
                        .ExecuteUpdateAsync(set => set.SetProperty(c => c.SettlingUntil, c => DateTime.UtcNow.AddSeconds(SettleClaimSeconds)),
                            CancellationToken.None) == 0)
                    return false;
                held = await HeldUntilAsync(id);
                return true;
            }

            try
            {
                return await SettleClaimedAsync(id, refundLastStore, RenewClaimAsync, cancellationToken);
            }
            finally
            {
                try
                {
                    await _context.StorefrontCheckout.Where(c => c.Id == id && c.SettlingUntil == held)
                        .ExecuteUpdateAsync(set => set.SetProperty(c => c.SettlingUntil, (DateTime?)null), CancellationToken.None);
                }
                catch (Exception release)
                {
                    Log.Logger.Error(release, "Limen checkout [{CheckoutId}] could not release its settle claim; it lapses on its own", id);
                }
            }
        }

        private Task<DateTime?> HeldUntilAsync(Guid id) =>
            _context.StorefrontCheckout.AsNoTracking().Where(c => c.Id == id).Select(c => c.SettlingUntil).FirstAsync(CancellationToken.None);

        private async Task<StorefrontCheckout> SettleClaimedAsync(Guid id, bool refundLastStore, Func<Task<bool>> renewClaim,
            CancellationToken cancellationToken)
        {
            try
            {
                return await SettleOnceAsync(id, refundLastStore, renewClaim, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _context.ChangeTracker.Clear();
                throw;
            }
            catch (Exception original)
            {
                Log.Logger.Error(original, "Limen checkout [{CheckoutId}] settle attempt failed", id);
                try
                {
                    _context.ChangeTracker.Clear();
                    if (await CountSettleAttemptAsync(id))
                    {
                        var failed = await _context.StorefrontCheckout.AsNoTracking().FirstAsync(c => c.Id == id, CancellationToken.None);
                        var outcomes = Read<List<StorefrontOutcomeDTO>>(failed.OutcomesJson);
                        var pending = Read<StorefrontQuoteDTO>(failed.QuoteJson).Stores
                            .Where(store => store.Slug != "" && store.Subtotal > 0 && outcomes.All(o => o.Slug != store.Slug))
                            .Select(store => store.Name).ToList();
                        await NotifyPlatformAsync(failed, pending);
                    }
                }
                catch (Exception bookkeeping)
                {
                    Log.Logger.Error(bookkeeping, "Limen checkout [{CheckoutId}] could not record its failed settle attempt", id);
                }
                throw;
            }
        }

        /// <summary>True only for the one caller whose increment reached <see cref="MaxSettleAttempts"/>.</summary>
        private async Task<bool> CountSettleAttemptAsync(Guid id)
        {
            while (true)
            {
                var attempts = await _context.StorefrontCheckout.AsNoTracking().Where(c => c.Id == id)
                    .Select(c => c.SettleAttempts).FirstAsync(CancellationToken.None);
                var now = Now;
                var counted = await _context.InTransactionAsync<int>(async (commit, token) => await commit(
                    await _context.StorefrontCheckout.Where(c => c.Id == id && c.SettleAttempts == attempts)
                        .ExecuteUpdateAsync(set => set
                            .SetProperty(c => c.SettleAttempts, attempts + 1)
                            .SetProperty(c => c.UpdatedAt, now), token)), CancellationToken.None);
                if (counted == 1)
                    return attempts + 1 == MaxSettleAttempts;
            }
        }

        private async Task<StorefrontCheckout> SettleOnceAsync(Guid id, bool refundLastStore, Func<Task<bool>> renewClaim,
            CancellationToken cancellationToken)
        {
            var checkout = await _context.StorefrontCheckout.AsNoTracking().FirstAsync(c => c.Id == id, cancellationToken);
            var quote = Read<StorefrontQuoteDTO>(checkout.QuoteJson);
            var outcomes = Read<List<StorefrontOutcomeDTO>>(checkout.OutcomesJson);
            var stores = quote.Stores.Where(s => s.Slug != "" && s.Subtotal > 0).ToList();

            for (var index = 0; index < stores.Count; index++)
            {
                if (outcomes.Any(o => o.Slug == stores[index].Slug))
                    continue;
                cancellationToken.ThrowIfCancellationRequested();
                if (!await renewClaim())
                    return await ClaimLostAsync(id, stores[index].Name);

                if (await SettleStoreAsync(checkout, stores[index], forceRefund: refundLastStore && index == stores.Count - 1) is not { } outcome)
                    continue;

                if (!checkout.Simulated)
                {
                    try
                    {
                        if (!await EnsureStorePaymentAsync(checkout, stores, index, outcome, renewClaim))
                            return await ClaimLostAsync(id, stores[index].Name);
                    }
                    catch (StripeAdoptionMismatchException mismatch)
                    {
                        await AlertMismatchOnceAsync(checkout.Id, stores[index].Name, mismatch);
                        throw;
                    }
                }

                outcomes.Add(outcome);
                await SaveCheckoutAsync(id, row => row.OutcomesJson = JsonSerializer.Serialize(outcomes));
            }

            var pending = stores.Where(store => outcomes.All(o => o.Slug != store.Slug)).Select(store => store.Name).ToList();
            var settled = await SaveCheckoutAsync(id, row =>
            {
                row.Status = pending.Count == 0 ? (int)StorefrontCheckoutStatus.Paid : (int)StorefrontCheckoutStatus.Settling;
                row.DeclineCode = null;
                row.PaidAt ??= Now;
            });

            if (await CountSettleAttemptAsync(id) && pending.Count > 0)
                await NotifyPlatformAsync(settled, pending);

            return settled;
        }

        /// <summary>
        /// Splits <paramref name="totalMinor"/> by <paramref name="weights"/> in cents: each part is floored and the last
        /// takes the remainder (the heaviest, when the last weighs nothing), so the parts always add up to the total.
        /// </summary>
        public static long[] AllocateMinor(long totalMinor, IReadOnlyList<long> weights)
        {
            var weightSum = weights.Sum();
            if (totalMinor < 0 || weights.Count == 0 || weights.Any(weight => weight < 0) || weightSum <= 0)
                throw new ArgumentException("An allocation needs a non-negative total and positive weights.");
            var remainderAt = weights[^1] > 0 ? weights.Count - 1 : weights.ToList().IndexOf(weights.Max());
            var parts = new long[weights.Count];
            for (var index = 0; index < parts.Length; index++)
                if (index != remainderAt)
                    parts[index] = (long)((Int128)totalMinor * weights[index] / weightSum);
            parts[remainderAt] = totalMinor - parts.Sum();
            if (parts.Sum() != totalMinor || parts[remainderAt] < 0)
                throw new InvalidOperationException("Store allocation did not add up to the charge.");
            return parts;
        }

        /// <summary>
        /// Each store gets its (Subtotal + Shipping) share of what the shopper paid, installment interest included,
        /// and bears the same share of the Stripe fee on transfer. A refund returns the whole share.
        /// </summary>
        private async Task<StorefrontCheckout> ClaimLostAsync(Guid id, string store)
        {
            Log.Logger.Warning("Limen checkout [{CheckoutId}] lost its settle claim to another run; stopping at {Store}", id, store);
            return await _context.StorefrontCheckout.AsNoTracking().FirstAsync(c => c.Id == id, CancellationToken.None);
        }

        /// <returns>False, with no money moved, when this run no longer holds the checkout's settle claim.</returns>
        private async Task<bool> EnsureStorePaymentAsync(StorefrontCheckout checkout, IReadOnlyList<StorefrontQuoteStoreDTO> stores, int index,
            StorefrontOutcomeDTO outcome, Func<Task<bool>> renewClaim)
        {
            if (_stripeCheckout is null || string.IsNullOrWhiteSpace(checkout.StripePaymentIntentId) || stores[index].EnterpriseId is not { } enterpriseId)
                throw new InvalidOperationException("Verified Stripe payment or store identity is missing.");
            var weights = stores.Select(store => StripeCheckoutProvider.ToMinor(store.Subtotal + store.Shipping)).ToList();
            var share = AllocateMinor(StripeCheckoutProvider.ToMinor(checkout.TotalWithInterest ?? checkout.TotalValue), weights)[index];
            if (outcome.Outcome == StorefrontOutcomeKind.RefundedOutOfStock)
            {
                if (await _context.StorefrontPaymentRefunds.AnyAsync(row => row.CheckoutId == checkout.Id && row.EnterpriseId == enterpriseId)) return true;
                if (!await renewClaim()) return false;
                var refund = await _stripeCheckout.CreateRefundAsync(checkout.Id, enterpriseId, checkout.StripePaymentIntentId, share, CancellationToken.None);
                await AddOnceAsync(_context.StorefrontPaymentRefunds, new StorefrontPaymentRefund
                {
                    Id = Guid.NewGuid(), CheckoutId = checkout.Id, EnterpriseId = enterpriseId,
                    StripeRefundId = refund.Id, Status = refund.Status, AmountMinor = share, CreatedAt = Now
                }, row => row.CheckoutId == checkout.Id && row.EnterpriseId == enterpriseId);
                return true;
            }

            if (await _context.StorefrontPaymentTransfers.AnyAsync(row => row.CheckoutId == checkout.Id && row.EnterpriseId == enterpriseId)) return true;
            var destination = await _context.Enterprise.AsNoTracking()
                .Where(row => row.Id == enterpriseId)
                .Select(row => row.StripeConnectedAccountId)
                .SingleOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(destination)) throw new InvalidOperationException("Store has no connected Stripe account for transfer.");
            var fee = await _stripeCheckout.GetChargeFeeAsync(checkout.StripePaymentIntentId, CancellationToken.None);
            var amountMinor = Math.Max(0, share - AllocateMinor(fee, weights)[index]);
            if (amountMinor == 0)
                Log.Logger.Warning("Limen checkout [{CheckoutId}]: the Stripe fee share covers all of enterprise [{EnterpriseId}]'s share; " +
                    "no transfer, the platform absorbs the excess fee", checkout.Id, enterpriseId);
            if (amountMinor > 0 && !await renewClaim()) return false;
            var transferId = amountMinor == 0 ? "" : await _stripeCheckout.CreateTransferAsync(checkout.Id, enterpriseId, destination,
                checkout.StripePaymentIntentId, amountMinor, CancellationToken.None);
            await AddOnceAsync(_context.StorefrontPaymentTransfers, new StorefrontPaymentTransfer
            {
                Id = Guid.NewGuid(), CheckoutId = checkout.Id, EnterpriseId = enterpriseId,
                StripeConnectedAccountId = destination, StripeTransferId = transferId,
                AmountMinor = amountMinor, CreatedAt = Now
            }, row => row.CheckoutId == checkout.Id && row.EnterpriseId == enterpriseId);
            return true;
        }

        /// <summary>False when a unique index says the row is already there — another delivery or settler won.</summary>
        private async Task<bool> AddOnceAsync<T>(DbSet<T> set, T row, System.Linq.Expressions.Expression<Func<T, bool>> existing,
            CancellationToken cancellationToken = default) where T : class
        {
            set.Add(row);
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException)
            {
                _context.Entry(row).State = EntityState.Detached;
                if (await set.AnyAsync(existing, cancellationToken)) return false;
                throw;
            }
        }

        public async Task HandleStripeWebhookAsync(string payload, string signature, CancellationToken cancellationToken)
        {
            if (_stripeCheckout is null) throw new InvalidOperationException("Stripe Checkout provider is unavailable.");
            await ProcessStripeWebhookAsync(await _stripeCheckout.VerifyWebhookAsync(payload, signature, cancellationToken), cancellationToken);
        }

        private async Task ProcessStripeWebhookAsync(StripeCheckoutWebhookSnapshot webhook, CancellationToken cancellationToken)
        {
            var settle = await _context.InTransactionAsync<Guid?>(async (commit, token) =>
            {
                var recorded = await AddOnceAsync(_context.StorefrontStripeWebhookEvents, new StorefrontStripeWebhookEvent
                {
                    Id = Guid.NewGuid(), StripeEventId = webhook.EventId,
                    StripeCheckoutSessionId = webhook.SessionId ?? webhook.Refund?.Id ?? "",
                    Type = webhook.Type.Length > 40 ? webhook.Type[..40] : webhook.Type, ProcessedAt = Now, CreatedAt = Now
                }, item => item.StripeEventId == webhook.EventId, token);
                if (!recorded) return null;

                var checkoutId = webhook.Refund is { } refund
                    ? await ApplyRefundWebhookAsync(refund, token)
                    : await ApplyCheckoutSessionWebhookAsync(webhook, token);
                await _context.SaveChangesAsync(token);
                return await commit(checkoutId);
            }, cancellationToken);

            if (settle is not { } checkoutId) return;
            try
            {
                await SettleAsync(checkoutId, refundLastStore: false, CancellationToken.None);
            }
            catch
            {
                _context.ChangeTracker.Clear();
                try
                {
                    await _context.StorefrontStripeWebhookEvents.Where(item => item.StripeEventId == webhook.EventId)
                        .ExecuteDeleteAsync(CancellationToken.None);
                }
                catch (Exception cleanup)
                {
                    Log.Logger.Error(cleanup, "Stripe event [{EventId}] stays recorded after its settlement failed; the sweep retries checkout [{CheckoutId}]",
                        webhook.EventId, checkoutId);
                }
                throw;
            }
        }

        /// <summary>The checkout to settle once the event is committed, or null.</summary>
        private async Task<Guid?> ApplyCheckoutSessionWebhookAsync(StripeCheckoutWebhookSnapshot webhook, CancellationToken cancellationToken)
        {
            if (webhook.SessionId is null || webhook.Mode != "payment" || !Guid.TryParse(webhook.CheckoutId, out var metadataCheckoutId))
            {
                Log.Logger.Information("Stripe event [{EventId}] {Type} is not a Limen checkout; recorded and ignored", webhook.EventId, webhook.Type);
                return null;
            }

            var checkout = await _context.StorefrontCheckout.SingleOrDefaultAsync(
                item => item.StripeCheckoutSessionId == webhook.SessionId, cancellationToken);
            if (checkout is null)
            {
                Log.Logger.Warning("Stripe event [{EventId}] names Checkout Session [{SessionId}] that this ERP never created; recorded and ignored",
                    webhook.EventId, webhook.SessionId);
                return null;
            }
            if (metadataCheckoutId != checkout.Id ||
                !string.Equals(webhook.Currency, "brl", StringComparison.OrdinalIgnoreCase) ||
                webhook.AmountTotal != StripeCheckoutProvider.ToMinor(checkout.TotalWithInterest ?? checkout.TotalValue))
                throw new InvalidOperationException("Stripe Checkout Session metadata, currency, or amount did not match the ERP checkout.");
            if (checkout.StripePaymentIntentId is not null && webhook.PaymentIntentId is not null && checkout.StripePaymentIntentId != webhook.PaymentIntentId)
                throw new InvalidOperationException("Stripe Checkout Session does not match the persisted payment state.");

            checkout.StripePaymentIntentId ??= webhook.PaymentIntentId;
            checkout.StripePaymentStatus = webhook.PaymentStatus;
            if (webhook.Type is "checkout.session.completed" or "checkout.session.async_payment_succeeded" && webhook.PaymentStatus == "paid")
            {
                if (string.IsNullOrWhiteSpace(checkout.StripePaymentIntentId)) throw new InvalidOperationException("Paid Stripe checkout has no PaymentIntent.");
                if (checkout.Status == (int)StorefrontCheckoutStatus.Paid) return null;
                checkout.PaidAt ??= Now;
                checkout.Status = (int)StorefrontCheckoutStatus.Settling;
                return checkout.Id;
            }
            if (checkout.Status == (int)StorefrontCheckoutStatus.AwaitingPayment && webhook.Type == "checkout.session.expired")
                checkout.Status = (int)StorefrontCheckoutStatus.Expired;
            else if (checkout.Status == (int)StorefrontCheckoutStatus.AwaitingPayment && webhook.Type == "checkout.session.async_payment_failed")
            {
                checkout.Status = (int)StorefrontCheckoutStatus.Declined;
                checkout.DeclineCode = "payment_failed";
            }
            return null;
        }

        private async Task<Guid?> ApplyRefundWebhookAsync(StripeRefundSnapshot refund, CancellationToken cancellationToken)
        {
            var row = await _context.StorefrontPaymentRefunds.SingleOrDefaultAsync(item => item.StripeRefundId == refund.Id, cancellationToken);
            if (row is null)
            {
                if (Guid.TryParse(refund.CheckoutId, out var checkoutId) &&
                    await _context.StorefrontCheckout.AnyAsync(item => item.Id == checkoutId, cancellationToken))
                    throw new InvalidOperationException("Stripe refund update arrived before the refund was recorded.");
                Log.Logger.Information("Stripe refund [{RefundId}] is not a Limen store refund; recorded and ignored", refund.Id);
                return null;
            }

            var settled = row.Status is "succeeded" or "failed" or "canceled";
            if (row.Status == refund.Status || (settled && refund.Status is "pending" or "requires_action")) return null;
            row.Status = refund.Status;
            row.UpdatedAt = Now;
            if (refund.Status is "failed" or "canceled")
            {
                Log.Logger.Error("Limen refund [{RefundId}] of checkout [{CheckoutId}] for enterprise [{EnterpriseId}] {Status}",
                    row.StripeRefundId, row.CheckoutId, row.EnterpriseId, refund.Status);
                await AlertPlatformAsync("Estorno da Limen não concluído",
                    $"O estorno {row.StripeRefundId} da compra {row.CheckoutId} (loja {row.EnterpriseId}, {row.AmountMinor / 100m:0.00}) " +
                    $"ficou como {refund.Status} na Stripe. Estorne o valor manualmente.");
            }
            return null;
        }

        /// <summary>Alerts the platform the first time a checkout hits a Stripe mismatch; later retries only log.</summary>
        private async Task AlertMismatchOnceAsync(Guid checkoutId, string store, StripeAdoptionMismatchException mismatch)
        {
            const string title = "Pagamento da Limen divergente na Stripe";
            try
            {
                var reference = checkoutId.ToString();
                if (await _context.Notification.IgnoreQueryFilters()
                        .AnyAsync(n => n.EnterpriseId == _platformEnterpriseId && n.Title == title && n.Body.Contains(reference)))
                {
                    Log.Logger.Error(mismatch, "Limen checkout [{CheckoutId}]: the Stripe mismatch for {Store} persists; the platform was already alerted",
                        checkoutId, store);
                    return;
                }
                Log.Logger.Fatal(mismatch, "Limen checkout [{CheckoutId}]: Stripe holds a payment for {Store} that does not match its share", checkoutId, store);
                await AlertPlatformAsync(title,
                    $"Na compra {checkoutId}, a Stripe já tem um repasse ou estorno de {store} diferente do valor da loja: " +
                    $"{mismatch.Message} Confira na Stripe; a compra fica em acerto até isso ser resolvido.");
            }
            catch (Exception alert)
            {
                Log.Logger.Error(alert, "Limen checkout [{CheckoutId}] could not alert the platform about the Stripe mismatch", checkoutId);
            }
        }

        /// <summary>The platform's bell: a paid checkout whose orders still could not be created.</summary>
        private async Task NotifyPlatformAsync(StorefrontCheckout checkout, IReadOnlyList<string> stores)
        {
            Log.Logger.Error("Limen checkout [{CheckoutId}] is paid but the orders of {Stores} failed {Attempts} times",
                checkout.Id, string.Join(", ", stores), MaxSettleAttempts);
            await AlertPlatformAsync("Compra paga sem pedido na Limen",
                $"A compra {checkout.Id} foi paga, mas o pedido de {string.Join(", ", stores)} falhou {MaxSettleAttempts} vezes. " +
                "Verifique o registro de erros e crie o pedido ou estorne o valor da loja.");
        }

        private Task AlertPlatformAsync(string title, string body) => PlatformAlert.RaiseAsync(_context, _platformEnterpriseId, title, body, Now);

        /// <summary>Null when the order could not be created for a reason other than stock — try again later.</summary>
        private async Task<StorefrontOutcomeDTO?> SettleStoreAsync(StorefrontCheckout checkout, StorefrontQuoteStoreDTO store, bool forceRefund)
        {
            var reference = checkout.Id.ToString();
            var enterprise = store.EnterpriseId is { } enterpriseId
                ? await _context.Enterprise.AsNoTracking().FirstOrDefaultAsync(e => e.Id == enterpriseId)
                : await _context.Enterprise.AsNoTracking().FirstOrDefaultAsync(e => e.StorefrontSlug == store.Slug);

            StorefrontOutcomeDTO Refunded() => Outcome(store, StorefrontOutcomeKind.RefundedOutOfStock, null, enterprise?.Email ?? "");
            StorefrontOutcomeDTO Ordered(Guid orderId) => Outcome(store, StorefrontOutcomeKind.Ordered, OrderNumber(orderId), enterprise!.Email);

            if (enterprise == null)
                return Refunded();

            if (await _context.StorefrontPaymentRefunds.AnyAsync(row => row.CheckoutId == checkout.Id && row.EnterpriseId == enterprise.Id &&
                    row.Status != "failed" && row.Status != "canceled"))
                return Refunded();

            var existing = await ExistingOrderIdAsync(enterprise.Id, reference);
            if (existing != null)
                return Ordered(existing.Value);

            if (forceRefund)
                return Refunded();

            var wanted = store.Lines
                .Where(line => line.Quantity > 0)
                .GroupBy(line => line.ProductId)
                .Select(group => (ProductId: group.Key, Quantity: group.Sum(line => line.Quantity), UnitPrice: group.First().UnitPrice))
                .ToList();
            var ids = wanted.Select(line => line.ProductId).ToList();
            var products = await _context.Product.AsNoTracking()
                .Where(p => ids.Contains(p.Id) && p.EnterpriseId == enterprise.Id && p.IsActive == true)
                .ToDictionaryAsync(p => p.Id);

            if (wanted.Count == 0 || !StockCovers(wanted, products))
                return Refunded();

            if (!checkout.Simulated && _stripeCheckout is not null && !string.IsNullOrWhiteSpace(checkout.StripePaymentIntentId) &&
                await _stripeCheckout.FindRefundAsync(checkout.Id, enterprise.Id, checkout.StripePaymentIntentId, CancellationToken.None) is not null)
                return Refunded();

            var customer = Read<StorefrontCustomerDTO>(checkout.CustomerJson);
            var address = Read<StorefrontAddressDTO>(checkout.AddressJson);
            var customerId = await UpsertCustomerAsync(enterprise.Id, checkout.ShopperId, customer, address);
            var paidAt = checkout.PaidAt ?? Now;

            var order = new Order
            {
                EnterpriseId = enterprise.Id,
                CustomerId = customerId,
                Status = (int)EnumOrderStatus.Paid,
                Channel = (int)EnumOrderChannel.Storefront,
                ExternalReference = reference,
                ShippingValue = store.Shipping,
                DeliveryAddress = checkout.AddressJson,
                PaymentMethod = checkout.PaymentMethod == (int)StorefrontPaymentMethod.Pix ? (int)EnumPaymentMethod.Pix : (int)EnumPaymentMethod.Credit,
                Payday = paidAt,
                PaymentScheduledDate = paidAt,
                OrderedProduct = wanted.Select(line => new OrderedProduct
                {
                    ProductId = line.ProductId,
                    Quantity = line.Quantity,
                    Value = line.UnitPrice,
                    UnitOfMeasure = products[line.ProductId].UnitOfMeasure
                }).ToList()
            };

            try
            {
                // ProductService exempts service lines individually while physical lines still
                // enforce stock, including when both kinds share one order.
                var created = await _orderService.CreateAsync(order, allowNegativeStock: false);
                return Ordered(created.Id);
            }
            catch (Exception exception)
            {
                Log.Logger.Error(exception, "Limen checkout [{CheckoutId}] could not create the order of enterprise [{EnterpriseId}]",
                    checkout.Id, enterprise.Id);
                _context.ChangeTracker.Clear();
                if (await ExistingOrderIdAsync(enterprise.Id, reference) is { } raced)
                    return Ordered(raced);

                var now = await _context.Product.AsNoTracking()
                    .Where(p => ids.Contains(p.Id) && p.EnterpriseId == enterprise.Id && p.IsActive == true)
                    .ToDictionaryAsync(p => p.Id);
                return StockCovers(wanted, now) ? null : Refunded();
            }
        }

        private static bool StockCovers(IReadOnlyCollection<(Guid ProductId, int Quantity, decimal UnitPrice)> wanted, IReadOnlyDictionary<Guid, Product> products) =>
            products.Count == wanted.Count &&
            wanted.All(line => products[line.ProductId].IsService || products[line.ProductId].StorageQuantity >= line.Quantity);

        private Task<Guid?> ExistingOrderIdAsync(Guid enterpriseId, string reference) =>
            _context.Order.AsNoTracking()
                .Where(o => o.EnterpriseId == enterpriseId && o.ExternalReference == reference)
                .Select(o => (Guid?)o.Id)
                .FirstOrDefaultAsync();

        /// <summary>
        /// The store's customer for this shopper — by shopper id, else by e-mail and CPF. A new one takes
        /// everything typed at checkout; an existing one only has its blanks filled, so corrections the
        /// store made by hand survive (review spec L2). The order carries its own delivery address.
        /// </summary>
        private async Task<Guid> UpsertCustomerAsync(Guid enterpriseId, Guid? shopperId, StorefrontCustomerDTO input, StorefrontAddressDTO address)
        {
            var shopperKey = shopperId?.ToString();
            var email = input.Email.Trim().ToLowerInvariant();

            var customer = shopperKey == null
                ? null
                : await _context.Customer.FirstOrDefaultAsync(c => c.EnterpriseId == enterpriseId && c.IsActive == true && c.ExternalShopperId == shopperKey);
            customer ??= await _context.Customer.FirstOrDefaultAsync(c =>
                c.EnterpriseId == enterpriseId && c.IsActive == true && c.Email.ToLower() == email && c.Document == input.Cpf);

            if (customer == null)
            {
                customer = new Customer { Id = Guid.NewGuid(), EnterpriseId = enterpriseId, CreatedAt = Now, IsActive = true };
                _context.Customer.Add(customer);
            }

            static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

            if (Blank(customer.Name)) customer.Name = input.FullName;
            if (Blank(customer.Email)) customer.Email = email;
            if (Blank(customer.PhoneNumber)) customer.PhoneNumber = input.Phone;
            if (Blank(customer.Document)) customer.Document = input.Cpf;
            customer.ExternalShopperId ??= shopperKey;

            if (Blank(customer.Logradouro) && Blank(customer.Cep))
            {
                customer.Logradouro = Truncate(address.Street, 60);
                customer.Numero = address.Number ?? "S/N";
                customer.Complemento = Blank(address.Complement) ? null : Truncate(address.Complement!, 60);
                customer.Bairro = Truncate(address.District, 60);
                customer.Municipio = Truncate(address.City, 60);
                customer.Uf = address.Uf;
                customer.Cep = address.Cep;
            }

            if (Blank(customer.CodigoMunicipioIbge) && address.IbgeCode is { Length: 7 } ibge && ibge.All(char.IsAsciiDigit) && customer.Cep == address.Cep)
                customer.CodigoMunicipioIbge = ibge;

            if (Blank(customer.Adress))
                customer.Adress = $"{address.Street}, {address.Number ?? "S/N"} - {address.District}, {address.City}/{address.Uf}, CEP {address.Cep}";

            customer.UpdatedAt = Now;

            await _context.SaveChangesAsync();
            return customer.Id;
        }

        private async Task<StorefrontCheckout> SaveCheckoutAsync(Guid id, Action<StorefrontCheckout> change)
        {
            var row = await _context.StorefrontCheckout.FirstAsync(c => c.Id == id);
            change(row);
            row.UpdatedAt = Now;
            await _context.SaveChangesAsync();
            return row;
        }

        /// <summary>A checkout nobody paid within a day expires; the row stays for the audit (review spec L10).</summary>
        public static readonly TimeSpan AbandonedAfter = TimeSpan.FromHours(24);

        /// <summary>Stripe sessions live at most 24 hours; past this a Stripe checkout still awaiting payment is checked at Stripe.</summary>
        public static readonly TimeSpan StripeAbandonedAfter = TimeSpan.FromHours(26);

        /// <summary>
        /// Up to 10 Stripe checkouts idle past <see cref="StripeAbandonedAfter"/>, oldest first: expired when Stripe says the session
        /// expired, settled through the webhook path when Stripe says it was paid, otherwise touched so the next pass moves on.
        /// </summary>
        public async Task<int> ReconcileAbandonedStripeCheckoutsAsync(CancellationToken cancellationToken)
        {
            if (_stripeCheckout is null) return 0;
            var cutoff = Now - StripeAbandonedAfter;
            var stale = await _context.StorefrontCheckout.AsNoTracking()
                .Where(c => c.Status == (int)StorefrontCheckoutStatus.AwaitingPayment &&
                    c.StripeCheckoutSessionId != null && (c.UpdatedAt ?? c.CreatedAt) < cutoff)
                .OrderBy(c => c.UpdatedAt ?? c.CreatedAt)
                .Select(c => new { c.Id, SessionId = c.StripeCheckoutSessionId! })
                .Take(10)
                .ToListAsync(cancellationToken);
            foreach (var checkout in stale)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = Now;
                var row = _context.StorefrontCheckout.Where(c => c.Id == checkout.Id &&
                    c.Status == (int)StorefrontCheckoutStatus.AwaitingPayment && c.StripeCheckoutSessionId == checkout.SessionId);
                try
                {
                    var session = await _stripeCheckout.GetSessionAsync(checkout.SessionId, cancellationToken);
                    if (session.Status == "expired")
                    {
                        await row.ExecuteUpdateAsync(set => set
                            .SetProperty(c => c.Status, (int)StorefrontCheckoutStatus.Expired)
                            .SetProperty(c => c.UpdatedAt, now), cancellationToken);
                        continue;
                    }
                    if (session.Status == "complete" && session.PaymentStatus == "paid")
                    {
                        Log.Logger.Error("Limen checkout [{CheckoutId}] was paid at Stripe but its webhook never arrived; settling it now", checkout.Id);
                        await ProcessStripeWebhookAsync(new StripeCheckoutWebhookSnapshot($"reconcile:{session.Id}", "checkout.session.completed",
                            session.Id, session.PaymentIntentId, session.PaymentStatus, session.AmountTotal, session.Currency, session.CheckoutId,
                            session.Mode), cancellationToken);
                        continue;
                    }
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    Log.Logger.Error(exception, "Limen checkout [{CheckoutId}] could not be reconciled with Stripe", checkout.Id);
                    _context.ChangeTracker.Clear();
                }
                await row.ExecuteUpdateAsync(set => set.SetProperty(c => c.UpdatedAt, now), CancellationToken.None);
            }
            return stale.Count;
        }

        // ponytail: swept on each new checkout instead of by a worker; one indexed-enough UPDATE on a small
        // table. Move it into a scheduled job if checkouts reach thousands a day.
        private Task<int> ExpireAbandonedAsync()
        {
            var cutoff = Now - AbandonedAfter;
            var now = Now;
            return _context.StorefrontCheckout
                .Where(c => c.Status == (int)StorefrontCheckoutStatus.AwaitingPayment &&
                    c.StripeCheckoutSessionId == null && c.CreatedAt < cutoff)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(c => c.Status, (int)StorefrontCheckoutStatus.Expired)
                    .SetProperty(c => c.UpdatedAt, now));
        }

        private async Task<StorefrontCheckout> ExpireAsync(StorefrontCheckout checkout)
        {
            if (checkout.Status == (int)StorefrontCheckoutStatus.AwaitingPayment && checkout.StripeCheckoutSessionId == null &&
                checkout.PixExpiresAt is { } expiry && expiry <= Now)
            {
                checkout.Status = (int)StorefrontCheckoutStatus.Expired;
                checkout.UpdatedAt = Now;
                await _context.SaveChangesAsync();
            }

            return checkout;
        }

        #endregion

        #region Purchases

        public async Task<IReadOnlyList<StorefrontPurchaseDTO>> ListPurchasesAsync(Guid shopperId)
        {
            var ids = await _context.StorefrontCheckout.AsNoTracking()
                .Where(c => c.ShopperId == shopperId && (c.Status == (int)StorefrontCheckoutStatus.Paid || c.Status == (int)StorefrontCheckoutStatus.Settling))
                .OrderByDescending(c => c.PaidAt)
                .Select(c => c.Id)
                .ToListAsync();

            // ponytail: one read per purchase; batch them if an account ever holds hundreds.
            var purchases = new List<StorefrontPurchaseDTO>();
            foreach (var id in ids)
            {
                if (await GetPurchaseAsync(id) is { } purchase)
                    purchases.Add(purchase);
            }

            return purchases;
        }

        public async Task<IReadOnlyList<StorefrontPurchaseContactDTO>> ListPurchaseContactsAsync(Guid shopperId) =>
            (await _context.StorefrontCheckout.AsNoTracking()
                .Where(c => c.ShopperId == shopperId)
                .OrderBy(c => c.CreatedAt)
                .ToListAsync())
            .Select(c => new StorefrontPurchaseContactDTO(c.Id, Read<StorefrontCustomerDTO>(c.CustomerJson), Read<StorefrontAddressDTO>(c.AddressJson)))
            .ToList();

        public async Task<StorefrontPurchaseDTO?> GetPurchaseAsync(Guid checkoutId)
        {
            var checkout = await _context.StorefrontCheckout.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == checkoutId && (c.Status == (int)StorefrontCheckoutStatus.Paid || c.Status == (int)StorefrontCheckoutStatus.Settling));
            if (checkout == null)
                return null;

            var orders = await StorefrontOrders(checkout.Id).ToListAsync();
            var invoices = await InvoiceKeysAsync(orders.Select(o => o.Id).ToList());
            var views = orders
                .Select(order => ToOrderDto(checkout, order, invoices.GetValueOrDefault(order.Id)))
                .OrderBy(view => view.OrderNumber)
                .ToList();

            var refunds = Read<List<StorefrontOutcomeDTO>>(checkout.OutcomesJson)
                .Where(o => o.Outcome == StorefrontOutcomeKind.RefundedOutOfStock)
                .ToList();

            return new StorefrontPurchaseDTO(checkout.Id, checkout.PaidAt ?? checkout.CreatedAt, checkout.TotalValue,
                (StorefrontPaymentMethod)checkout.PaymentMethod, views, refunds, InstallmentOf(checkout));
        }

        public async Task<bool> AttachShopperAsync(Guid checkoutId, Guid shopperId)
        {
            var checkout = await _context.StorefrontCheckout.FirstOrDefaultAsync(c => c.Id == checkoutId && c.ShopperId == null);
            if (checkout == null)
                return false;

            checkout.ShopperId = shopperId;
            checkout.UpdatedAt = Now;
            await _context.SaveChangesAsync();
            return true;
        }

        public async Task<int> AttachGuestPurchasesAsync(string email, Guid shopperId)
        {
            var normalised = email.Trim().ToLowerInvariant();
            var checkouts = await _context.StorefrontCheckout
                .Where(c => c.ShopperId == null && (c.Status == (int)StorefrontCheckoutStatus.Paid || c.Status == (int)StorefrontCheckoutStatus.Settling) && c.Email == normalised)
                .ToListAsync();

            foreach (var checkout in checkouts)
            {
                checkout.ShopperId = shopperId;
                checkout.UpdatedAt = Now;
            }

            await _context.SaveChangesAsync();
            return checkouts.Count;
        }

        /// <summary>The account is gone; its purchases stay with the stores (fiscal retention), linked to no one (spec §5).</summary>
        public async Task DetachShopperAsync(Guid shopperId)
        {
            var shopperKey = shopperId.ToString();
            foreach (var checkout in await _context.StorefrontCheckout.Where(c => c.ShopperId == shopperId).ToListAsync())
            {
                checkout.ShopperId = null;
                checkout.UpdatedAt = Now;
            }

            foreach (var customer in await _context.Customer.Where(c => c.ExternalShopperId == shopperKey).ToListAsync())
            {
                customer.ExternalShopperId = null;
                customer.UpdatedAt = Now;
            }

            await _context.SaveChangesAsync();
        }

        public Task<Guid?> OwnerOfAsync(Guid checkoutId) =>
            _context.StorefrontCheckout.AsNoTracking()
                .Where(c => c.Id == checkoutId)
                .Select(c => c.ShopperId)
                .FirstOrDefaultAsync();

        /// <summary>
        /// The 7-day withdrawal (CDC art. 49, Decreto 7.962 art. 5): recorded at once, with a protocol,
        /// and the store told through its notification bell.
        /// </summary>
        public async Task<StorefrontOrderDTO?> RequestWithdrawalAsync(Guid checkoutId, string orderNumber, Guid actorUserId)
        {
            var (checkout, order) = await FindOrderAsync(checkoutId, orderNumber);
            if (checkout == null || order == null)
                return null;

            if (!CanWithdraw(order))
                return await OrderViewAsync(checkout, order);

            // The guard is in the UPDATE itself: two clicks at once record one withdrawal and one notification.
            var now = Now;
            var claimed = await _context.InTransactionAsync<int>(async (commit, token) =>
            {
                var rows = await _context.Order
                    .Where(o => o.Id == order.Id && o.WithdrawalRequestedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(o => o.WithdrawalRequestedAt, now).SetProperty(o => o.UpdatedAt, now), token);
                if (rows == 0)
                    return 0;

                _context.Notification.Add(new Notification
                {
                    Id = Guid.NewGuid(),
                    EnterpriseId = order.EnterpriseId!.Value,
                    Title = $"Desistência do pedido {OrderNumber(order.Id)} (Limen)",
                    Body = $"O cliente pediu a desistência da compra (CDC art. 49), protocolo {WithdrawalProtocol(order.Id)}. " +
                           "Envie as instruções de devolução e estorne o pedido quando o produto voltar.",
                    Severity = EnumNotificationSeverity.Warning,
                    CreatedByUserId = actorUserId,
                    CreatedAt = now,
                    IsActive = true
                });
                await _context.SaveChangesAsync(token);
                return await commit(rows);
            }, CancellationToken.None);
            order.WithdrawalRequestedAt ??= now;
            if (claimed == 0)
                return await OrderViewAsync(checkout, await _context.Order.AsNoTracking().Include(o => o.Enterprise).FirstAsync(o => o.Id == order.Id));

            return await OrderViewAsync(checkout, order);
        }

        /// <summary>Test mode only: moves an order along as its store would, through <c>OrderService.Update</c>.</summary>
        public async Task<StorefrontOrderDTO?> SimulateStepAsync(Guid checkoutId, string orderNumber, StorefrontSimulatedOrderStep step)
        {
            if (!SimulationEnabled)
                return null;

            var (checkout, order) = await FindOrderAsync(checkoutId, orderNumber);
            if (checkout == null || order == null)
                return null;

            if (order.Status is (int)EnumOrderStatus.Refund or (int)EnumOrderStatus.Finished)
                return await OrderViewAsync(checkout, order);

            var number = OrderNumber(order.Id);
            var tracking = $"LM{number[3..]}BR";
            var payload = new Order
            {
                Id = order.Id,
                EnterpriseId = order.EnterpriseId,
                Status = step switch
                {
                    StorefrontSimulatedOrderStep.Processing => (int)EnumOrderStatus.Processing,
                    StorefrontSimulatedOrderStep.Shipped => (int)EnumOrderStatus.Shipped,
                    _ => (int)EnumOrderStatus.Delivered
                },
                TrackingCode = step == StorefrontSimulatedOrderStep.Shipped ? tracking : null,
                TrackingUrl = step == StorefrontSimulatedOrderStep.Shipped
                    ? $"https://rastreamento.correios.com.br/app/index.php?objeto={tracking}"
                    : null,
                PaymentScheduledDate = default
            };

            _context.ChangeTracker.Clear();
            _orderService.Update(payload, order.EnterpriseId!.Value);
            _context.ChangeTracker.Clear();

            var updated = await _context.Order.AsNoTracking().FirstAsync(o => o.Id == order.Id);
            return await OrderViewAsync(checkout, updated);
        }

        public async Task<StorefrontInvoiceDTO?> GetInvoiceAsync(Guid checkoutId, string orderNumber)
        {
            var (checkout, order) = await FindOrderAsync(checkoutId, orderNumber);
            if (checkout == null || order == null ||
                checkout.Status is not ((int)StorefrontCheckoutStatus.Paid or (int)StorefrontCheckoutStatus.Settling))
                return null;

            var document = await AuthorizedInvoices(order.Id).FirstOrDefaultAsync();
            return document == null || string.IsNullOrWhiteSpace(document.XmlContent)
                ? null
                : new StorefrontInvoiceDTO(document.AccessKey, Encoding.UTF8.GetBytes(document.XmlContent));
        }

        private IQueryable<Order> StorefrontOrders(Guid checkoutId)
        {
            var reference = checkoutId.ToString();
            return _context.Order
                .Include(o => o.Enterprise)
                .Where(o => o.ExternalReference == reference && o.Channel == (int)EnumOrderChannel.Storefront && o.IsActive == true);
        }

        private async Task<(StorefrontCheckout? Checkout, Order? Order)> FindOrderAsync(Guid checkoutId, string orderNumber)
        {
            var checkout = await _context.StorefrontCheckout.AsNoTracking().FirstOrDefaultAsync(c => c.Id == checkoutId);
            if (checkout == null)
                return (null, null);

            var orders = await StorefrontOrders(checkoutId).ToListAsync();
            return (checkout, orders.FirstOrDefault(o => OrderNumber(o.Id) == orderNumber));
        }

        private IQueryable<NFeDocument> AuthorizedInvoices(Guid orderId) =>
            _context.NFeDocument.AsNoTracking()
                .Where(d => d.OrderId == orderId && d.Status == NFeStatus.Authorized && d.IsActive == true)
                .OrderByDescending(d => d.AuthorizedAtUtc);

        private async Task<Dictionary<Guid, string>> InvoiceKeysAsync(IReadOnlyCollection<Guid> orderIds) =>
            (await _context.NFeDocument.AsNoTracking()
                .Where(d => orderIds.Contains(d.OrderId) && d.Status == NFeStatus.Authorized && d.IsActive == true)
                .Select(d => new { d.OrderId, d.AccessKey, d.AuthorizedAtUtc })
                .ToListAsync())
            .GroupBy(d => d.OrderId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.AuthorizedAtUtc).First().AccessKey);

        private async Task<StorefrontOrderDTO> OrderViewAsync(StorefrontCheckout checkout, Order order)
        {
            order.Enterprise ??= await _context.Enterprise.AsNoTracking().FirstAsync(e => e.Id == order.EnterpriseId);
            var invoice = await AuthorizedInvoices(order.Id).Select(d => d.AccessKey).FirstOrDefaultAsync();
            return ToOrderDto(checkout, order, invoice);
        }

        private StorefrontOrderDTO ToOrderDto(StorefrontCheckout checkout, Order order, string? invoiceKey)
        {
            var number = OrderNumber(order.Id);
            var outcome = Read<List<StorefrontOutcomeDTO>>(checkout.OutcomesJson).FirstOrDefault(o => o.OrderNumber == number);
            var store = Read<StorefrontQuoteDTO>(checkout.QuoteJson).Stores.FirstOrDefault(s =>
                s.EnterpriseId == order.EnterpriseId ||
                (s.EnterpriseId == null && s.Slug == order.Enterprise?.StorefrontSlug));
            var address = Read<StorefrontAddressDTO>(checkout.AddressJson);

            return new StorefrontOrderDTO(
                number,
                checkout.Id,
                order.Enterprise?.StorefrontSlug ?? outcome?.Slug ?? "",
                order.Enterprise?.Name ?? outcome?.Name ?? "",
                order.Enterprise?.Email ?? "",
                ShopperStatus(order.Status),
                outcome?.Lines ?? store?.Lines ?? [],
                outcome?.Amount ?? order.TotalValue,
                outcome?.DeliveryDaysMin ?? store?.DeliveryDaysMin ?? 0,
                outcome?.DeliveryDaysMax ?? store?.DeliveryDaysMax ?? 0,
                (StorefrontPaymentMethod)checkout.PaymentMethod,
                address.City,
                address.Uf,
                checkout.PaidAt ?? order.CreatedAt,
                order.ShippedAt,
                order.DeliveredAt,
                order.TrackingCode,
                order.TrackingUrl,
                order.WithdrawalRequestedAt,
                order.WithdrawalRequestedAt == null ? null : WithdrawalProtocol(order.Id),
                CanWithdraw(order),
                invoiceKey);
        }

        /// <summary>Seven days from delivery; before delivery the shopper may always cancel (CDC art. 49).</summary>
        private bool CanWithdraw(Order order) =>
            order.Status != (int)EnumOrderStatus.Refund &&
            order.WithdrawalRequestedAt == null &&
            (order.DeliveredAt == null || Now <= order.DeliveredAt.Value + WithdrawalWindow);

        public static StorefrontOrderStatus ShopperStatus(int status) => (EnumOrderStatus)status switch
        {
            EnumOrderStatus.Processing => StorefrontOrderStatus.Processing,
            EnumOrderStatus.Shipped => StorefrontOrderStatus.Shipped,
            EnumOrderStatus.Delivered or EnumOrderStatus.Finished => StorefrontOrderStatus.Delivered,
            EnumOrderStatus.Refund => StorefrontOrderStatus.Refunded,
            _ => StorefrontOrderStatus.Paid
        };

        #endregion

        public static string OrderNumber(Guid orderId) => StorefrontOrderNumber.For(orderId);

        public static string WithdrawalProtocol(Guid orderId) => "DS-" + orderId.ToString("N")[..8].ToUpperInvariant();

        private static StorefrontOutcomeDTO Outcome(StorefrontQuoteStoreDTO store, StorefrontOutcomeKind kind, string? orderNumber, string contactEmail) =>
            new(store.Slug, store.Name, kind, orderNumber, store.Subtotal + store.Shipping, store.DeliveryDaysMin, store.DeliveryDaysMax, contactEmail, store.Lines);

        private StorefrontCheckoutDTO ToDto(StorefrontCheckout checkout)
        {
            // In the local Stripe sandbox, Simulated remains true internally to prevent Connect
            // transfers. A Stripe session is still a real provider checkout and must be rendered
            // as such by Limen, so expose it as non-simulated in the checkout DTO.
            var hasStripeCheckout = !string.IsNullOrWhiteSpace(checkout.StripeCheckoutSessionId);
            var simulated = checkout.Simulated && !hasStripeCheckout;
            return new StorefrontCheckoutDTO(
            checkout.Id,
            (StorefrontCheckoutStatus)checkout.Status,
            (StorefrontPaymentMethod)checkout.PaymentMethod,
            simulated ? checkout.TotalValue : checkout.TotalWithInterest ?? checkout.TotalValue,
            checkout.Email,
            checkout.CreatedAt,
            checkout.PixCode == null || (hasStripeCheckout && checkout.Status == (int)StorefrontCheckoutStatus.AwaitingPayment && checkout.PixExpiresAt <= Now)
                ? null
                : new StorefrontPixDTO(checkout.PixCode, checkout.PixExpiresAt ?? checkout.CreatedAt),
            checkout.DeclineCode,
            Read<StorefrontQuoteDTO>(checkout.QuoteJson),
            Read<List<StorefrontOutcomeDTO>>(checkout.OutcomesJson),
            simulated,
            Read<StorefrontCustomerDTO>(checkout.CustomerJson).FullName,
            InstallmentOf(checkout),
            PaymentPublishableKey: _configuration["Storefront:SavedCards:StripeTest:PublishableKey"]);
        }

        /// <summary>The card plan the shopper chose; null for Pix.</summary>
        private static StorefrontInstallmentDTO? InstallmentOf(StorefrontCheckout checkout) =>
            checkout.PaymentMethod != (int)StorefrontPaymentMethod.Card
                ? null
                : new StorefrontInstallmentDTO(checkout.Installments, checkout.InstallmentValue ?? checkout.TotalValue,
                    checkout.TotalWithInterest ?? checkout.TotalValue, checkout.InterestMonthly ?? 0, checkout.CetAnnual ?? 0);

        private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json)!;

        private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

        /// <summary>A code shaped like a Pix copy-and-paste string and plainly marked as a test; no bank will accept it.</summary>
        private static (string Code, DateTime ExpiresAt) NewPix(Guid id, decimal total, DateTime now) =>
            ($"00020126580014BR.GOV.BCB.PIX0136LIMEN-TESTE-{id.ToString("N")[..12].ToUpperInvariant()}5204000053039865406{total.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}5802BR5905LIMEN6009SAO PAULO6304TEST",
                now + PixLifetime);
    }
}
