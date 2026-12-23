using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using EvangelionERPV2.Web.Security;
using Microsoft.AspNetCore.Authorization;
using AutoMapper;
using Serilog;
using EvangelionERPV2.OrderModule.Application.Interface;
using EvangelionERPV2.EmailModule.Application.Interface;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.DTOs;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Utils;
using System.Linq;
using System.Security.Claims;

namespace EvangelionERPV2.Web.Controllers
{
    [Authorize]
    [Route("api/v{version:apiVersion}/[controller]/[action]")]
    [ApiVersion("1.0")]
    public class OrderController : Controller
    {
        private const int MaxOrderRequestBodySizeInBytes = 1 * 1024 * 1024;
        private const int MaxRefundReasonLength = 500;
        private const int MaxPageSize = 200;

        private readonly IOrderService<Order> _orderService;
        private readonly IRepository<User> _userRepository;
        private readonly IAuthorizationService _authorizationService;
        private readonly IMapper _mapper;

        private bool? _canReadCost;

        public OrderController(IOrderService<Order> orderService,
            IRepository<User> userRepository,
            IAuthorizationService authorizationService,
            IMapper mapper)
        {
            _orderService = orderService;
            _userRepository = userRepository;
            _authorizationService = authorizationService;
            _mapper = mapper;
        }

        /// <summary>
        /// Return all the orders (also works with pagination).
        /// </summary>
        /// <param name="pageNumber">Number of the current page</param>
        /// <param name="pageSize">Size of the desired page</param>
        /// <returns></returns>
        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Read)]
        [HttpGet("{pageNumber?}/{pageSize?}")]
        [ProducesResponseType(typeof(IEnumerable<OrderDTO>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> GetOrders(int? pageNumber = null, int? pageSize = null)
        {
            try
            {
                if (!ModelState.IsValid) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                if (!await HasActiveTenantMembershipAsync(TryGetUserId(), enterpriseId))
                    return Unauthorized();

                var (normalizedPageNumber, normalizedPageSize) = PaginationExtensions.NormalizePagination(pageNumber, pageSize, MaxPageSize);
                IEnumerable<Order> orders = await _orderService.GetByEnterpriseIdAsync(
                    enterpriseId,
                    normalizedPageNumber,
                    normalizedPageSize);
                if (!orders.Any())
                    return NoContent();

                IEnumerable<OrderDTO> orderDTO = await ToOrderDtosAsync(orders);
                return Ok(orderDTO);
            }
            catch (NotFoundDatabaseException exnf)
            {
                Log.Logger.Debug("Orders not found. ErrorType={ErrorType}", exnf.GetType().Name);
                return NoContent();
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Return all the orders that matches the filter (also works with pagination).
        /// </summary>
        /// <param name="descending">Order by type.</param>
        /// <param name="pageNumber">Number of the current page</param>
        /// <param name="pageSize">Size of the desired page</param>
        /// <param name="order">Object used to filter data.</param>
        /// <returns></returns>
        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Read)]
        [HttpPost("{descending}/{pageNumber?}/{pageSize?}")]
        [RequestSizeLimit(MaxOrderRequestBodySizeInBytes)]
        [ProducesResponseType(typeof(IEnumerable<OrderDTO>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> GetOrdersByFilter([FromBody] OrderFilterRequestDTO? filter, bool descending, int? pageNumber = null, int? pageSize = null)
        {
            try
            {
                if (!ModelState.IsValid)
                    return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);

                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                if (!await HasActiveTenantMembershipAsync(TryGetUserId(), enterpriseId))
                    return Unauthorized();

                filter ??= new OrderFilterRequestDTO();

                var (normalizedPageNumber, normalizedPageSize) = PaginationExtensions.NormalizePagination(pageNumber, pageSize, MaxPageSize);

                var orders = (await _orderService.GetByFilterAsync(
                    enterpriseId,
                    filter,
                    descending,
                    normalizedPageNumber,
                    normalizedPageSize)).ToList();

                if (!orders.Any())
                    return NoContent();

                IEnumerable<OrderDTO> orderDTO = await ToOrderDtosAsync(orders);
                return Ok(orderDTO);
            }
            catch (NotFoundDatabaseException exnf)
            {
                Log.Logger.Debug("Orders not found. ErrorType={ErrorType}", exnf.GetType().Name);
                return NoContent();
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Get a order.
        /// </summary>
        /// <param name="id">Id of the order</param>
        /// <returns>The order that match with the id parameter.</returns>
        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Read)]
        [HttpGet("{id}")]
        [ProducesResponseType(typeof(OrderDTO), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> GetOrder(Guid id)
        {
            try
            {
                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                if (!await HasActiveTenantMembershipAsync(TryGetUserId(), enterpriseId))
                    return Unauthorized();

                Order? order = await _orderService.GetByIdAsync(id, enterpriseId);
                if (order == null)
                    return NoContent();

                OrderDTO orderDTO = await ToOrderDtoAsync(order);
                return Ok(orderDTO);
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Add a new order in the queue
        /// </summary>
        /// <param name="order">Order to be added</param>
        /// <returns>The added order</returns>
        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Create)]
        [HttpPost]
        [RequestSizeLimit(MaxOrderRequestBodySizeInBytes)]
        [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<IActionResult> AddOrder([FromBody] CreateOrderRequestDTO request)
        {
            try
            {
                if (!ModelState.IsValid || request == null) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                var userId = TryGetUserId();
                if (!await HasActiveTenantMembershipAsync(userId, enterpriseId))
                    return Unauthorized();

                var order = MapCreateRequestToOrder(request, enterpriseId, userId);
                await _orderService.AssertCatalogPricesAsync(order, await BelowCatalogApproverAsync(userId));
                await _orderService.InsertOrderInQueue(order);
                return Ok("Order enqueued successfully");
            }
            catch (InsertDatabaseException ex)
            {
                Log.Logger.Error("Invalid order payload. ErrorType={ErrorType}", ex.GetType().Name);
                return BadRequest(GetSafeInsertErrorMessage(ex));
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Add a new order
        /// </summary>
        /// <param name="order">Order to be added</param>
        /// <returns>The added order</returns>
        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Create)]
        [HttpPost]
        [RequestSizeLimit(MaxOrderRequestBodySizeInBytes)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> InsertOrder([FromBody] CreateOrderRequestDTO request)
        {
            try
            {
                if (!ModelState.IsValid || request == null) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                var userId = TryGetUserId();
                if (!await HasActiveTenantMembershipAsync(userId, enterpriseId))
                    return Unauthorized();

                var order = MapCreateRequestToOrder(request, enterpriseId, userId);
                await _orderService.CreateAsync(order, await CanOverrideCreditLimitAsync(),
                    belowCatalogApproverId: await BelowCatalogApproverAsync(userId));
                return Ok("Order created successfully");
            }
            catch (InsertDatabaseException ex)
            {
                Log.Logger.Error("Invalid order payload. ErrorType={ErrorType}", ex.GetType().Name);
                return BadRequest(GetSafeInsertErrorMessage(ex));
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Persist an order that was previously enqueued by <see cref="AddOrder"/>.
        /// The order worker authenticates as the self-API machine user, so the tenant and
        /// user captured at enqueue time travel in the payload and are validated here
        /// instead of being derived from the caller's token (which would re-scope the
        /// order to the service account's tenant). Restricted to the machine policy so
        /// interactive users cannot create orders for another tenant.
        /// </summary>
        /// <param name="request">Queued order with its original tenant context</param>
        /// <returns>Confirmation the order was created</returns>
        [Authorize(Policy = RbacPolicies.Machine.SelfApiWorker)]
        [HttpPost]
        [RequestSizeLimit(MaxOrderRequestBodySizeInBytes)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> InsertQueuedOrder([FromBody] CreateQueuedOrderRequestDTO request)
        {
            try
            {
                if (!ModelState.IsValid || request == null) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
                if (request.EnterpriseId == Guid.Empty || request.UserId == Guid.Empty)
                    return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);

                if (!await HasActiveTenantMembershipAsync(request.UserId, request.EnterpriseId))
                    return BadRequest("Queued order tenant context is invalid.");
                if (!await IsActiveEnterpriseAsync(request.EnterpriseId))
                    return BadRequest("Queued order tenant context is invalid.");

                var createRequest = new CreateOrderRequestDTO
                {
                    CustomerId = request.CustomerId,
                    PaymentScheduledDate = request.PaymentScheduledDate,
                    Status = request.Status,
                    Items = request.Items
                };

                var order = MapCreateRequestToOrder(createRequest, request.EnterpriseId, request.UserId);
                var belowCatalogApprover = request.BelowCatalogApprovedByUserId == request.UserId ? request.BelowCatalogApprovedByUserId : null;
                await _orderService.CreateAsync(order, messageId: request.MessageId, belowCatalogApproverId: belowCatalogApprover);
                return Ok("Order created successfully");
            }
            catch (DuplicateMessageException ex)
            {
                Log.Logger.Information("Queued order already processed. MessageId={MessageId}", ex.MessageId);
                return Ok("Order already processed");
            }
            catch (InsertDatabaseException ex)
            {
                Log.Logger.Error("Invalid queued order payload. ErrorType={ErrorType}", ex.GetType().Name);
                return BadRequest(GetSafeInsertErrorMessage(ex));
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Update an order
        /// </summary>
        /// <param name="order">Order to be updated</param>
        /// <returns>The updated order</returns>
        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Update)]
        [HttpPut]
        [RequestSizeLimit(MaxOrderRequestBodySizeInBytes)]
        [ProducesResponseType(typeof(OrderDTO), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> UpdateOrder([FromBody] UpdateOrderRequestDTO request)
        {
            try
            {
                if (!ModelState.IsValid || request == null) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                var order = MapUpdateRequestToOrder(request);
                var before = await _orderService.GetByIdAsync(request.Id, enterpriseId);

                var updateResult = _orderService.UpdateWithShipmentClaim(order, enterpriseId);
                Order updatedOrder = updateResult.Order;

                if (updatedOrder == null)
                    return NoContent();

                if (updateResult.ShipmentTransitionClaimed || updateResult.TrackingCorrectionClaimed)
                    await QueueShipmentEmailAsync(before, updatedOrder, enterpriseId);

                return Ok(await ToOrderDtoAsync(updatedOrder));
            }
            catch (InsertDatabaseException ex)
            {
                Log.Logger.Error("Invalid order update. ErrorType={ErrorType}", ex.GetType().Name);
                return BadRequest(GetSafeInsertErrorMessage(ex));
            }
            catch (NotFoundDatabaseException exnf)
            {
                Log.Logger.Debug("Orders not found. ErrorType={ErrorType}", exnf.GetType().Name);
                return NoContent();
            }
            catch (Exception)
            {
                throw;
            }
        }

        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Refund)]
        [HttpPost("{id}")]
        [RequestSizeLimit(MaxOrderRequestBodySizeInBytes)]
        [ProducesResponseType(typeof(OrderDTO), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> RefundOrder(Guid id, [FromBody] RefundRequestDTO request)
        {
            try
            {
                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                var reason = request?.Reason ?? string.Empty;
                if (reason.Length > MaxRefundReasonLength)
                    return BadRequest($"Reason must be {MaxRefundReasonLength} characters or fewer.");

                var refundedOrder = await _orderService.RefundAsync(id, enterpriseId, reason);
                return Ok(await ToOrderDtoAsync(refundedOrder));
            }
            catch (InsertDatabaseException ex)
            {
                Log.Logger.Error("Invalid refund action for order. ErrorType={ErrorType}", ex.GetType().Name);
                return BadRequest(GetSafeInsertErrorMessage(ex));
            }
            catch (NotFoundDatabaseException ex)
            {
                Log.Logger.Debug("Order not found for refund. ErrorType={ErrorType}", ex.GetType().Name);
                return NoContent();
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// Delete an order (soft delete)
        /// </summary>
        /// <param name="id">Order's Id</param>
        /// <returns>The deleted order</returns>
        [Authorize(Policy = "rbac:" + RbacPermissions.Orders.Delete)]
        [HttpDelete]
        [ProducesResponseType(typeof(OrderDTO), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> DeleteOrder(Guid id)
        {
            try
            {
                if (!ModelState.IsValid) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
                if (!TryGetEnterpriseId(out var enterpriseId))
                    return Unauthorized();
                Order order = _orderService.Delete(id, enterpriseId);
                if (order == null)
                    return NoContent();

                return Ok(await ToOrderDtoAsync(order));
            }
            catch (InsertDatabaseException ex)
            {
                Log.Logger.Error("Invalid order delete. ErrorType={ErrorType}", ex.GetType().Name);
                return BadRequest(GetSafeInsertErrorMessage(ex));
            }
            catch (NotFoundDatabaseException exnf)
            {
                Log.Logger.Debug("Orders not found. ErrorType={ErrorType}", exnf.GetType().Name);
                return NoContent();
            }
            catch (Exception)
            {
                throw;
            }
        }

        private async Task<bool> CanOverrideCreditLimitAsync()
        {
            var result = await _authorizationService.AuthorizeAsync(
                User, RbacPolicies.Customers.CreditOverride);

            return result.Succeeded;
        }

        private async Task<Guid?> BelowCatalogApproverAsync(Guid? userId) =>
            (await _authorizationService.AuthorizeAsync(User, RbacPolicies.Orders.OverridePrice)).Succeeded ? userId : null;

        private bool TryGetEnterpriseId(out Guid enterpriseId)
        {
            var claimValue = User.FindFirst(ClaimTypes.GroupSid)?.Value;
            return Guid.TryParse(claimValue, out enterpriseId) && enterpriseId != Guid.Empty;
        }

        private Guid? TryGetUserId()
        {
            var claimValue = User.FindFirst(ClaimTypes.Sid)?.Value
                             ?? User.FindFirst("uid")?.Value;

            if (Guid.TryParse(claimValue, out var userId) && userId != Guid.Empty)
                return userId;

            return null;
        }

        private async Task<bool> HasActiveTenantMembershipAsync(Guid? userId, Guid enterpriseId)
        {
            if (!userId.HasValue || enterpriseId == Guid.Empty)
                return false;

            var user = await _userRepository.GetByIdAsync(userId.Value);
            return user != null && user.IsActive == true && user.EnterpriseId == enterpriseId;
        }

        /// <summary>
        /// Tells the customer of a non-Limen order that it shipped, through the store's own SMTP via
        /// Worker.Email. Limen shoppers hear from Storefront.Api instead. Never fails the update.
        /// </summary>
        private async Task QueueShipmentEmailAsync(Order? before, Order after, Guid enterpriseId)
        {
            if (before == null
                || before.Channel == (int)EnumOrderChannel.Storefront
                || !OrderShipmentNotice.ShouldNotify(before, after.Status, after.TrackingCode, after.TrackingUrl))
                return;

            try
            {
                var services = HttpContext?.RequestServices;
                var emailService = services?.GetService(typeof(IEmailService<EmailStructure>)) as IEmailService<EmailStructure>;
                var customerRepository = services?.GetService(typeof(IRepository<Customer>)) as IRepository<Customer>;
                var enterpriseRepository = services?.GetService(typeof(IRepository<Enterprise>)) as IRepository<Enterprise>;
                var customerId = after.CustomerId ?? before.CustomerId;
                if (emailService == null || customerRepository == null || enterpriseRepository == null || customerId is not { } id)
                    return;

                var customer = await customerRepository.GetByIdAsync(id);
                if (customer == null || customer.EnterpriseId != enterpriseId || string.IsNullOrWhiteSpace(customer.Email))
                    return;

                var enterprise = await enterpriseRepository.GetByIdAsync(enterpriseId) ?? new Enterprise { Id = enterpriseId };
                await emailService.SendManualEmail(OrderShipmentNotice.BuildEmail(after, customer, enterprise.Name), enterprise);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("Shipment e-mail for order [{OrderId}] was not queued. ErrorType={ErrorType}", after.Id, ex.GetType().Name);
            }
        }

        private async Task<bool> IsActiveEnterpriseAsync(Guid enterpriseId)
        {
            var enterpriseRepository = HttpContext?.RequestServices?.GetService(typeof(IRepository<Enterprise>))
                as IRepository<Enterprise>;
            if (enterpriseRepository == null)
                return false;

            try
            {
                var enterprise = await enterpriseRepository.GetByIdAsync(enterpriseId);
                return enterprise != null && enterprise.IsActive == true;
            }
            catch (NotFoundDatabaseException)
            {
                return false;
            }
        }

        private static Order MapCreateRequestToOrder(CreateOrderRequestDTO request, Guid enterpriseId, Guid? userId)
        {
            var orderedProducts = (request.Items ?? Enumerable.Empty<OrderLineItemRequestDTO>())
                .Select(item => new OrderedProduct
                {
                    ProductId = item.ProductId,
                    Quantity = item.Quantity,
                    Value = item.Value,
                    IsActive = true
                })
                .ToList();

            return new Order
            {
                EnterpriseId = enterpriseId,
                CustomerId = request.CustomerId,
                UserId = userId,
                PaymentScheduledDate = request.PaymentScheduledDate,
                Status = request.Status,
                OrderedProduct = orderedProducts
            };
        }

        private static Order MapUpdateRequestToOrder(UpdateOrderRequestDTO request)
        {
            var order = new Order
            {
                Id = request.Id,
                CustomerId = request.CustomerId,
                PaymentScheduledDate = request.PaymentScheduledDate ?? default,
                Status = request.Status,
                Payday = request.Payday,
                TrackingCode = request.TrackingCode,
                TrackingUrl = request.TrackingUrl
            };

            return order;
        }

        private static string GetSafeInsertErrorMessage(InsertDatabaseException ex)
        {
            if (ex.InnerException != null)
                return "An internal error occurred. Please try again later.";

            var message = ex.Message?.Trim() ?? string.Empty;

            if (string.Equals(message, "Refund reason is required.", StringComparison.OrdinalIgnoreCase))
                return "Refund reason is required.";

            if (string.Equals(message, "Orders with status Finished or Refund cannot be edited.", StringComparison.OrdinalIgnoreCase))
                return "Orders with status Finished or Refund cannot be edited.";

            if (string.Equals(message, "Order has no items to refund.", StringComparison.OrdinalIgnoreCase))
                return "Order has no items to refund.";

            if (string.Equals(message, "Some products for this order were not found in the inventory.", StringComparison.OrdinalIgnoreCase))
                return "Some products for this order were not found in the inventory.";

            if (message.StartsWith("Insufficient stock for product [", StringComparison.OrdinalIgnoreCase) &&
                message.EndsWith("].", StringComparison.OrdinalIgnoreCase))
            {
                return "Insufficient stock for one or more products in this order.";
            }

            if (message.StartsWith("Product [", StringComparison.OrdinalIgnoreCase) &&
                message.EndsWith("] was not found.", StringComparison.OrdinalIgnoreCase))
            {
                return "A product for this order was not found.";
            }

            return "An internal error occurred. Please try again later.";
        }

        /// <summary>
        /// Whether this caller may see what the order's goods cost, and therefore its margin.
        /// Manager tier and above — the same products.cost.read gate ProductController applies.
        /// </summary>
        private async Task<bool> CanReadCostAsync()
        {
            _canReadCost ??= (await _authorizationService.AuthorizeAsync(User, RbacPolicies.Products.ReadCost)).Succeeded;
            return _canReadCost.Value;
        }

        /// <summary>
        /// The single funnel from Order to OrderDTO. Cost and margin are withheld here rather than
        /// never mapped, so no read on this controller can leak them by forgetting; the per-line
        /// UnitCost they are derived from is [JsonIgnore]d on the entity itself.
        /// </summary>
        private async Task<OrderDTO> ToOrderDtoAsync(Order order)
        {
            var dto = _mapper.Map<OrderDTO>(order);
            if (!await CanReadCostAsync())
                StripCost(dto);

            return dto;
        }

        private async Task<IEnumerable<OrderDTO>> ToOrderDtosAsync(IEnumerable<Order> orders)
        {
            var dtos = _mapper.Map<IEnumerable<OrderDTO>>(orders).ToList();
            if (await CanReadCostAsync())
                return dtos;

            foreach (var dto in dtos)
                StripCost(dto);

            return dtos;
        }

        private static void StripCost(OrderDTO dto)
        {
            dto.TotalCost = null;
            dto.MarginAmount = null;
            dto.MarginPercent = null;
        }
    }
}
