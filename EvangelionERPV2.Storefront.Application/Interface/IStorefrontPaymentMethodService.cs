using EvangelionERPV2.StorefrontModule.Application.DTOs;

namespace EvangelionERPV2.StorefrontModule.Application.Interface;

public interface IStorefrontPaymentMethodService
{
    Task<StorefrontPaymentMethodsDTO> ListAsync(Guid shopperId, CancellationToken cancellationToken);

    Task<StorefrontPaymentSetupDTO?> SetupAsync(StorefrontPaymentSetupRequestDTO request, CancellationToken cancellationToken);

    Task<StorefrontPaymentMethodDTO?> ConfirmAsync(StorefrontPaymentConfirmRequestDTO request, CancellationToken cancellationToken);

    Task<bool> SetDefaultAsync(Guid shopperId, Guid id, CancellationToken cancellationToken);

    Task<bool> RemoveAsync(Guid shopperId, Guid id, CancellationToken cancellationToken);

    Task<bool> RemoveAllAsync(Guid shopperId, CancellationToken cancellationToken);
}
