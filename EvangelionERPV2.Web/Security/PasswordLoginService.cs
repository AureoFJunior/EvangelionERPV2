using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Utils;

namespace EvangelionERPV2.Web.Security
{
    public enum PasswordLoginFailure
    {
        None,
        NotFound,

        /// <summary>
        /// The same username and password are active in more than one tenant, so the password
        /// cannot pick the account. Logging either one in would be a coin toss between two
        /// companies' data.
        /// </summary>
        Ambiguous,

        /// <summary>Too many recent attempts for this username; the password was not looked at.</summary>
        LockedOut
    }

    public sealed record PasswordLoginResult(
        Shared.Entities.User? User,
        bool NeedsRehash,
        PasswordLoginFailure Failure);

    /// <summary>
    /// Verifies a username and password against every tenant that could own that username.
    /// </summary>
    public sealed class PasswordLoginService
    {
        private const int MaxPasswordLoginCandidates = 20;
        private const int MaxAttempts = 10;
        private static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(15);

        /// <summary>Checked when no account has a password hash, so every refusal costs one hash.</summary>
        private static readonly string PlaceholderHash = SharedFunctions.HashPassword("placeholder");

        private readonly IRepository<Shared.Entities.User> _userRepository;
        private readonly IAttemptLimiter _attempts;

        public PasswordLoginService(IRepository<Shared.Entities.User> userRepository, IAttemptLimiter attempts)
        {
            _userRepository = userRepository;
            _attempts = attempts;
        }

        public static string NormalizeUserName(string? userName) => (userName ?? string.Empty).Trim();

        /// <summary>
        /// The login a person types on the web: like <see cref="AuthenticateAsync"/>, but a username gets
        /// <see cref="MaxAttempts"/> tries per window whether or not it exists. Refused while Redis is down.
        /// </summary>
        public Task<PasswordLoginResult> AuthenticateWithLockoutAsync(string? userName, string? password) =>
            AuthenticateAsync(userName, password, countsAttempts: true);

        /// <summary>No lockout: for callers that proved a machine or till credential, or keep their own limit.</summary>
        public Task<PasswordLoginResult> AuthenticateAsync(string? userName, string? password) =>
            AuthenticateAsync(userName, password, countsAttempts: false);

        private async Task<PasswordLoginResult> AuthenticateAsync(string? userName, string? password, bool countsAttempts)
        {
            var normalizedUserName = NormalizeUserName(userName);
            if (normalizedUserName.Length == 0 || string.IsNullOrWhiteSpace(password))
                return new PasswordLoginResult(null, false, PasswordLoginFailure.NotFound);

            var candidates = await GetActivePasswordLoginCandidatesAsync(normalizedUserName);

            var attemptsKey = LockoutKey(candidates.FirstOrDefault()?.UserName ?? normalizedUserName);
            if (countsAttempts && !await _attempts.TryTakeAsync(attemptsKey, MaxAttempts, AttemptWindow))
                return new PasswordLoginResult(null, false, PasswordLoginFailure.LockedOut);

            if (!candidates.Any(candidate => SharedFunctions.IsPasswordHashFormat(candidate.Password)))
                SharedFunctions.VerifyPassword(password, PlaceholderHash, out _);

            Shared.Entities.User? user = null;
            var needsRehash = false;
            var ambiguous = false;

            foreach (var candidate in candidates)
            {
                if (!SharedFunctions.VerifyPassword(password, candidate.Password, out var candidateNeedsRehash))
                    continue;

                if (user != null)
                {
                    user = null;
                    ambiguous = true;
                    break;
                }

                user = candidate;
                needsRehash = candidateNeedsRehash;
            }

            if (user == null)
                return new PasswordLoginResult(null, false,
                    ambiguous ? PasswordLoginFailure.Ambiguous : PasswordLoginFailure.NotFound);

            // Not cleared: companies share usernames, so the failures may be about another account.
            if (countsAttempts)
                await _attempts.RefundAsync(attemptsKey);

            return new PasswordLoginResult(user, needsRehash, PasswordLoginFailure.None);
        }

        /// <summary>
        /// Keyed on the stored username when there is one: the database matches spellings that differ
        /// from it, and they must share its count.
        /// </summary>
        private static string LockoutKey(string userName) =>
            "login:" + FailedAttemptLimiter.StableKey(
                NormalizeUserName(userName).Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant());

        private async Task<IReadOnlyList<Shared.Entities.User>> GetActivePasswordLoginCandidatesAsync(string normalizedUserName)
        {
            if (string.IsNullOrWhiteSpace(normalizedUserName))
                return Array.Empty<Shared.Entities.User>();

            var normalizedUserNameLower = normalizedUserName.ToLowerInvariant();
            return (await _userRepository.GetAllAsyncByFilter(
                    descending: false,
                    pageNumber: 1,
                    pageSize: MaxPasswordLoginCandidates,
                    predicate: x =>
                        x.IsActive == true &&
                        x.UserName != null &&
                        x.UserName.ToLower() == normalizedUserNameLower,
                    orderBy: x => x.Id))
                .ToList();
        }
    }
}
