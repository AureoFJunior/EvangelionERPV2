namespace EvangelionERPV2.Shared.Exceptions
{
    /// <summary>Failed attempts cannot be counted right now, so the attempt was refused.</summary>
    public sealed class AttemptLimiterUnavailableException : Exception
    {
        public AttemptLimiterUnavailableException(Exception innerException)
            : base("Attempts cannot be counted right now.", innerException)
        {
        }
    }
}
