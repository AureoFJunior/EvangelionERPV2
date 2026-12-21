using System.Security.Claims;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Security;
using Microsoft.AspNetCore.Authorization;

namespace EvangelionERPV2.Web.Security
{
    public sealed class ActiveTenantEnforcementMiddleware
    {
        private readonly RequestDelegate _next;

        public ActiveTenantEnforcementMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(
            HttpContext context,
            IRepository<User> userRepository,
            IRepository<Enterprise> enterpriseRepository)
        {
            var endpoint = context.GetEndpoint();
            var allowsAnonymous = endpoint?.Metadata?.GetMetadata<IAllowAnonymous>() != null;
            var isAuthenticated = context.User?.Identity?.IsAuthenticated == true;

            if (!isAuthenticated || allowsAnonymous)
            {
                await _next(context);
                return;
            }

            var userId = ResolveUserId(context.User!);
            var enterpriseId = ResolveEnterpriseId(context.User!);
            if (!userId.HasValue || !enterpriseId.HasValue)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            User? user;
            Enterprise? enterprise;
            try
            {
                user = await userRepository.GetByIdAsync(userId.Value);
                enterprise = user == null ? null : await enterpriseRepository.GetByIdAsync(enterpriseId.Value);
            }
            catch (NotFoundDatabaseException)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (user == null || user.IsActive != true || user.EnterpriseId != enterpriseId.Value
                || ResolveTokenVersion(context.User!) != user.TokenVersion)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (enterprise == null || enterprise.IsActive != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (PdvTokenScope.IsPdvScoped(context.User) && !await IsTerminalEnrolledAsync(context, enterpriseId.Value))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await _next(context);
        }

        private static async Task<bool> IsTerminalEnrolledAsync(HttpContext context, Guid enterpriseId)
        {
            if (PdvTokenScope.TerminalRowId(context.User) is not { } terminalId)
                return false;

            try
            {
                var terminal = await context.RequestServices
                    .GetRequiredService<IRepository<PdvTerminal>>()
                    .GetByIdAsync(terminalId);

                return terminal != null && !terminal.IsRevoked && terminal.EnterpriseId == enterpriseId;
            }
            catch (NotFoundDatabaseException)
            {
                return false;
            }
        }

        private static int ResolveTokenVersion(ClaimsPrincipal user) =>
            int.TryParse(user.FindFirst(MachineClaims.TokenVersion)?.Value, out var version) ? version : 0;

        private static Guid? ResolveUserId(ClaimsPrincipal user)
        {
            var claimValue = user.FindFirst(ClaimTypes.Sid)?.Value
                ?? user.FindFirst("uid")?.Value
                ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (Guid.TryParse(claimValue, out var userId) && userId != Guid.Empty)
                return userId;

            return null;
        }

        private static Guid? ResolveEnterpriseId(ClaimsPrincipal user)
        {
            var claimValue = user.FindFirst(ClaimTypes.GroupSid)?.Value;

            if (Guid.TryParse(claimValue, out var enterpriseId) && enterpriseId != Guid.Empty)
                return enterpriseId;

            return null;
        }
    }
}
