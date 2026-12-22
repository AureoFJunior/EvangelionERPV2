namespace EvangelionERPV2.Shared.Exceptions
{
    /// <summary>
    /// An order priced below the catalog by someone who may not authorize it.
    /// </summary>
    public class PriceBelowCatalogException : Exception
    {
        public PriceBelowCatalogException(string message) : base(message)
        {
        }
    }
}
