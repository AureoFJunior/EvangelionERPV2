using EvangelionERPV2.Shared.Entities;

namespace EvangelionERPV2.UserModule.Application.Interface
{
    public interface IUserService<TEntity> where TEntity : class
    {
        #region Sync
        public TEntity Delete(Guid id);
        public TEntity Update(User user);
        #endregion

        #region Async
        public Task<TEntity> CreateAsync(User user);
        Task<User?> TryChangeInitialPasswordAsync(Guid userId, string expectedPasswordHash, string newPasswordHash);
        /// <summary>Refuses every access token issued to the user so far, and the refresh tokens too when asked.</summary>
        Task RevokeTokensAsync(Guid userId, bool includeRefreshTokens);
        Task<User> LoginToSSOAsync(string idToken);
        Task<TEntity> UpdateProfilePictureAsync(User user, string? profilePicturePayload);
        Task<string> GetProfilePictureBase64Async(string? profilePictureAddress);
        Task<(string? Token, Guid? EnterpriseId)> CreatePasswordResetTokenContextAsync(string email);
        Task<string?> CreatePasswordResetTokenAsync(string email);
        Task ResetPasswordAsync(string email, string token, string newPassword);
        #endregion
    }
}
