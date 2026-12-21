using System.Security.Claims;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Security;
using EvangelionERPV2.Web.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace EvangelionERPV2.Test.Security
{
    public class ActiveTenantEnforcementMiddlewareTests
    {
        [Theory]
        [InlineData(null, 0, true)]
        [InlineData(null, 1, false)]
        [InlineData("1", 1, true)]
        [InlineData("1", 2, false)]
        [InlineData("not-a-number", 1, false)]
        public async Task InvokeAsync_AcceptsOnlyTheCurrentTokenVersion(string? claimed, int current, bool isAccepted)
        {
            var userId = Guid.NewGuid();
            var enterpriseId = Guid.NewGuid();
            var context = BuildAuthenticatedContext(userId, enterpriseId);
            if (claimed != null)
                ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim(MachineClaims.TokenVersion, claimed));

            var users = new Mock<IRepository<User>>();
            users.Setup(x => x.GetByIdAsync(userId))
                .ReturnsAsync(new User { Id = userId, EnterpriseId = enterpriseId, IsActive = true, TokenVersion = current });
            var enterprises = new Mock<IRepository<Enterprise>>();
            enterprises.Setup(x => x.GetByIdAsync(enterpriseId)).ReturnsAsync(new Enterprise { Id = enterpriseId, IsActive = true });

            var nextCalled = false;
            await new ActiveTenantEnforcementMiddleware(_ => { nextCalled = true; return Task.CompletedTask; })
                .InvokeAsync(context, users.Object, enterprises.Object);

            Assert.Equal(isAccepted, nextCalled);
        }

        [Theory]
        [InlineData(true, false, true)]
        [InlineData(true, true, false)]
        [InlineData(false, false, false)]
        public async Task InvokeAsync_AcceptsATillToken_OnlyWhileItsTerminalIsEnrolled(bool namesTerminal, bool isRevoked, bool isAccepted)
        {
            var userId = Guid.NewGuid();
            var enterpriseId = Guid.NewGuid();
            var terminal = PdvTerminal.Enroll(enterpriseId, "CAIXA-01", "credential");
            terminal.IsRevoked = isRevoked;

            var context = BuildAuthenticatedContext(userId, enterpriseId);
            var identity = (ClaimsIdentity)context.User.Identity!;
            identity.AddClaim(new Claim(PdvTokenScope.ClaimType, PdvTokenScope.ClaimValue));
            if (namesTerminal)
                identity.AddClaim(new Claim(PdvTokenScope.TerminalClaimType, terminal.Id.ToString()));

            var users = new Mock<IRepository<User>>();
            users.Setup(x => x.GetByIdAsync(userId)).ReturnsAsync(new User { Id = userId, EnterpriseId = enterpriseId, IsActive = true });
            var enterprises = new Mock<IRepository<Enterprise>>();
            enterprises.Setup(x => x.GetByIdAsync(enterpriseId)).ReturnsAsync(new Enterprise { Id = enterpriseId, IsActive = true });
            var terminals = new Mock<IRepository<PdvTerminal>>();
            terminals.Setup(x => x.GetByIdAsync(terminal.Id)).ReturnsAsync(terminal);
            context.RequestServices = new ServiceCollection().AddSingleton(terminals.Object).BuildServiceProvider();

            var nextCalled = false;
            await new ActiveTenantEnforcementMiddleware(_ => { nextCalled = true; return Task.CompletedTask; })
                .InvokeAsync(context, users.Object, enterprises.Object);

            Assert.Equal(isAccepted, nextCalled);
            Assert.Equal(isAccepted ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        }

        [Fact]
        public async Task InvokeAsync_WhenEnterpriseIsInactive_ReturnsUnauthorizedAndStopsPipeline()
        {
            var userId = Guid.NewGuid();
            var enterpriseId = Guid.NewGuid();
            var context = BuildAuthenticatedContext(userId, enterpriseId);

            var userRepository = new Mock<IRepository<User>>(MockBehavior.Strict);
            userRepository
                .Setup(x => x.GetByIdAsync(userId))
                .ReturnsAsync(new User
                {
                    Id = userId,
                    EnterpriseId = enterpriseId,
                    IsActive = true
                });

            var enterpriseRepository = new Mock<IRepository<Enterprise>>(MockBehavior.Strict);
            enterpriseRepository
                .Setup(x => x.GetByIdAsync(enterpriseId))
                .ReturnsAsync(new Enterprise
                {
                    Id = enterpriseId,
                    IsActive = false
                });

            var nextCalled = false;
            var middleware = new ActiveTenantEnforcementMiddleware(_ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context, userRepository.Object, enterpriseRepository.Object);

            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            Assert.False(nextCalled);
        }

        [Fact]
        public async Task InvokeAsync_WhenUserAndEnterpriseAreActive_ContinuesPipeline()
        {
            var userId = Guid.NewGuid();
            var enterpriseId = Guid.NewGuid();
            var context = BuildAuthenticatedContext(userId, enterpriseId);

            var userRepository = new Mock<IRepository<User>>(MockBehavior.Strict);
            userRepository
                .Setup(x => x.GetByIdAsync(userId))
                .ReturnsAsync(new User
                {
                    Id = userId,
                    EnterpriseId = enterpriseId,
                    IsActive = true
                });

            var enterpriseRepository = new Mock<IRepository<Enterprise>>(MockBehavior.Strict);
            enterpriseRepository
                .Setup(x => x.GetByIdAsync(enterpriseId))
                .ReturnsAsync(new Enterprise
                {
                    Id = enterpriseId,
                    IsActive = true
                });

            var nextCalled = false;
            var middleware = new ActiveTenantEnforcementMiddleware(_ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context, userRepository.Object, enterpriseRepository.Object);

            Assert.True(nextCalled);
        }

        [Fact]
        public async Task InvokeAsync_WhenUserBelongsToDifferentEnterprise_ReturnsUnauthorizedAndStopsPipeline()
        {
            var userId = Guid.NewGuid();
            var claimEnterpriseId = Guid.NewGuid();
            var actualEnterpriseId = Guid.NewGuid();
            var context = BuildAuthenticatedContext(userId, claimEnterpriseId);

            var userRepository = new Mock<IRepository<User>>(MockBehavior.Strict);
            userRepository
                .Setup(x => x.GetByIdAsync(userId))
                .ReturnsAsync(new User
                {
                    Id = userId,
                    EnterpriseId = actualEnterpriseId,
                    IsActive = true
                });

            var enterpriseRepository = new Mock<IRepository<Enterprise>>(MockBehavior.Strict);
            enterpriseRepository
                .Setup(x => x.GetByIdAsync(claimEnterpriseId))
                .ReturnsAsync(new Enterprise { Id = claimEnterpriseId, IsActive = true });

            var nextCalled = false;
            var middleware = new ActiveTenantEnforcementMiddleware(_ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context, userRepository.Object, enterpriseRepository.Object);

            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            Assert.False(nextCalled);
            enterpriseRepository.Verify(x => x.GetByIdAsync(claimEnterpriseId), Times.Once);
        }

        private static DefaultHttpContext BuildAuthenticatedContext(Guid userId, Guid enterpriseId)
        {
            var context = new DefaultHttpContext();
            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Sid, userId.ToString()),
                new Claim("uid", userId.ToString()),
                new Claim(ClaimTypes.GroupSid, enterpriseId.ToString())
            }, authenticationType: "Bearer"));

            return context;
        }
    }
}
