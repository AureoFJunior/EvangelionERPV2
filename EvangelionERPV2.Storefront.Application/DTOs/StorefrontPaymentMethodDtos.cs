namespace EvangelionERPV2.StorefrontModule.Application.DTOs;

public sealed record StorefrontPaymentMethodDTO(
    Guid Id,
    string? Brand,
    string? LastFour,
    int? ExpMonth,
    int? ExpYear,
    string Name,
    bool IsDefault,
    DateTime CreatedAt);

public sealed record StorefrontPaymentMethodsDTO(bool Enabled, IReadOnlyList<StorefrontPaymentMethodDTO> Methods);

public sealed record StorefrontPaymentSetupRequestDTO(Guid ShopperId, Guid RequestId, string? Name, bool Consent);

public sealed record StorefrontPaymentSetupDTO(string SetupIntentId, string ClientSecret, string PublishableKey);

public sealed record StorefrontPaymentConfirmRequestDTO(Guid ShopperId, string SetupIntentId);
