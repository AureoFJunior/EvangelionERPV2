using System.Security.Claims;
using AutoMapper;
using EvangelionERPV2.OrderModule.Application.Interface;
using EvangelionERPV2.Shared.DTOs;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Web.Controllers;
using EvangelionERPV2.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace EvangelionERPV2.Test.Security
{
    public class OrderControllerPriceOverrideTests
    {
        private readonly Guid _enterpriseId = Guid.NewGuid();
        private readonly Guid _userId = Guid.NewGuid();
        private readonly Mock<IOrderService<Order>> _service = new();
        private readonly Mock<IRepository<User>> _users = new();

        public OrderControllerPriceOverrideTests()
        {
            _users.Setup(r => r.GetByIdAsync(_userId))
                .ReturnsAsync(new User { Id = _userId, IsActive = true, EnterpriseId = _enterpriseId });
        }

        [Fact]
        public void OnlyManagersAndAbove_MayPriceBelowTheCatalog()
        {
            Assert.False(RbacRolePermissionMap.HasPermission((short)EnumAccessLevel.Employee, RbacPermissions.Orders.OverridePrice));
            Assert.False(RbacRolePermissionMap.HasPermission((short)EnumAccessLevel.Supervisor, RbacPermissions.Orders.OverridePrice));
            Assert.True(RbacRolePermissionMap.HasPermission((short)EnumAccessLevel.Manager, RbacPermissions.Orders.OverridePrice));
            Assert.True(RbacRolePermissionMap.HasPermission((short)EnumAccessLevel.Admin, RbacPermissions.Orders.OverridePrice));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task InsertOrder_NamesTheCallerAsApprover_OnlyWithThePermission(bool mayOverride)
        {
            Guid? approver = Guid.Empty;
            _service.Setup(s => s.CreateAsync(It.IsAny<Order>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<Guid?>()))
                .Callback<Order, bool, bool, string?, Guid?>((_, _, _, _, id) => approver = id)
                .ReturnsAsync((Order order, bool _, bool _, string? _, Guid? _) => order);

            await Controller(mayOverride).InsertOrder(Request());

            Assert.Equal(mayOverride ? _userId : null, approver);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AddOrder_ChecksThePricesBeforeEnqueuing(bool mayOverride)
        {
            Guid? approver = Guid.Empty;
            _service.Setup(s => s.AssertCatalogPricesAsync(It.IsAny<Order>(), It.IsAny<Guid?>()))
                .Callback<Order, Guid?>((_, id) => approver = id)
                .Returns(Task.CompletedTask);

            await Controller(mayOverride).AddOrder(Request());

            Assert.Equal(mayOverride ? _userId : null, approver);
            _service.Verify(s => s.InsertOrderInQueue(It.IsAny<Order>()), Times.Once);
        }

        [Fact]
        public async Task AddOrder_WhenThePriceIsRefused_EnqueuesNothing()
        {
            _service.Setup(s => s.AssertCatalogPricesAsync(It.IsAny<Order>(), It.IsAny<Guid?>()))
                .ThrowsAsync(new PriceBelowCatalogException("below"));

            await Assert.ThrowsAsync<PriceBelowCatalogException>(() => Controller(false).AddOrder(Request()));

            _service.Verify(s => s.InsertOrderInQueue(It.IsAny<Order>()), Times.Never);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task InsertQueuedOrder_HonoursAnApprover_OnlyWhenItIsTheOrdersOwnUser(bool sameUser)
        {
            var enterprises = new Mock<IRepository<Enterprise>>();
            enterprises.Setup(r => r.GetByIdAsync(_enterpriseId)).ReturnsAsync(new Enterprise { Id = _enterpriseId, IsActive = true });
            var controller = Controller(false);
            controller.ControllerContext.HttpContext.RequestServices =
                new ServiceCollection().AddSingleton(enterprises.Object).BuildServiceProvider();

            Guid? approver = Guid.Empty;
            _service.Setup(s => s.CreateAsync(It.IsAny<Order>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<Guid?>()))
                .Callback<Order, bool, bool, string?, Guid?>((_, _, _, _, id) => approver = id)
                .ReturnsAsync((Order order, bool _, bool _, string? _, Guid? _) => order);

            await controller.InsertQueuedOrder(new CreateQueuedOrderRequestDTO
            {
                EnterpriseId = _enterpriseId,
                UserId = _userId,
                CustomerId = Guid.NewGuid(),
                BelowCatalogApprovedByUserId = sameUser ? _userId : Guid.NewGuid(),
                Items = Request().Items
            });

            Assert.Equal(sameUser ? _userId : null, approver);
        }

        private OrderController Controller(bool mayOverride)
        {
            var authorization = new Mock<IAuthorizationService>();
            authorization.Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), It.IsAny<string>()))
                .ReturnsAsync(AuthorizationResult.Failed());
            authorization.Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), RbacPolicies.Orders.OverridePrice))
                .ReturnsAsync(mayOverride ? AuthorizationResult.Success() : AuthorizationResult.Failed());

            return new OrderController(_service.Object, _users.Object, authorization.Object, Mock.Of<IMapper>())
                .WithTenant(_enterpriseId, _userId);
        }

        private static CreateOrderRequestDTO Request() => new()
        {
            CustomerId = Guid.NewGuid(),
            PaymentScheduledDate = DateTime.UtcNow.Date.AddDays(30),
            Items = [new OrderLineItemRequestDTO { ProductId = Guid.NewGuid(), Quantity = 1, Value = 5m }]
        };
    }
}
