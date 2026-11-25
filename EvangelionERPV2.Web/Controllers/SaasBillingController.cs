using System.Security.Claims;
using System.Text;
using EvangelionERPV2.StorefrontModule.Application.Services;
using EvangelionERPV2.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EvangelionERPV2.Web.Controllers;

[ApiController]
[Route("api/v1/[controller]/[action]")]
public sealed class SaasBillingController(ISaasBillingService billing) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = "rbac:" + RbacPermissions.Enterprise.Read)]
    public async Task<IActionResult> Overview(CancellationToken cancellationToken)
    {
        if (!TryGetEnterpriseId(out var enterpriseId)) return Unauthorized();
        try { return Ok(await billing.GetOverviewAsync(enterpriseId, cancellationToken)); }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
    }

    [HttpPost]
    [Authorize(Policy = "rbac:" + RbacPermissions.Enterprise.Manage)]
    public async Task<IActionResult> CreateCheckout([FromBody] SaasBillingCheckoutRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetEnterpriseId(out var enterpriseId)) return Unauthorized();
        try { return Ok(await billing.CreateCheckoutAsync(enterpriseId, request.Interval, cancellationToken)); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (SaasBillingConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
    }

    [HttpPost]
    [Authorize(Policy = "rbac:" + RbacPermissions.Enterprise.Manage)]
    public async Task<IActionResult> CreateCardSetupCheckout(CancellationToken cancellationToken)
    {
        if (!TryGetEnterpriseId(out var enterpriseId)) return Unauthorized();
        try { return Ok(await billing.CreateCardSetupCheckoutAsync(enterpriseId, cancellationToken)); }
        catch (SaasBillingConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
    }

    [HttpPut]
    [Authorize(Policy = "rbac:" + RbacPermissions.Enterprise.Manage)]
    public async Task<IActionResult> SetDefaultCard([FromBody] SaasBillingPaymentMethodRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetEnterpriseId(out var enterpriseId)) return Unauthorized();
        try { await billing.SetDefaultPaymentMethodAsync(enterpriseId, request.PaymentMethodId, cancellationToken); return NoContent(); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (SaasBillingConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
    }

    [HttpDelete]
    [Authorize(Policy = "rbac:" + RbacPermissions.Enterprise.Manage)]
    public async Task<IActionResult> RemoveCard([FromQuery] string paymentMethodId, CancellationToken cancellationToken)
    {
        if (!TryGetEnterpriseId(out var enterpriseId)) return Unauthorized();
        try { await billing.RemovePaymentMethodAsync(enterpriseId, paymentMethodId, cancellationToken); return NoContent(); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (SaasBillingConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
    }

    [HttpPut]
    [Authorize(Policy = "rbac:" + RbacPermissions.Enterprise.Manage)]
    public async Task<IActionResult> UpdateCancellation([FromBody] SaasBillingCancellationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetEnterpriseId(out var enterpriseId)) return Unauthorized();
        if (request.CancelAtPeriodEnd is null) return BadRequest(new { message = "CancelAtPeriodEnd is required." });
        try { await billing.UpdateSubscriptionCancellationAsync(enterpriseId, request.CancelAtPeriodEnd.Value, cancellationToken); return NoContent(); }
        catch (SaasBillingConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
    }

    [HttpPost]
    [AllowAnonymous]
    [RequestSizeLimit(1024 * 1024)]
    [Consumes("application/json")]
    public async Task<IActionResult> StripeWebhook(CancellationToken cancellationToken)
    {
        if (!Request.Headers.TryGetValue("Stripe-Signature", out var signature) || string.IsNullOrWhiteSpace(signature)) return BadRequest();
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, false, leaveOpen: true);
        try
        {
            await billing.HandleWebhookAsync(await reader.ReadToEndAsync(cancellationToken), signature.ToString(), cancellationToken);
            return Ok();
        }
        catch (StripeWebhookSignatureException) { return BadRequest(); }
    }

    private bool TryGetEnterpriseId(out Guid enterpriseId) =>
        Guid.TryParse(User.FindFirst(ClaimTypes.GroupSid)?.Value, out enterpriseId) && enterpriseId != Guid.Empty;
}

public sealed record SaasBillingCheckoutRequest(string Interval);
public sealed record SaasBillingPaymentMethodRequest(string PaymentMethodId);
public sealed record SaasBillingCancellationRequest(bool? CancelAtPeriodEnd);
