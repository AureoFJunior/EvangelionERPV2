using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EvangelionERPV2.Shared.DI
{
    public static class AppDbContextRegistration
    {
        /// <summary>
        /// The only place <see cref="AppDbContext"/> is configured. Every module calls it, so the
        /// connection and the retry options are the same whichever modules a process loads.
        /// </summary>
        public static IServiceCollection AddAppDbContext(this IServiceCollection services, IConfiguration configuration) =>
            services.AddDbContextPool<AppDbContext>((serviceProvider, options) =>
            {
                var kmsProvider = serviceProvider.GetRequiredService<AWSKMSKeyProvider>();
                var connectionString = kmsProvider.GetKMSKey(configuration.GetConnectionString("DefaultConnection") ?? string.Empty);

                options.UseSqlServer(connectionString, sqlOptions => sqlOptions.EnableRetryOnFailure(
                    maxRetryCount: 3,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null));
            });
    }
}
