using AspNetCoreRateLimit;
using Asp.Versioning;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Options;

namespace EvangelionERPV2.Web.Security
{
    /// <summary>
    /// The per-address limits, counted against the endpoint that will run instead of the URL as typed,
    /// so every spelling routing accepts (<c>v1</c>, <c>v1.0</c>, a trailing slash) shares one counter.
    /// </summary>
    public sealed class EndpointIpRateLimitMiddleware : IpRateLimitMiddleware
    {
        public EndpointIpRateLimitMiddleware(
            RequestDelegate next,
            IProcessingStrategy processingStrategy,
            IOptions<IpRateLimitOptions> options,
            IIpPolicyStore policyStore,
            IRateLimitConfiguration config,
            ILogger<IpRateLimitMiddleware> logger)
            : base(next, processingStrategy, options, policyStore, config, logger)
        {
        }

        public override async Task<ClientRequestIdentity> ResolveIdentityAsync(HttpContext httpContext)
        {
            var identity = await base.ResolveIdentityAsync(httpContext);
            identity.Path = CanonicalPath(httpContext).ToLowerInvariant();
            return identity;
        }

        /// <summary>Literal segments come from the route itself, the version in its short form, and other parameters as sent.</summary>
        internal static string CanonicalPath(HttpContext context)
        {
            var requested = (context.Request.Path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (context.GetEndpoint() is not RouteEndpoint endpoint)
                return "/" + string.Join('/', requested);

            var segments = endpoint.RoutePattern.PathSegments;
            var canonical = requested.Select((value, index) => index < segments.Count ? Canonical(segments[index], value, context) : value);
            return "/" + string.Join('/', canonical);
        }

        private static string Canonical(RoutePatternPathSegment segment, string requested, HttpContext context)
        {
            if (segment.IsSimple && segment.Parts[0] is RoutePatternLiteralPart literal)
                return literal.Content;

            if (segment.Parts.OfType<RoutePatternParameterPart>().FirstOrDefault(part => part.Name == "version") is { } part
                && ApiVersionParser.Default.TryParse(context.Request.RouteValues[part.Name]?.ToString(), out var version))
                return version.MinorVersion is > 0 ? $"v{version.MajorVersion}.{version.MinorVersion}" : $"v{version.MajorVersion}";

            return requested;
        }
    }
}
