using System.Security.Claims;
using System.Text;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Interface;
using EvangelionERPV2.StorefrontModule.Application.Services;
using EvangelionERPV2.Web.Controllers;
using EvangelionERPV2.Web.FluentValidator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace EvangelionERPV2.Test.Security
{
    /// <summary>The Stripe-facing controllers: status mapping, no internal error text in 503s, and webhook signature handling.</summary>
    public class StripeControllerTests
    {
        private static readonly Guid Enterprise = Guid.NewGuid();

        private static T WithContext<T>(T controller, Guid? enterpriseId = null, string? body = null, string? signature = null) where T : ControllerBase
        {
            var http = new DefaultHttpContext();
            if (enterpriseId is { } id)
                http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.GroupSid, id.ToString())], "test"));
            if (body is not null)
                http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            if (signature is not null)
                http.Request.Headers["Stripe-Signature"] = signature;
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            return controller;
        }

        private static SaasBillingController Billing(Mock<ISaasBillingService> billing, Guid? enterpriseId = null, string? body = null, string? signature = null) =>
            WithContext(new SaasBillingController(billing.Object), enterpriseId ?? Enterprise, body, signature);

        [Fact]
        public async Task SaasBilling_ReturnsAGeneric503_WithoutTheInternalReason()
        {
            var billing = new Mock<ISaasBillingService>();
            billing.Setup(s => s.GetOverviewAsync(Enterprise, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Secret sk_test_name is not configured in KMS"));

            var result = Assert.IsType<ObjectResult>(await Billing(billing).Overview(CancellationToken.None));

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
            var message = result.Value!.GetType().GetProperty("message")!.GetValue(result.Value) as string;
            Assert.Equal("Billing is temporarily unavailable.", message);
        }

        [Fact]
        public async Task SaasBilling_MapsServiceOutcomesToStatusCodes()
        {
            var billing = new Mock<ISaasBillingService>();
            billing.Setup(s => s.GetOverviewAsync(Enterprise, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SaasBillingOverview(true, "active", "month", null, false, [], 9900, 99000));
            billing.Setup(s => s.CreateCheckoutAsync(Enterprise, "week", It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("Choose monthly or annual billing."));
            billing.Setup(s => s.CreateCheckoutAsync(Enterprise, "month", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SaasBillingConflictException("This enterprise already has an ongoing subscription."));
            billing.Setup(s => s.CreateCheckoutAsync(Enterprise, "year", It.IsAny<CancellationToken>())).ReturnsAsync(new SaasBillingCheckout("cs_secret", "pk_test_saas"));
            billing.Setup(s => s.CreateCardSetupCheckoutAsync(Enterprise, It.IsAny<CancellationToken>())).ReturnsAsync(new SaasBillingCheckout("cs_setup", "pk_test_saas"));
            billing.Setup(s => s.RemovePaymentMethodAsync(Enterprise, "pm_last", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SaasBillingConflictException("Add another card before removing the last card from an active subscription."));
            var controller = Billing(billing);

            Assert.IsType<OkObjectResult>(await controller.Overview(CancellationToken.None));
            Assert.IsType<BadRequestObjectResult>(await controller.CreateCheckout(new SaasBillingCheckoutRequest("week"), CancellationToken.None));
            Assert.IsType<ConflictObjectResult>(await controller.CreateCheckout(new SaasBillingCheckoutRequest("month"), CancellationToken.None));
            var created = Assert.IsType<OkObjectResult>(await controller.CreateCheckout(new SaasBillingCheckoutRequest("year"), CancellationToken.None));
            Assert.Equal(new SaasBillingCheckout("cs_secret", "pk_test_saas"), created.Value);
            Assert.IsType<OkObjectResult>(await controller.CreateCardSetupCheckout(CancellationToken.None));
            Assert.IsType<NoContentResult>(await controller.SetDefaultCard(new SaasBillingPaymentMethodRequest("pm_a"), CancellationToken.None));
            Assert.IsType<ConflictObjectResult>(await controller.RemoveCard("pm_last", CancellationToken.None));
            Assert.IsType<BadRequestObjectResult>(await controller.UpdateCancellation(new SaasBillingCancellationRequest(null), CancellationToken.None));
            Assert.IsType<NoContentResult>(await controller.UpdateCancellation(new SaasBillingCancellationRequest(true), CancellationToken.None));
            billing.Verify(s => s.UpdateSubscriptionCancellationAsync(Enterprise, true, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task SaasBilling_RefusesACallerWithoutAnEnterprise()
        {
            var billing = new Mock<ISaasBillingService>(MockBehavior.Strict);
            var controller = WithContext(new SaasBillingController(billing.Object));

            Assert.IsType<UnauthorizedResult>(await controller.Overview(CancellationToken.None));
            Assert.IsType<UnauthorizedResult>(await controller.RemoveCard("pm_a", CancellationToken.None));
        }

        [Fact]
        public async Task Webhooks_RequireASignature_AndAnswer400ForABadOne()
        {
            var billing = new Mock<ISaasBillingService>();
            billing.Setup(s => s.HandleWebhookAsync("{}", "forged", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new StripeWebhookSignatureException("Invalid Stripe signature."));
            var checkout = new Mock<IStorefrontCheckoutService>();
            checkout.Setup(s => s.HandleStripeWebhookAsync("{}", "forged", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new StripeWebhookSignatureException("Invalid Stripe signature."));

            Assert.IsType<BadRequestResult>(await Billing(billing, body: "{}").StripeWebhook(CancellationToken.None));
            Assert.IsType<BadRequestResult>(await Billing(billing, body: "{}", signature: "forged").StripeWebhook(CancellationToken.None));
            Assert.IsType<OkResult>(await Billing(billing, body: "{}", signature: "good").StripeWebhook(CancellationToken.None));
            Assert.IsType<BadRequestResult>(await WithContext(new StorefrontPaymentsController(checkout.Object), body: "{}").StripeWebhook(CancellationToken.None));
            Assert.IsType<BadRequestResult>(await WithContext(new StorefrontPaymentsController(checkout.Object), body: "{}", signature: "forged").StripeWebhook(CancellationToken.None));
            Assert.IsType<OkResult>(await WithContext(new StorefrontPaymentsController(checkout.Object), body: "{}", signature: "good").StripeWebhook(CancellationToken.None));
            billing.Verify(s => s.HandleWebhookAsync("{}", "good", It.IsAny<CancellationToken>()), Times.Once);
            checkout.Verify(s => s.HandleStripeWebhookAsync("{}", "good", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task SavedCards_MapServiceOutcomesToStatusCodes()
        {
            var shopper = Guid.NewGuid();
            var methods = new Mock<IStorefrontPaymentMethodService>();
            var disabled = new StorefrontPaymentSetupRequestDTO(shopper, Guid.NewGuid(), null, true);
            var noConsent = disabled with { RequestId = Guid.NewGuid(), Consent = false };
            var reused = disabled with { RequestId = Guid.NewGuid() };
            var fresh = disabled with { RequestId = Guid.NewGuid() };
            methods.Setup(s => s.ListAsync(shopper, It.IsAny<CancellationToken>())).ReturnsAsync(new StorefrontPaymentMethodsDTO(true, []));
            methods.Setup(s => s.SetupAsync(disabled, It.IsAny<CancellationToken>())).ReturnsAsync((StorefrontPaymentSetupDTO?)null);
            methods.Setup(s => s.SetupAsync(noConsent, It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("consent"));
            methods.Setup(s => s.SetupAsync(reused, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("used"));
            methods.Setup(s => s.SetupAsync(fresh, It.IsAny<CancellationToken>())).ReturnsAsync(new StorefrontPaymentSetupDTO("seti_1", "seti_secret", "pk_test"));
            methods.Setup(s => s.ConfirmAsync(It.Is<StorefrontPaymentConfirmRequestDTO>(r => r.SetupIntentId == "seti_unpaid"), It.IsAny<CancellationToken>()))
                .ReturnsAsync((StorefrontPaymentMethodDTO?)null);
            methods.Setup(s => s.ConfirmAsync(It.Is<StorefrontPaymentConfirmRequestDTO>(r => r.SetupIntentId == "seti_race"), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("retry"));
            methods.Setup(s => s.ConfirmAsync(It.Is<StorefrontPaymentConfirmRequestDTO>(r => r.SetupIntentId == "seti_1"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StorefrontPaymentMethodDTO(Guid.NewGuid(), "visa", "4242", 12, 2030, "Visa ···· 4242", true, DateTime.UtcNow));
            methods.Setup(s => s.RemoveAsync(shopper, It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var controller = WithContext(new StorefrontPaymentMethodsController(methods.Object));

            Assert.IsType<OkObjectResult>((await controller.List(shopper, CancellationToken.None)).Result);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable,
                Assert.IsType<StatusCodeResult>((await controller.Setup(disabled, CancellationToken.None)).Result).StatusCode);
            Assert.IsType<BadRequestResult>((await controller.Setup(noConsent, CancellationToken.None)).Result);
            Assert.IsType<ConflictResult>((await controller.Setup(reused, CancellationToken.None)).Result);
            Assert.IsType<OkObjectResult>((await controller.Setup(fresh, CancellationToken.None)).Result);
            Assert.IsType<ConflictResult>((await controller.Confirm(new(shopper, "seti_unpaid"), CancellationToken.None)).Result);
            Assert.IsType<ConflictResult>((await controller.Confirm(new(shopper, "seti_race"), CancellationToken.None)).Result);
            Assert.IsType<OkObjectResult>((await controller.Confirm(new(shopper, "seti_1"), CancellationToken.None)).Result);
            Assert.IsType<NotFoundResult>(await controller.SetDefault(shopper, Guid.NewGuid(), CancellationToken.None));
            Assert.IsType<NoContentResult>(await controller.Remove(shopper, Guid.NewGuid(), CancellationToken.None));
        }

        [Theory]
        [InlineData("month", true)]
        [InlineData("year", true)]
        [InlineData("week", false)]
        [InlineData("", false)]
        public void CheckoutRequest_AcceptsOnlyMonthOrYear(string interval, bool valid) =>
            Assert.Equal(valid, new SaasBillingCheckoutRequestValidator().Validate(new SaasBillingCheckoutRequest(interval)).IsValid);

        [Theory]
        [InlineData("pm_123", true)]
        [InlineData("card_123", false)]
        [InlineData("", false)]
        public void PaymentMethodRequest_AcceptsOnlyAPaymentMethodId(string id, bool valid) =>
            Assert.Equal(valid, new SaasBillingPaymentMethodRequestValidator().Validate(new SaasBillingPaymentMethodRequest(id)).IsValid);

        [Fact]
        public void CancellationRequest_RequiresAnExplicitChoice()
        {
            Assert.False(new SaasBillingCancellationRequestValidator().Validate(new SaasBillingCancellationRequest(null)).IsValid);
            Assert.True(new SaasBillingCancellationRequestValidator().Validate(new SaasBillingCancellationRequest(false)).IsValid);
        }
    }
}
