using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Asp.Versioning;
using FluentValidation;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Interface;
using EvangelionERPV2.Web.FluentValidator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using EvangelionERPV2.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Routing;

namespace EvangelionERPV2.Test.Security;

public sealed class ControllerBodyBindingTests
{
    private static bool IsSimple(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid) ||
            type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeSpan) ||
            type == typeof(CancellationToken) || typeof(IFormFile).IsAssignableFrom(type) || typeof(IFormFileCollection).IsAssignableFrom(type) ||
            (type.IsArray && IsSimple(type.GetElementType()!)) ||
            (type.IsGenericType && type.GetGenericArguments().Length == 1 && typeof(IEnumerable<>).MakeGenericType(type.GetGenericArguments()[0]).IsAssignableFrom(type) && IsSimple(type.GetGenericArguments()[0]));
    }

    [Fact]
    public void EveryComplexParameterOfAWriteAction_SaysWhereItBindsFrom()
    {
        var unbound = typeof(StorefrontPaymentMethodsController).Assembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract && type.GetCustomAttribute<ApiControllerAttribute>() is null)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(action => action.GetCustomAttributes<HttpMethodAttribute>().Any(http => http.HttpMethods.Any(m => m is "POST" or "PUT" or "PATCH")))
            .SelectMany(action => action.GetParameters()
                .Where(parameter => !IsSimple(parameter.ParameterType) &&
                    !parameter.GetCustomAttributes().Any(attribute => attribute is IBindingSourceMetadata or IModelNameProvider))
                .Select(parameter => $"{action.DeclaringType!.Name}.{action.Name}({parameter.Name})"))
            .ToList();

        Assert.True(unbound.Count == 0, string.Join(", ", unbound));
    }

    [Fact]
    public async Task SavedCardSetupAndConfirm_BindTheirJsonBody_ThroughTheHttpPipeline()
    {
        var shopperId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var methods = new Mock<IStorefrontPaymentMethodService>(MockBehavior.Strict);
        StorefrontPaymentSetupRequestDTO? setup = null;
        StorefrontPaymentConfirmRequestDTO? confirm = null;
        methods.Setup(service => service.SetupAsync(It.IsAny<StorefrontPaymentSetupRequestDTO>(), It.IsAny<CancellationToken>()))
            .Callback((StorefrontPaymentSetupRequestDTO request, CancellationToken _) => setup = request)
            .ReturnsAsync(new StorefrontPaymentSetupDTO("seti_1", "seti_1_secret", "pk_test_1"));
        methods.Setup(service => service.ConfirmAsync(It.IsAny<StorefrontPaymentConfirmRequestDTO>(), It.IsAny<CancellationToken>()))
            .Callback((StorefrontPaymentConfirmRequestDTO request, CancellationToken _) => confirm = request)
            .ReturnsAsync((StorefrontPaymentMethodDTO?)null);
        using var host = await SavedCardHostAsync(methods.Object);
        using var client = host.GetTestClient();

        var setupResponse = await client.PostAsJsonAsync("/api/v1/Storefront/PaymentMethods/Setup",
            new { shopperId, requestId, name = "Ana", consent = true });
        var confirmResponse = await client.PostAsJsonAsync("/api/v1/Storefront/PaymentMethods/Confirm",
            new { shopperId, setupIntentId = "seti_1" });

        Assert.Equal(HttpStatusCode.OK, setupResponse.StatusCode);
        Assert.Equal(new StorefrontPaymentSetupRequestDTO(shopperId, requestId, "Ana", true), setup);
        Assert.Equal(HttpStatusCode.Conflict, confirmResponse.StatusCode);
        Assert.Equal(new StorefrontPaymentConfirmRequestDTO(shopperId, "seti_1"), confirm);
    }

    private static Task<IHost> SavedCardHostAsync(IStorefrontPaymentMethodService methods) =>
        new HostBuilder()
            .ConfigureWebHost(webHost => webHost
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting(options => options.SuppressCheckForUnhandledSecurityMetadata = true);
                    services.AddApiVersioning(options =>
                    {
                        options.DefaultApiVersion = new ApiVersion(1, 0);
                        options.AssumeDefaultVersionWhenUnspecified = true;
                    }).AddMvc();
                    services.AddControllers(options => options.Filters.Add<FluentValidationActionFilter>(FluentValidationActionFilter.FilterOrder))
                        .AddApplicationPart(typeof(StorefrontPaymentMethodsController).Assembly);
                    services.AddValidatorsFromAssemblyContaining<StorefrontPaymentSetupRequestValidator>(ServiceLifetime.Transient);
                    services.AddSingleton(methods);
                })
                .Configure(app => app.UseRouting().UseEndpoints(endpoints => endpoints.MapControllers())))
            .StartAsync();

    public static TheoryData<string, string> RefusedBodies => new()
    {
        { "Setup", "" },
        { "Confirm", "" },
        { "Setup", "{not json" },
        { "Setup", $$"""{"shopperId":"{{Guid.NewGuid()}}","requestId":"{{Guid.NewGuid()}}","consent":false}""" },
        { "Confirm", $$"""{"shopperId":"{{Guid.NewGuid()}}","setupIntentId":"{{new string('x', 256)}}"}""" }
    };

    [Theory]
    [MemberData(nameof(RefusedBodies))]
    public async Task SavedCardSetupAndConfirm_RefuseAnEmptyMalformedOrInvalidBody_With400_BeforeTheService(string action, string body)
    {
        using var host = await SavedCardHostAsync(new Mock<IStorefrontPaymentMethodService>(MockBehavior.Strict).Object);
        using var client = host.GetTestClient();

        var response = await client.PostAsync($"/api/v1/Storefront/PaymentMethods/{action}",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void SavedCardRequests_AreValidatedLikeTheServiceDoes()
    {
        var setup = new StorefrontPaymentSetupRequestValidator();
        var confirm = new StorefrontPaymentConfirmRequestValidator();
        var shopper = Guid.NewGuid();

        Assert.True(setup.Validate(new StorefrontPaymentSetupRequestDTO(shopper, Guid.NewGuid(), "  Cartão da Ana  ", true)).IsValid);
        Assert.False(setup.Validate(new StorefrontPaymentSetupRequestDTO(Guid.Empty, Guid.NewGuid(), null, true)).IsValid);
        Assert.False(setup.Validate(new StorefrontPaymentSetupRequestDTO(shopper, Guid.Empty, null, true)).IsValid);
        Assert.False(setup.Validate(new StorefrontPaymentSetupRequestDTO(shopper, Guid.NewGuid(), null, false)).IsValid);
        Assert.False(setup.Validate(new StorefrontPaymentSetupRequestDTO(shopper, Guid.NewGuid(), new string('x', 25), true)).IsValid);
        Assert.True(confirm.Validate(new StorefrontPaymentConfirmRequestDTO(shopper, "seti_1")).IsValid);
        Assert.False(confirm.Validate(new StorefrontPaymentConfirmRequestDTO(shopper, new string('x', 256))).IsValid);
    }
}
