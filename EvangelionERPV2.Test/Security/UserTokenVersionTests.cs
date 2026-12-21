using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Amazon.SecretsManager;
using EvangelionERPV2.Shared.Auditing;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Security;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.Test.Security.Iam;
using EvangelionERPV2.UserModule.Application.Services;
using EvangelionERPV2.UserModule.Application.Token;
using EvangelionERPV2.Web.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Moq;

namespace EvangelionERPV2.Test.Security
{
    [Collection(SharedFunctionsKeyCollection.Name)]
    public sealed class UserTokenVersionTests : IDisposable
    {
        private readonly IamTestDatabase _database = new();
        private readonly User _user;

        public UserTokenVersionTests()
        {
            SharedFunctionsKeyCollection.EnsureInitialized();
            _user = new User
            {
                Id = Guid.NewGuid(), EnterpriseId = Guid.NewGuid(), UserName = "ana", Email = "ana@evangelion.com",
                FirstName = "Ana", LastName = "Lima", Password = "old-hash", MustChangePassword = true, IsActive = true
            };
        }

        public void Dispose() => _database.Dispose();

        [Fact]
        public async Task RevokeTokens_RaisesTheVersion_AndEndsRefreshTokensOnlyWhenAsked()
        {
            await _database.SeedAsync(_user, new RefreshToken { Id = Guid.NewGuid(), UserId = _user.Id, TokenHash = "h", IsActive = true, ExpiresAt = DateTime.UtcNow.AddDays(1) });

            await Service().RevokeTokensAsync(_user.Id, includeRefreshTokens: false);
            Assert.True((await _database.CreateContext().RefreshToken.IgnoreQueryFilters().SingleAsync()).IsActive);

            await Service().RevokeTokensAsync(_user.Id, includeRefreshTokens: true);
            Assert.False((await _database.CreateContext().RefreshToken.IgnoreQueryFilters().SingleAsync()).IsActive);
            Assert.Equal(2, await StoredVersionAsync());
        }

        [Fact]
        public async Task SavingAStaleCopyOfTheUser_DoesNotLowerTheVersion()
        {
            await _database.SeedAsync(_user);
            using var context = _database.CreateContext();
            var stale = await context.User.IgnoreQueryFilters().SingleAsync();

            await Service().RevokeTokensAsync(_user.Id, includeRefreshTokens: false);
            stale.IsLogged = 1;
            context.User.Update(stale);
            await context.SaveChangesAsync();

            Assert.Equal(1, await StoredVersionAsync());
        }

        [Fact]
        public async Task ChangingTheInitialPassword_RaisesTheVersion_AndTheNextTokenCarriesIt()
        {
            await _database.SeedAsync(_user);

            var updated = await Service().TryChangeInitialPasswordAsync(_user.Id, "old-hash", "new-hash");

            var token = new TokenService(new Mock<IRepository<RefreshToken>>().Object, new Mock<IRepository<User>>().Object, SharedFunctionsKeyCollection.EnsureInitialized())
                .GenerateToken(updated!);
            Assert.Equal("1", new JwtSecurityTokenHandler().ReadJwtToken(token).Claims.Single(c => c.Type == MachineClaims.TokenVersion).Value);
        }

        [Theory]
        [InlineData("refresh token reuse")]
        [InlineData("two-factor turned off")]
        [InlineData("two-factor reset")]
        public async Task AnAccessTokenIssuedBeforeTheEvent_IsRefusedAfterIt(string securityEvent)
        {
            var secret = Totp.NewSecret();
            _user.MfaEnabled = true;
            _user.MfaSecret = SharedFunctions.Encrypt(Totp.ToBase32(secret).TrimEnd('='));
            await _database.SeedAsync(_user, new Enterprise { Id = _user.EnterpriseId!.Value, Name = "Loja", IsActive = true },
                new RefreshToken { Id = Guid.NewGuid(), UserId = _user.Id, TokenHash = HashOf("spent"), ReplacedByTokenHash = "next", IsActive = false, RevokedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1) },
                new RefreshToken { Id = Guid.NewGuid(), UserId = _user.Id, TokenHash = "next", IsActive = true, ExpiresAt = DateTime.UtcNow.AddDays(1) });

            using var context = _database.CreateContext();
            var users = new Repository<User>(context);
            var refreshTokens = new Repository<RefreshToken>(context);
            var tokens = new TokenService(refreshTokens, users, SharedFunctionsKeyCollection.EnsureInitialized());
            var mfa = new MfaService(users, new Mock<IRepository<MfaRecoveryCode>>().Object, refreshTokens,
                new Mock<IAuditTrailWriter>().Object, new Mock<IDistributedCache>().Object);
            var accessToken = tokens.GenerateToken(_user);
            Assert.Equal(StatusCodes.Status200OK, await StatusForAsync(accessToken));

            if (securityEvent == "refresh token reuse")
                Assert.Null(await tokens.RotateRefreshTokenAsync("spent"));
            else if (securityEvent == "two-factor turned off")
                Assert.True(await mfa.DisableAsync(_user.Id, Totp.Code(secret, Totp.CurrentStep(DateTimeOffset.UtcNow))));
            else
                await mfa.ResetAsync(_user.Id, Guid.NewGuid());

            Assert.Equal(StatusCodes.Status401Unauthorized, await StatusForAsync(accessToken));
            Assert.False(await _database.CreateContext().RefreshToken.IgnoreQueryFilters().AnyAsync(token => token.IsActive == true));
        }

        private static string HashOf(string refreshToken) =>
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));

        private async Task<int> StatusForAsync(string accessToken)
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Claims
                    .Select(claim => new Claim(JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.TryGetValue(claim.Type, out var mapped) ? mapped : claim.Type, claim.Value)), "Bearer"))
            };
            using var context = _database.CreateContext();
            await new ActiveTenantEnforcementMiddleware(_ => Task.CompletedTask)
                .InvokeAsync(http, new Repository<User>(context), new Repository<Enterprise>(context));
            return http.Response.StatusCode;
        }

        private Task<int> StoredVersionAsync() =>
            _database.CreateContext().User.IgnoreQueryFilters().Select(user => user.TokenVersion).SingleAsync();

        private UserService Service()
        {
            var context = _database.CreateContext();
            var configuration = SharedFunctionsKeyCollection.EnsureInitialized();
            return new UserService(
                new Repository<User>(context),
                new Repository<Enterprise>(context),
                new Repository<RefreshToken>(context),
                new Repository<PasswordResetToken>(context),
                configuration,
                new AWSKMSKeyProvider(new Mock<IAmazonSecretsManager>().Object, configuration),
                context);
        }
    }
}
