namespace EvangelionERPV2.Shared.Security
{
    /// <summary>
    /// Claims that mark a token as belonging to a trusted machine caller (the background
    /// workers' self-API service login) rather than an interactive user session. Used to
    /// gate unscoped, all-tenant broadcast endpoints so they cannot be reached by ordinary
    /// tenant admins.
    /// </summary>
    public static class MachineClaims
    {
        public const string ClientType = "client_type";
        public const string SelfApiValue = "self_api";

        public const string TokenScope = "token_scope";

        /// <summary><see cref="Entities.User.TokenVersion"/> when the token was issued. A token without it counts as version 0.</summary>
        public const string TokenVersion = "token_version";

        /// <summary>
        /// Limen's service account. Its endpoints read across tenants and filter on the
        /// listed/published flags instead, so the tenant query filter is off for it.
        /// </summary>
        public const string StorefrontScopeValue = "storefront";
    }
}
