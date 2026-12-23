using EvangelionERPV2.Shared.Entities;

namespace EvangelionERPV2.Shared.Repositories
{
    public static class UserRepositoryExtensions
    {
        /// <summary>Refuses every access token issued to the user so far.</summary>
        public static Task RaiseTokenVersionAsync(this IRepository<User> users, Guid userId) =>
            users.ExecuteUpdateAsync(
                user => user.Id == userId,
                set => set.SetProperty(user => user.TokenVersion, user => user.TokenVersion + 1));
    }
}
