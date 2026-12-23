using Asp.Versioning;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Interface;
using EvangelionERPV2.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EvangelionERPV2.Web.Controllers;

[Authorize]
[Route("api/v{version:apiVersion}/Storefront/PaymentMethods/[action]")]
[ApiVersion("1.0")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class StorefrontPaymentMethodsController(IStorefrontPaymentMethodService methods) : ControllerBase
{
    [HttpGet("{shopperId:guid}")]
    [Authorize(Policy = "rbac:" + RbacPermissions.Storefront.Checkout)]
    public async Task<ActionResult<StorefrontPaymentMethodsDTO>> List(Guid shopperId, CancellationToken cancellationToken) =>
        Ok(await methods.ListAsync(shopperId, cancellationToken));

    [HttpPost]
    [Authorize(Policy = "rbac:" + RbacPermissions.Storefront.Checkout)]
    [RequestSizeLimit(8 * 1024)]
    public async Task<ActionResult<StorefrontPaymentSetupDTO>> Setup(
        [FromBody] StorefrontPaymentSetupRequestDTO request, CancellationToken cancellationToken)
    {
        if (request is null || !ModelState.IsValid) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
        try
        {
            var setup = await methods.SetupAsync(request, cancellationToken);
            return setup is null ? StatusCode(StatusCodes.Status503ServiceUnavailable) : Ok(setup);
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }
        catch (InvalidOperationException)
        {
            return Conflict();
        }
    }

    [HttpPost]
    [Authorize(Policy = "rbac:" + RbacPermissions.Storefront.Checkout)]
    [RequestSizeLimit(8 * 1024)]
    public async Task<ActionResult<StorefrontPaymentMethodDTO>> Confirm(
        [FromBody] StorefrontPaymentConfirmRequestDTO request, CancellationToken cancellationToken)
    {
        if (request is null || !ModelState.IsValid) return BadRequest(ControllerResponseSanitizer.InvalidRequestPayloadMessage);
        try
        {
            return await methods.ConfirmAsync(request, cancellationToken) is { } method ? Ok(method) : Conflict();
        }
        catch (InvalidOperationException)
        {
            return Conflict();
        }
    }

    [HttpPost("{shopperId:guid}/{id:guid}")]
    [Authorize(Policy = "rbac:" + RbacPermissions.Storefront.Checkout)]
    public async Task<IActionResult> SetDefault(Guid shopperId, Guid id, CancellationToken cancellationToken) =>
        await methods.SetDefaultAsync(shopperId, id, cancellationToken) ? NoContent() : NotFound();

    [HttpDelete("{shopperId:guid}/{id:guid}")]
    [Authorize(Policy = "rbac:" + RbacPermissions.Storefront.Checkout)]
    public async Task<IActionResult> Remove(Guid shopperId, Guid id, CancellationToken cancellationToken) =>
        await methods.RemoveAsync(shopperId, id, cancellationToken) ? NoContent() : NotFound();
}
