using EvangelionERPV2.Shared.Enums;

namespace EvangelionERPV2.Shared.Utils
{
    public static class CatalogPrice
    {
        /// <summary>The scale's rounding a weighed line may carry without it counting as a discount.</summary>
        public const decimal WeighedRoundingAllowance = 0.01m;

        /// <summary>
        /// How far a line was charged below the catalog. Each line rounds to the cent first, as the till
        /// rounds it. On a weighed line whose catalog total is not a whole number of cents, so it really was
        /// rounded, a gap of up to <see cref="WeighedRoundingAllowance"/> counts as none.
        /// </summary>
        public static decimal Shortfall(decimal catalogPrice, decimal chargedPrice, decimal quantity, bool isWeighed = false)
        {
            var catalogTotal = catalogPrice * quantity;
            var gap = Math.Max(0m, RoundMoney(catalogTotal) - RoundMoney(chargedPrice * quantity));
            var wasRounded = RoundMoney(catalogTotal) != catalogTotal;

            return isWeighed && wasRounded && gap <= WeighedRoundingAllowance ? 0m : gap;
        }

        /// <summary>A product sold by weight: its unit of measure is <see cref="EnumUnitOfMeasure.Kg"/>.</summary>
        public static bool IsWeighed(string? unitOfMeasure) =>
            string.Equals(unitOfMeasure?.Trim(), nameof(EnumUnitOfMeasure.Kg), StringComparison.OrdinalIgnoreCase);

        public static decimal RoundMoney(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    }
}
