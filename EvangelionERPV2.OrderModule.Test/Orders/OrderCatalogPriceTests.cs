using System.Linq.Expressions;
using EvangelionERPV2.OrderModule.Application.Interface;
using EvangelionERPV2.OrderModule.Application.Services;
using EvangelionERPV2.Shared.DTOs;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Repositories;
using Moq;

namespace EvangelionERPV2.OrderModule.Test
{
    public class OrderCatalogPriceTests
    {
        private readonly Guid _enterpriseId = Guid.NewGuid();
        private readonly Guid _userId = Guid.NewGuid();
        private readonly List<Product> _products = [];
        private readonly Mock<IRepository<Order>> _orders = new();
        private readonly Mock<IOrderRabbitMQManager> _queue = new();
        private readonly OrderService _service;

        public OrderCatalogPriceTests()
        {
            _orders.Setup(r => r.ExecuteInTransactionAsync(It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>()))
                .Returns((Func<Task> operation, CancellationToken _) => operation());
            _orders.Setup(r => r.CreateAsync(It.IsAny<Order>())).ReturnsAsync((Order order) => order);

            var products = new Mock<IRepository<Product>>();
            products.Setup(r => r.GetAllAsync(It.IsAny<Expression<Func<Product, bool>>?>()))
                .ReturnsAsync((Expression<Func<Product, bool>>? predicate) =>
                    predicate == null ? _products : _products.Where(predicate.Compile()).ToList());

            var enterprises = new Mock<IRepository<Enterprise>>();
            enterprises.Setup(r => r.GetByIdAsync(It.IsAny<Guid>()))
                .ReturnsAsync((Guid id) => new Enterprise { Id = id, IsActive = true, Name = "Enterprise" });

            _service = new OrderService(
                _orders.Object,
                Mock.Of<OrderModule.Domain.Interface.IOrderRepository<Order>>(),
                products.Object,
                Mock.Of<IRepository<OrderedProduct>>(),
                enterprises.Object,
                Mock.Of<IRepository<Customer>>(),
                Mock.Of<IRepository<Bill>>(),
                Mock.Of<ProductModule.Application.Interface.IProductService<Product>>(),
                _queue.Object,
                new OrderReportGeneratorService(products.Object));
        }

        [Fact]
        public async Task BelowTheCatalog_WithoutApproval_IsRefused()
        {
            var order = Order((AddProduct(10m), 1m, 9.99m));

            await Assert.ThrowsAsync<PriceBelowCatalogException>(() => _service.CreateAsync(order));

            _orders.Verify(r => r.CreateAsync(It.IsAny<Order>()), Times.Never);
        }

        [Fact]
        public async Task BelowTheCatalog_WithApproval_IsCreated_AndRecordsWhoApproved()
        {
            var order = Order((AddProduct(10m), 1m, 7m));

            var created = await _service.CreateAsync(order, belowCatalogApproverId: _userId);

            Assert.Equal(_userId, created.BelowCatalogApprovedByUserId);
        }

        [Fact]
        public async Task AtOrAboveTheCatalog_NeedsNoApproval_AndRecordsNobody()
        {
            var order = Order((AddProduct(10m), 1m, 10m), (AddProduct(5m), 2m, 6m));

            var created = await _service.CreateAsync(order, belowCatalogApproverId: _userId);

            Assert.Null(created.BelowCatalogApprovedByUserId);
        }

        [Fact]
        public async Task ThePromotionalPrice_IsTheCatalog()
        {
            var productId = AddProduct(8m);
            var product = _products.Single(p => p.Id == productId);
            product.CompareAtPrice = 10m;
            product.PromotionEndsAt = DateTime.UtcNow.AddDays(3);

            var created = await _service.CreateAsync(Order((productId, 1m, 8m)));

            Assert.Null(created.BelowCatalogApprovedByUserId);
        }

        [Fact]
        public async Task AWeighedLine_ComparesTheRoundedLineTotal()
        {
            var productId = AddProduct(27.85m);
            const decimal quantity = 1.263m;

            Assert.NotNull(await _service.CreateAsync(Order((productId, quantity, 35.17m / quantity))));

            await Assert.ThrowsAsync<PriceBelowCatalogException>(
                () => _service.CreateAsync(Order((productId, quantity, 35.16m / quantity))));
        }

        [Theory]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1.263, 35.16, false)]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1.263, 35.15, true)]
        [InlineData(nameof(EnumUnitOfMeasure.Unit), 1.263, 35.16, true)]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1, 27.84, true)]
        [InlineData(nameof(EnumUnitOfMeasure.Kg), 1.2, 33.41, true)]
        public async Task OnlyAWeighedLineThatWasRounded_MayCarryACentOfRounding(
            string unitOfMeasure, double weight, double chargedTotal, bool needsApproval)
        {
            var quantity = (decimal)weight;
            var order = Order((AddProduct(27.85m, unitOfMeasure), quantity, (decimal)chargedTotal / quantity));

            if (needsApproval)
                await Assert.ThrowsAsync<PriceBelowCatalogException>(() => _service.CreateAsync(order));
            else
                Assert.Null((await _service.CreateAsync(order)).BelowCatalogApprovedByUserId);
        }

        [Fact]
        public async Task AnotherTenantsProduct_IsNeverPricedFromItsCatalog()
        {
            var foreign = new Product { Id = Guid.NewGuid(), EnterpriseId = Guid.NewGuid(), IsActive = true, DefaultValue = 1m, Name = "Foreign" };
            _products.Add(foreign);

            var error = await Assert.ThrowsAsync<InsertDatabaseException>(
                () => _service.CreateAsync(Order((foreign.Id, 1m, 1m)), belowCatalogApproverId: _userId));

            Assert.Contains("not found", error.InnerException?.Message ?? error.Message);
            _orders.Verify(r => r.CreateAsync(It.IsAny<Order>()), Times.Never);
        }

        [Fact]
        public async Task ATillOrder_KeepsTheTillsOwnRules()
        {
            var order = Order((AddProduct(10m), 1m, 5m));
            order.Channel = (int)EnumOrderChannel.Pdv;

            var created = await _service.CreateAsync(order);

            Assert.Null(created.BelowCatalogApprovedByUserId);
        }

        [Fact]
        public async Task TheEnqueueCheck_RefusesBeforeQueuing_AndCarriesTheApproverOnTheMessage()
        {
            var productId = AddProduct(10m);

            await Assert.ThrowsAsync<PriceBelowCatalogException>(
                () => _service.AssertCatalogPricesAsync(Order((productId, 1m, 9m)), null));

            CreateQueuedOrderRequestDTO? sent = null;
            _queue.Setup(q => q.EnqueueAsync(It.IsAny<CreateQueuedOrderRequestDTO>()))
                .Callback((CreateQueuedOrderRequestDTO message) => sent = message)
                .Returns(Task.CompletedTask);

            var approved = Order((productId, 1m, 9m));
            await _service.AssertCatalogPricesAsync(approved, _userId);
            await _service.InsertOrderInQueue(approved);

            Assert.Equal(_userId, sent?.BelowCatalogApprovedByUserId);
        }

        private Guid AddProduct(decimal price, string unitOfMeasure = nameof(EnumUnitOfMeasure.Unit))
        {
            var product = new Product
            {
                Id = Guid.NewGuid(),
                EnterpriseId = _enterpriseId,
                IsActive = true,
                Name = "Product",
                DefaultValue = price,
                UnitOfMeasure = unitOfMeasure,
                StorageQuantity = 100
            };
            _products.Add(product);
            return product.Id;
        }

        private Order Order(params (Guid ProductId, decimal Quantity, decimal Value)[] lines) => new()
        {
            EnterpriseId = _enterpriseId,
            UserId = _userId,
            PaymentScheduledDate = DateTime.UtcNow.Date.AddDays(30),
            OrderedProduct = lines.Select(line => new OrderedProduct
            {
                ProductId = line.ProductId,
                Quantity = line.Quantity,
                Value = line.Value,
                IsActive = true
            }).ToList()
        };
    }
}
