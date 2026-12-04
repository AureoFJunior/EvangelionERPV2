using EvangelionERPV2.Web.Controllers;
using FluentValidation;

namespace EvangelionERPV2.Web.FluentValidator
{
    public sealed class SaasBillingCheckoutRequestValidator : AbstractValidator<SaasBillingCheckoutRequest>
    {
        public SaasBillingCheckoutRequestValidator() =>
            RuleFor(x => x.Interval).NotEmpty().Must(interval => interval is "month" or "year");
    }

    public sealed class SaasBillingPaymentMethodRequestValidator : AbstractValidator<SaasBillingPaymentMethodRequest>
    {
        public SaasBillingPaymentMethodRequestValidator() =>
            RuleFor(x => x.PaymentMethodId).NotEmpty().MaximumLength(255).Must(id => id.StartsWith("pm_", StringComparison.Ordinal));
    }

    public sealed class SaasBillingCancellationRequestValidator : AbstractValidator<SaasBillingCancellationRequest>
    {
        public SaasBillingCancellationRequestValidator() => RuleFor(x => x.CancelAtPeriodEnd).NotNull();
    }
}
