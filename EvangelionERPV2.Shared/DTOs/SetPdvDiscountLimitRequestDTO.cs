namespace EvangelionERPV2.Shared.DTOs
{
    /// <summary>Sets the largest discount a cashier may give without a supervisor.</summary>
    public sealed class SetPdvDiscountLimitRequestDTO
    {
        public decimal Percent { get; set; }
    }
}
