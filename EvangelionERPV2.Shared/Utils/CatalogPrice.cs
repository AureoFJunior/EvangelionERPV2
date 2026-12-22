namespace EvangelionERPV2.Shared.Utils
{
    public static class CatalogPrice
    {
        /// <summary>How far a line was charged below the catalog. Each line rounds to the cent first, as the till rounds it.</summary>
        public static decimal Shortfall(decimal catalogPrice, decimal chargedPrice, decimal quantity) =>
            Math.Max(0m, RoundMoney(catalogPrice * quantity) - RoundMoney(chargedPrice * quantity));

        public static decimal RoundMoney(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    }
}
