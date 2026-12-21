namespace EvangelionERPV2.Shared.Enums
{
    /// <summary>What the server concluded about a supervisor approval a till reported.</summary>
    public enum EnumPdvApprovalOutcome
    {
        /// <summary>No usable proof, or not tested. Never to be shown as approved by the named supervisor.</summary>
        Unverified = 0,

        Approved = 1,

        /// <summary>The PIN was tested and did not match.</summary>
        PinRefused = 2
    }
}
