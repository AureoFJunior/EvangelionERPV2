using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.Web.Security;
using Moq;

namespace EvangelionERPV2.Test.Security
{
    /// <summary>
    /// The password check both logins share. Usernames are unique per enterprise, not globally, and
    /// neither login request carries a tenant discriminator — so the password is what picks the
    /// account, and the case where it cannot has to fail closed.
    /// </summary>
    public class PasswordLoginServiceTests
    {
        private const string SharedUserName = "caixa01";

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WithLockout_TheEleventhTryIsRefused_WhetherOrNotTheUserExists(bool exists)
        {
            var attempts = new InMemoryAttemptLimiter();
            var service = new PasswordLoginService(
                (exists ? BuildUserRepository(BuildUser("correct-horse")) : BuildUserRepository()).Object, attempts);

            for (var i = 0; i < 10; i++)
                Assert.Equal(PasswordLoginFailure.NotFound, (await service.AuthenticateWithLockoutAsync(SharedUserName, "wrong")).Failure);

            Assert.Equal(PasswordLoginFailure.LockedOut, (await service.AuthenticateWithLockoutAsync(" CAIXA01 ", "correct-horse")).Failure);
            Assert.Single(attempts.Counts);
        }

        [Fact]
        public async Task ARefusal_CostsAsMuchForAnUnknownUserNameAsForARealOne()
        {
            var real = new PasswordLoginService(BuildUserRepository(BuildUser("correct-horse")).Object, new InMemoryAttemptLimiter());
            var unknown = new PasswordLoginService(BuildUserRepository().Object, new InMemoryAttemptLimiter());

            var realTime = await FastestRefusalAsync(real);
            var unknownTime = await FastestRefusalAsync(unknown);

            Assert.True(unknownTime > realTime / 4, $"unknown {unknownTime}, real {realTime}");

            static async Task<TimeSpan> FastestRefusalAsync(PasswordLoginService service)
            {
                var fastest = TimeSpan.MaxValue;
                for (var i = 0; i < 5; i++)
                {
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    await service.AuthenticateAsync(SharedUserName, "wrong");
                    var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                    fastest = elapsed < fastest ? elapsed : fastest;
                }

                return fastest;
            }
        }

        [Fact]
        public async Task WithLockout_ASuccessStartsTheCountOver_AndOtherCallersAreNotCounted()
        {
            var attempts = new InMemoryAttemptLimiter();
            var service = new PasswordLoginService(BuildUserRepository(BuildUser("correct-horse")).Object, attempts);

            await service.AuthenticateWithLockoutAsync(SharedUserName, "wrong");
            Assert.NotNull((await service.AuthenticateWithLockoutAsync(SharedUserName, "correct-horse")).User);
            await service.AuthenticateAsync(SharedUserName, "wrong");

            Assert.Empty(attempts.Counts);
        }

        [Fact]
        public async Task Authenticate_ReturnsTheUser_WhenExactlyOneCandidateMatches()
        {
            var user = BuildUser("correct-horse");
            var service = new PasswordLoginService(BuildUserRepository(user).Object, new InMemoryAttemptLimiter());

            var result = await service.AuthenticateAsync(SharedUserName, "correct-horse");

            Assert.NotNull(result.User);
            Assert.Equal(user.Id, result.User!.Id);
            Assert.Equal(PasswordLoginFailure.None, result.Failure);
        }

        [Fact]
        public async Task Authenticate_IsAmbiguous_WhenTwoTenantsShareUserNameAndPassword()
        {
            var service = new PasswordLoginService(
                BuildUserRepository(BuildUser("same-password"), BuildUser("same-password")).Object, new InMemoryAttemptLimiter());

            var result = await service.AuthenticateAsync(SharedUserName, "same-password");

            Assert.Null(result.User);
            Assert.Equal(PasswordLoginFailure.Ambiguous, result.Failure);
        }

        [Fact]
        public async Task Authenticate_PicksTheTenant_WhenOnlyOnePasswordMatches()
        {
            var wanted = BuildUser("hers");
            var service = new PasswordLoginService(BuildUserRepository(BuildUser("his"), wanted).Object, new InMemoryAttemptLimiter());

            var result = await service.AuthenticateAsync(SharedUserName, "hers");

            Assert.Equal(wanted.Id, result.User?.Id);
            Assert.Equal(PasswordLoginFailure.None, result.Failure);
        }

        [Fact]
        public async Task Authenticate_ReturnsNotFound_WhenNoPasswordMatches()
        {
            var service = new PasswordLoginService(BuildUserRepository(BuildUser("his")).Object, new InMemoryAttemptLimiter());

            var result = await service.AuthenticateAsync(SharedUserName, "neither");

            Assert.Null(result.User);
            Assert.Equal(PasswordLoginFailure.NotFound, result.Failure);
        }

        [Fact]
        public async Task Authenticate_ReturnsNotFound_ForAnEmptyPassword_WithoutTouchingTheRepository()
        {
            var repository = new Mock<IRepository<User>>(MockBehavior.Strict);
            var service = new PasswordLoginService(repository.Object, new InMemoryAttemptLimiter());

            var result = await service.AuthenticateAsync(SharedUserName, "");

            Assert.Equal(PasswordLoginFailure.NotFound, result.Failure);
        }

        [Fact]
        public void NormalizeUserName_TrimsButDoesNotLowercase()
        {
            Assert.Equal("Caixa01", PasswordLoginService.NormalizeUserName("  Caixa01  "));
        }

        private static User BuildUser(string plainPassword)
        {
            return new User
            {
                Id = Guid.NewGuid(),
                UserName = SharedUserName,
                Password = SharedFunctions.HashPassword(plainPassword),
                Email = $"{Guid.NewGuid():N}@evangelion.com",
                FirstName = "User",
                LastName = "Test",
                BirthDate = DateTime.UtcNow.AddYears(-25),
                EnterpriseId = Guid.NewGuid(),
                IsActive = true
            };
        }

        private static Mock<IRepository<User>> BuildUserRepository(params User[] users)
        {
            var userRepository = new Mock<IRepository<User>>(MockBehavior.Strict);
            userRepository
                .Setup(x => x.GetAllAsyncByFilter(
                    It.IsAny<bool>(),
                    It.IsAny<int?>(),
                    It.IsAny<int?>(),
                    It.IsAny<System.Linq.Expressions.Expression<Func<User, bool>>>(),
                    It.IsAny<System.Linq.Expressions.Expression<Func<User, object>>>()))
                .ReturnsAsync(users);
            return userRepository;
        }
    }
}
