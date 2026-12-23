using System.Reflection;
using EvangelionERPV2.BillsModule.Application.DI;
using EvangelionERPV2.CustomerModule.Application.DI;
using EvangelionERPV2.EmailModule.Application.DI;
using EvangelionERPV2.EmployeeModule.Application.DI;
using EvangelionERPV2.EnterpriseModule.Application.DI;
using EvangelionERPV2.NFeModule.Application.DI;
using EvangelionERPV2.OrderModule.Application.DI;
using EvangelionERPV2.PdvModule.Application.DI;
using EvangelionERPV2.ProductModule.Application.DI;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.SupplierModule.Application.DI;
using EvangelionERPV2.UserModule.Application.DI;
using EvangelionERPV2.Web.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EvangelionERPV2.Test.Resilience
{
    /// <summary>
    /// Every process that opens the database does it under the same retrying strategy. The API is the
    /// only one: the workers reach the data through its HTTP endpoints.
    /// </summary>
    public class DatabaseRetryRegistrationTests
    {
        [Fact]
        public void TheApi_ResolvesTheContextWithTheRetryingStrategy()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration["ConnectionStrings:DefaultConnection"] = string.Empty;

            typeof(OrderController).Assembly.GetType("Program", throwOnError: true)!
                .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
                .Single(method => method.Name.Contains("ConfigureIoC", StringComparison.Ordinal))
                .Invoke(null, [builder]);

            AssertRetries(builder.Services);
        }

        public static TheoryData<Type> Modules => new(
            typeof(BillsIoC), typeof(CustomerIoC), typeof(EmailIoC), typeof(EmployeeIoC), typeof(EnterpriseIoC), typeof(NFeIoC),
            typeof(OrderIoC), typeof(PdvIoC), typeof(ProductIoC), typeof(SupplierIoC), typeof(UserIoC));

        [Theory]
        [MemberData(nameof(Modules))]
        public void EachModuleOnItsOwn_RegistersTheSameStrategy(Type module)
        {
            var configuration = new ConfigurationBuilder().Build();
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
            var configure = module.GetMethod("Configure", BindingFlags.Public | BindingFlags.Static)!;
            object[] arguments = [services, configuration, false];
            configure.Invoke(null, arguments[..configure.GetParameters().Length]);

            AssertRetries(services);
        }

        public static TheoryData<string> Workers => new("email", "order", "notification");

        [Theory]
        [MemberData(nameof(Workers))]
        public void AWorker_HasNoDatabaseContextOfItsOwn(string worker)
        {
            var builder = worker switch
            {
                "email" => Worker.EmailModule.EmailWorker.Program.CreateHostBuilder([]),
                "order" => Worker.OrderModule.OrderWorker.Program.CreateHostBuilder([]),
                _ => Worker.NotificationModule.Program.CreateHostBuilder([])
            };

            using var host = builder.Build();

            Assert.Null(host.Services.GetService<AppDbContext>());
        }

        private static void AssertRetries(IServiceCollection services)
        {
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var strategy = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.CreateExecutionStrategy();

            Assert.IsType<SqlServerRetryingExecutionStrategy>(strategy);
            Assert.Equal(3, Read<int>(strategy, "MaxRetryCount"));
            Assert.Equal(TimeSpan.FromSeconds(10), Read<TimeSpan>(strategy, "MaxRetryDelay"));
        }

        private static T Read<T>(IExecutionStrategy strategy, string property) =>
            (T)typeof(ExecutionStrategy).GetProperty(property, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!
                .GetValue(strategy)!;
    }
}
