using System.Text;
using EvangelionERPV2.StorefrontModule.Application.Interface;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EvangelionERPV2.Web.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/v1/[controller]/[action]")]
public sealed class StorefrontPaymentsController(IStorefrontCheckoutService checkout) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(1024 * 1024)]
    [Consumes("application/json")]
    public async Task<IActionResult> StripeWebhook(CancellationToken cancellationToken)
    {
        if (!Request.Headers.TryGetValue("Stripe-Signature", out var signature) || string.IsNullOrWhiteSpace(signature))
            return BadRequest();
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var payload = await reader.ReadToEndAsync(cancellationToken);
        try
        {
            await checkout.HandleStripeWebhookAsync(payload, signature.ToString(), cancellationToken);
            return Ok();
        }
        catch (StripeWebhookSignatureException)
        {
            return BadRequest();
        }
    }
}
