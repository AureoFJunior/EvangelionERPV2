using EvangelionERPV2.TestSupport;
using EvangelionERPV2.OrderModule.Application.Interface;
using EvangelionERPV2.PdvModule.Application.Interface;
using EvangelionERPV2.PdvModule.Application.Services;
using EvangelionERPV2.ProductModule.Application.Interface;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.DTOs;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace EvangelionERPV2.PdvModule.Test
{
    /// <summary>A discount above the shop's cashier limit needs an approval the server itself verified.</summary>
    public class PdvDiscountLimitTests : IDisposable
    {
        private const string Terminal = "CAIXA-01";
        private static readonly PdvSaleAuthority Cashier = new(Terminal, MayDiscount: true);

        private readonly PdvTestContext _database = new();
        private readonly Guid _enterpriseId = Guid.NewGuid();
        private readonly Guid _userId = Guid.NewGuid();
        private readonly Guid _sessionId = Guid.NewGuid();
        private readonly Guid _productId = Guid.NewGuid();
        private readonly AppDbContext _context;
        private readonly PdvService _service;
        private readonly Mock<IOrderService<Order>> _orders = new();
        private bool _failNextOrder;

        public PdvDiscountLimitTests()
        {
            _context = _database.CreateContext();

            _orders.Setup(x => x.CreateAsync(It.IsAny<Order>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<Guid?>()))
                .ReturnsAsync((Order order, bool _, bool _, string? _, Guid? _) =>
                {
                    if (_failNextOrder)
                    {
                        _failNextOrder = false;
                        throw new InvalidOperationException("order store unavailable");
                    }
                    order.Id = Guid.NewGuid();
                    return order;
                });

            _service = Service(_context);
        }

        private PdvService Service(AppDbContext context) => new(context,
            new Repository<CashSession>(context),
            new Repository<CashMovement>(context),
            new Repository<PdvSale>(context),
            new Repository<PdvSalePayment>(context),
            _orders.Object,
            new Mock<IProductService<Product>>().Object,
            new Repository<PdvCharge>(context),
            PixProviderStubs.Object());

        public void Dispose() => _database.Dispose();

        [Theory]
        [InlineData(0, 100, 0, true)]
        [InlineData(0, 99.99, 0.01, false)]
        [InlineData(10, 90, 10, true)]
        [InlineData(10, 89, 11, false)]
        [InlineData(10, 89, 0, false)]
        [InlineData(0, 100, 5, false)]
        [InlineData(0, 120, 0, true)]
        public async Task OnlineSales_AreHeldToTheLimit_ByDeclaredDiscountOrCatalogGap(
            double limit, double charged, double declared, bool isAccepted)
        {
            await SeedAsync((decimal)limit);
            var result = await SyncAsync(Sale((decimal)charged, (decimal)declared));

            Assert.Equal(isAccepted ? null : PdvSaleSyncResultDTO.DiscountApprovalRequired, result.RejectCode);
            Assert.Equal(isAccepted ? 1 : 0, await _context.PdvSale.CountAsync());
        }

        [Fact]
        public async Task ALineAboveTheCatalog_DoesNotHideAnotherLinesDiscount()
        {
            await SeedAsync(0);
            var other = await AddProductAsync(100m);
            var sale = Sale(50m, 0m);
            sale.Items = [.. sale.Items, new PdvSaleItemRequestDTO { ProductId = other, Quantity = 1, Value = 150m }];
            sale.Payments = [new PdvSalePaymentRequestDTO { Method = (int)EnumPaymentMethod.Cash, Amount = 200m }];

            Assert.Equal(PdvSaleSyncResultDTO.DiscountApprovalRequired, (await SyncAsync(sale)).RejectCode);
        }

        [Fact]
        public async Task ARefusedOnlineSale_CanBeSentAgainOnceApproved()
        {
            await SeedAsync(0);
            var sale = Sale(80m, 20m);
            await SyncAsync(sale);

            var approval = await ApproveAsync(sale);
            var result = await SyncAsync(sale);
            var resent = await SyncAsync(sale);

            Assert.Equal((int)EnumPdvSaleStatus.Synced, result.Status);
            Assert.True(resent.WasAlreadyRecorded);
            var stored = await _context.PdvSale.AsNoTracking().SingleAsync();
            Assert.Equal(approval.ClientOverrideId, stored.DiscountApprovalId);
            Assert.False(stored.NeedsReview);
        }

        [Theory]
        [InlineData("outcome")]
        [InlineData("sale")]
        [InlineData("terminal")]
        [InlineData("action")]
        [InlineData("amount")]
        [InlineData("tenant")]
        [InlineData("supervisor")]
        public async Task AnApprovalForSomethingElse_DoesNotCoverTheSale(string field)
        {
            await SeedAsync(0);
            var sale = Sale(80m, 20m);
            await ApproveAsync(sale, approval =>
            {
                switch (field)
                {
                    case "outcome": approval.Outcome = (int)EnumPdvApprovalOutcome.Unverified; break;
                    case "sale": approval.ClientSaleId = Guid.NewGuid(); break;
                    case "terminal": approval.TerminalId = "CAIXA-02"; break;
                    case "action": approval.Permission = "pdv.item.void"; break;
                    case "amount": approval.Amount = 19.99m; break;
                    case "tenant": approval.EnterpriseId = Guid.NewGuid(); break;
                    case "supervisor": approval.SupervisorUserId = Guid.NewGuid(); break;
                }
            });

            Assert.Equal(PdvSaleSyncResultDTO.DiscountApprovalRequired, (await SyncAsync(sale)).RejectCode);
        }

        [Fact]
        public async Task AnOfflineSaleWithoutAVerifiedApproval_IsAcceptedAndListedForReview()
        {
            await SeedAsync(5);
            var sale = Sale(80m, 0m);
            sale.SoldOffline = true;
            sale.DiscountApproval = new PdvDiscountApprovalRequestDTO { ApprovalId = Guid.NewGuid(), SupervisorUserId = Guid.NewGuid() };

            Assert.Equal((int)EnumPdvSaleStatus.Synced, (await SyncAsync(sale)).Status);

            var flagged = Assert.Single(await _service.GetSalesNeedingReviewAsync(_enterpriseId, null, 50));
            Assert.Equal(20m, flagged.CatalogDifference);
            var line = Assert.Single(flagged.Lines);
            Assert.Equal((100m, 80m), (line.CatalogPrice, line.ChargedPrice));
            Assert.Null((await _context.PdvSale.AsNoTracking().SingleAsync()).DiscountApprovalId);
            Assert.Empty(await _service.GetSalesNeedingReviewAsync(Guid.NewGuid(), null, 50));
        }

        [Fact]
        public async Task AnOfflineSaleWithinTheLimit_IsNotListed()
        {
            await SeedAsync(20);
            var sale = Sale(80m, 20m);
            sale.SoldOffline = true;
            await SyncAsync(sale);

            Assert.Empty(await _service.GetSalesNeedingReviewAsync(_enterpriseId, null, 50));
        }

        [Fact]
        public async Task OnlyAnEnrolledTill_MaySayASaleWasOffline()
        {
            await SeedAsync(0);
            var sale = Sale(80m, 20m);
            sale.SoldOffline = true;

            var result = await _service.SyncSaleAsync(sale, _enterpriseId, _userId, Cashier with { TerminalId = null });

            Assert.Equal(PdvSaleSyncResultDTO.DiscountApprovalRequired, result.RejectCode);
            Assert.Equal(0, await _context.PdvSale.CountAsync());
        }

        [Fact]
        public async Task ADiscountSpreadOverWeighedLines_IsCoveredByItsOwnApproval()
        {
            await SeedAsync(0);
            (decimal Quantity, decimal Price)[] lines = [(1.263m, 27.85m), (2.145m, 51.13m), (1.711m, 44.39m)];
            var totals = lines.Select(line => Cents(line.Quantity * line.Price)).ToArray();
            var shares = totals.Select(total => Cents(2m * (total / totals.Sum()))).ToArray();
            shares[Array.IndexOf(totals, totals.Max())] += 2m - shares.Sum();

            var sale = Sale(0m, 2m);
            var items = new List<PdvSaleItemRequestDTO>();
            for (var i = 0; i < lines.Length; i++)
            {
                items.Add(new PdvSaleItemRequestDTO
                {
                    ProductId = await AddProductAsync(lines[i].Price),
                    Quantity = lines[i].Quantity,
                    Value = (totals[i] - shares[i]) / lines[i].Quantity
                });
            }

            sale.Items = items;
            sale.Payments = [new PdvSalePaymentRequestDTO { Method = (int)EnumPaymentMethod.Cash, Amount = totals.Sum() - 2m }];
            await ApproveAsync(sale);

            Assert.Equal((int)EnumPdvSaleStatus.Synced, (await SyncAsync(sale)).Status);

            static decimal Cents(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        }

        [Fact]
        public async Task ACallerWhoMayNotDiscount_HasNoLimitToUse()
        {
            await SeedAsync(50);

            Assert.NotNull((await _service.SyncSaleAsync(Sale(90m, 10m), _enterpriseId, _userId,
                Cashier with { MayDiscount = false })).RejectCode);
            Assert.NotNull((await _service.SyncSaleAsync(Sale(90m, 10m), _enterpriseId, _userId)).RejectCode);
        }

        [Theory]
        [InlineData(80, 0)]
        [InlineData(100, 20)]
        public async Task AnUnfinishedSaleSentAgainWithADifferentDiscount_IsCheckedAgain(double charged, double declared)
        {
            await SeedAsync(10);
            var original = Sale(100m, 0m);
            await FailBeforeTheOrderAsync(original);

            var changed = Sale((decimal)charged, (decimal)declared);
            changed.ClientSaleId = original.ClientSaleId;

            Assert.Equal(PdvSaleSyncResultDTO.DiscountApprovalRequired, (await SyncAsync(changed)).RejectCode);
            var stored = await _context.PdvSale.AsNoTracking().SingleAsync();
            Assert.Equal((int)EnumPdvSaleStatus.Pending, stored.Status);
            Assert.Null(stored.OrderId);
        }

        [Fact]
        public async Task AnUnfinishedOfflineSaleSentAgainWithALowerPrice_IsListedForReview()
        {
            await SeedAsync(10);
            var original = Sale(100m, 0m);
            original.SoldOffline = true;
            await FailBeforeTheOrderAsync(original);

            var changed = Sale(80m, 0m);
            changed.ClientSaleId = original.ClientSaleId;
            changed.SoldOffline = true;

            Assert.Equal((int)EnumPdvSaleStatus.Synced, (await SyncAsync(changed)).Status);
            var flagged = Assert.Single(await _service.GetSalesNeedingReviewAsync(_enterpriseId, null, 50));
            Assert.Equal(20m, flagged.CatalogDifference);
        }

        [Fact]
        public async Task AnUnfinishedSaleSentAgainUnchanged_IsRecordedOnce()
        {
            await SeedAsync(10);
            var sale = Sale(80m, 0m);
            await ApproveAsync(sale, approval => approval.Amount = 20m);
            await FailBeforeTheOrderAsync(sale);

            var retried = await SyncAsync(sale);
            var resent = await SyncAsync(sale);

            Assert.Equal((int)EnumPdvSaleStatus.Synced, retried.Status);
            Assert.False(retried.WasAlreadyRecorded);
            Assert.True(resent.WasAlreadyRecorded);
            var stored = await _context.PdvSale.AsNoTracking().SingleAsync();
            Assert.Equal(sale.DiscountApproval!.ApprovalId, stored.DiscountApprovalId);
            Assert.False(stored.NeedsReview);
        }

        [Fact]
        public async Task ASaleWhoseProcessingLeaseExpired_IsCheckedAgain()
        {
            await SeedAsync(10);
            var original = Sale(100m, 0m);
            await FailBeforeTheOrderAsync(original);

            var stuck = await _context.PdvSale.SingleAsync();
            stuck.Status = (int)EnumPdvSaleStatus.Processing;
            stuck.UpdatedAt = DateTime.UtcNow.AddHours(-1);
            await _context.SaveChangesAsync();

            var changed = Sale(80m, 0m);
            changed.ClientSaleId = original.ClientSaleId;

            Assert.Equal(PdvSaleSyncResultDTO.DiscountApprovalRequired, (await SyncAsync(changed)).RejectCode);
            Assert.Null((await _context.PdvSale.AsNoTracking().SingleAsync()).OrderId);
        }

        [Fact]
        public async Task ASaleThatLostTheRaceToRecordItsClaim_IsCheckedAgainstItsOwnLines()
        {
            await SeedAsync(10);
            var sale = Sale(80m, 0m);
            sale.SoldOffline = true;
            var session = await _context.CashSession.AsNoTracking().SingleAsync();
            var rival = new RecordRivalClaim(_database, new PdvSale
            {
                Id = Guid.NewGuid(), EnterpriseId = _enterpriseId, ClientSaleId = sale.ClientSaleId,
                CashSessionId = session.Id, TerminalId = Terminal, UserId = _userId, SoldAtLocal = DateTime.UtcNow,
                Status = (int)EnumPdvSaleStatus.Pending, CreatedAt = DateTime.UtcNow, IsActive = true
            });

            var result = await Service(_database.CreateContext(rival))
                .SyncSaleAsync(sale, _enterpriseId, _userId, Cashier);

            Assert.True(rival.Recorded);
            Assert.Equal((int)EnumPdvSaleStatus.Synced, result.Status);
            var stored = await _context.PdvSale.AsNoTracking().SingleAsync();
            Assert.True(stored.NeedsReview);
            Assert.NotNull(stored.ReviewLines);
        }

        [Fact]
        public async Task ASaleWhoseOrderAlreadyExists_IsLinkedToItWithoutCheckingTheResend()
        {
            await SeedAsync(10);
            var original = Sale(100m, 0m);
            await FailBeforeTheOrderAsync(original);
            var orderId = Guid.NewGuid();
            _orders.Setup(x => x.GetByExternalReferenceAsync(_enterpriseId, It.IsAny<string>()))
                .ReturnsAsync(new Order { Id = orderId, EnterpriseId = _enterpriseId });

            var changed = Sale(80m, 0m);
            changed.ClientSaleId = original.ClientSaleId;

            Assert.Equal((int)EnumPdvSaleStatus.Synced, (await SyncAsync(changed)).Status);
            var stored = await _context.PdvSale.AsNoTracking().SingleAsync();
            Assert.Equal(orderId, stored.OrderId);
            Assert.Equal(0m, stored.DiscountAmount);
            Assert.False(stored.NeedsReview);
            _orders.Verify(x => x.CreateAsync(It.IsAny<Order>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<Guid?>()), Times.Once);
        }

        /// <summary>Records another request's claim for the same sale just before this one records its own.</summary>
        private sealed class RecordRivalClaim(PdvTestContext database, PdvSale rival) : DbCommandInterceptor
        {
            public bool Recorded { get; private set; }

            public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
                System.Data.Common.DbCommand command, CommandEventData eventData,
                InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
            {
                if (!Recorded && command.CommandText.Contains("\"Product\""))
                {
                    Recorded = true;
                    var other = database.CreateContext();
                    other.PdvSale.Add(rival);
                    await other.SaveChangesAsync(cancellationToken);
                }

                return result;
            }
        }

        [Fact]
        public async Task AnApprovalForABiggerBasket_DoesNotCoverASmallerOne()
        {
            await SeedAsync(0);
            var other = await AddProductAsync(50m);
            var approved = Sale(80m, 20m);
            approved.Items = [.. approved.Items, new PdvSaleItemRequestDTO { ProductId = other, Quantity = 1, Value = 50m }];
            await ApproveAsync(approved);

            var smaller = Sale(80m, 20m);
            smaller.ClientSaleId = approved.ClientSaleId;
            smaller.DiscountApproval = approved.DiscountApproval;

            Assert.Equal(PdvSaleSyncResultDTO.DiscountApprovalRequired, (await SyncAsync(smaller)).RejectCode);

            smaller.SoldOffline = true;
            Assert.Equal((int)EnumPdvSaleStatus.Synced, (await SyncAsync(smaller)).Status);
            var stored = await _context.PdvSale.AsNoTracking().SingleAsync();
            Assert.True(stored.NeedsReview);
            Assert.Null(stored.DiscountApprovalId);
        }

        [Theory]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1.263, 35.16, true)]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1.263, 35.15, false)]
        [InlineData(nameof(EnumUnitOfMeasure.Unit), 1.263, 35.16, false)]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1, 27.84, false)]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1.2, 33.41, false)]
        public async Task OnlyAWeighedLineThatWasRounded_MayCarryACentOfRounding(
            string unitOfMeasure, double weight, double chargedTotal, bool isAccepted)
        {
            await SeedAsync(0);
            var (quantity, charged) = ((decimal)weight, (decimal)chargedTotal);
            var sale = Sale(charged, 0m);
            sale.Items = [new PdvSaleItemRequestDTO { ProductId = await AddProductAsync(27.85m, unitOfMeasure: unitOfMeasure), Quantity = quantity, Value = charged / quantity }];

            Assert.Equal(isAccepted ? null : PdvSaleSyncResultDTO.DiscountApprovalRequired, (await SyncAsync(sale)).RejectCode);
        }

        [Theory]
        [InlineData(CommitFault.RolledBack)]
        [InlineData(CommitFault.AcknowledgementLost)]
        public async Task ASaleWhoseCommitsFail_IsRecordedOnce(CommitFault fault)
        {
            await SeedAsync(0);
            var sale = Sale(100m, 0m);

            _database.Commits.Fault = fault;
            var result = await SyncAsync(sale);
            _database.Commits.Fault = CommitFault.None;

            Assert.Equal((int)EnumPdvSaleStatus.Synced, result.Status);
            Assert.True(_database.Commits.Failed > 0);
            Assert.Single(await _context.PdvSalePayment.AsNoTracking().ToListAsync());
            Assert.Single(await _context.CashMovement.AsNoTracking()
                .Where(movement => movement.Type == (int)EnumCashMovementType.Sale).ToListAsync());
            Assert.True((await SyncAsync(sale)).WasAlreadyRecorded);
        }

        private async Task FailBeforeTheOrderAsync(PdvSaleSyncRequestDTO sale)
        {
            _failNextOrder = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(sale));
            Assert.Equal((int)EnumPdvSaleStatus.Pending, (await _context.PdvSale.AsNoTracking().SingleAsync()).Status);
        }

        private Task<PdvSaleSyncResultDTO> SyncAsync(PdvSaleSyncRequestDTO sale) =>
            _service.SyncSaleAsync(sale, _enterpriseId, _userId, Cashier);

        private async Task SeedAsync(decimal limitPercent)
        {
            _context.Enterprise.Add(new Enterprise { Id = _enterpriseId, Name = "Loja", PdvCashierDiscountLimitPercent = limitPercent });
            await AddProductAsync(100m, _productId);
            await _service.OpenSessionAsync(new OpenCashSessionRequestDTO
            {
                ClientSessionId = _sessionId, TerminalId = Terminal, OpeningFloat = 0m, OpenedAt = DateTime.UtcNow
            }, _enterpriseId, _userId);
        }

        private async Task<Guid> AddProductAsync(decimal price, Guid? id = null, string unitOfMeasure = nameof(EnumUnitOfMeasure.Unit))
        {
            var product = new Product
            {
                Id = id ?? Guid.NewGuid(), Name = "Item", EnterpriseId = _enterpriseId, DefaultValue = price,
                UnitOfMeasure = unitOfMeasure, IsActive = true
            };
            _context.Product.Add(product);
            await _context.SaveChangesAsync();
            return product.Id;
        }

        private async Task<decimal> GrossAsync(PdvSaleSyncRequestDTO sale)
        {
            var catalog = await _context.Product.AsNoTracking().ToDictionaryAsync(product => product.Id, product => product.DefaultValue);
            return sale.Items.Sum(item => CatalogPrice.RoundMoney(Math.Max(catalog[item.ProductId], item.Value) * item.Quantity));
        }

        private async Task<PdvOverrideAudit> ApproveAsync(PdvSaleSyncRequestDTO sale, Action<PdvOverrideAudit>? change = null)
        {
            var approval = PdvOverrideAudit.Record(_enterpriseId, Guid.NewGuid(), Guid.NewGuid(), _userId, Terminal,
                sale.ClientSaleId, PdvSaleAuthority.OverrideDiscountPermission, EnumPdvApprovalOutcome.Approved,
                DateTime.UtcNow, sale.DiscountAmount, await GrossAsync(sale));
            sale.DiscountApproval = new PdvDiscountApprovalRequestDTO
            {
                ApprovalId = approval.ClientOverrideId, SupervisorUserId = approval.SupervisorUserId,
                ApprovedGross = approval.ApprovedGross
            };
            change?.Invoke(approval);
            _context.PdvOverrideAudit.Add(approval);
            await _context.SaveChangesAsync();
            return approval;
        }

        private PdvSaleSyncRequestDTO Sale(decimal charged, decimal declared) => new()
        {
            ClientSaleId = Guid.NewGuid(),
            ClientSessionId = _sessionId,
            TerminalId = Terminal,
            SoldAtLocal = DateTime.UtcNow,
            DiscountAmount = declared,
            Items = [new PdvSaleItemRequestDTO { ProductId = _productId, Quantity = 1m, Value = charged }],
            Payments = [new PdvSalePaymentRequestDTO { Method = (int)EnumPaymentMethod.Cash, Amount = charged }]
        };
    }
}
