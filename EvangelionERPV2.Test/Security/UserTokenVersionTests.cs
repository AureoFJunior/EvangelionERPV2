using System.IdentityModel.Tokens.Jwt;
using Amazon.SecretsManager;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Security;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.Test.Security.Iam;
using EvangelionERPV2.UserModule.Application.Services;
using EvangelionERPV2.UserModule.Application.Token;
using Microsoft.EntityFrameworkCore;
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

            var token = new TokenService(new Mock<IRepository<RefreshToken>>().Object, SharedFunctionsKeyCollection.EnsureInitialized())
                .GenerateToken(updated!);
            Assert.Equal("1", new JwtSecurityTokenHandler().ReadJwtToken(token).Claims.Single(c => c.Type == MachineClaims.TokenVersion).Value);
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
