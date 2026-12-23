using Amazon.S3;
using Amazon.Runtime;
using SkiaSharp;
using EvangelionERPV2.ProductModule.Application.Interface;
using EvangelionERPV2.ProductModule.Domain.Interface;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.Shared.Context;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Serilog;
using System.Net;

namespace EvangelionERPV2.ProductModule.Application.Services
{
    public partial class ProductService : IProductService<Product>
    {
        private readonly EvangelionERPV2.Shared.Repositories.IRepository<Product> _productRepository;
        private IAmazonS3? _s3Client;
        private readonly IConfiguration _configuration;
        private readonly AWSKMSKeyProvider kmsProvider;
        private readonly IProductReportGeneratorService _productReportGeneratorService;
        private readonly AppDbContext _appDbContext;


        public ProductService(EvangelionERPV2.Shared.Repositories.IRepository<Product> productRepository,
            IConfiguration configuration,
            AWSKMSKeyProvider kmsProvider,
            IProductReportGeneratorService productReportGeneratorService,
            AppDbContext appDbContext)
        {
            _productRepository = productRepository;
            this.kmsProvider = kmsProvider;
            _configuration = configuration;
            _productReportGeneratorService = productReportGeneratorService;
            _appDbContext = appDbContext;
        }

        public async Task<Product> CreateAsync(ProductPicture product)
        {
            try
            {
                if (product?.Product == null)
                    throw new InsertDatabaseException($"{nameof(Product)} is null");

                product.Product.Id = Guid.NewGuid();
                var openingQuantity = product.Product.StorageQuantity;
                product.Product.StorageQuantity = 0;

                var productsToInvalidate = new HashSet<Guid>();
                var includedProduct = await _productRepository.ExecuteInTransactionAsync(async () =>
                {
                    product.Product.StorageQuantity = 0;
                    var family = await EnsureVariantGroupIsValidAsync(product.Product);
                    if (family != null)
                    {
                        product.Product.Name = family.Name;
                        product.Product.StorefrontCategoryId = family.CategoryId ?? product.Product.StorefrontCategoryId;
                    }
                    if (product.Product.StorefrontCategoryId is { } categoryId && categoryId != family?.CategoryId)
                    {
                        await EnsureStorefrontCategoryAssignableAsync(_appDbContext, categoryId);
                        if (family != null)
                            productsToInvalidate.UnionWith(await SyncFamilyAsync(product.Product));
                    }

                    var created = await _productRepository.CreateAsync(product.Product);
                    OpenPriceHistory(product.Product, DateTime.UtcNow);
                    await _productRepository.CommitAsync();

                    if (openingQuantity > 0)
                    {
                        var opening = await ApplyStockMovementAsync(
                            product.Product.Id,
                            product.Product.EnterpriseId ?? Guid.Empty,
                            openingQuantity,
                            EnumStockMovementType.Adjustment,
                            referenceId: null);
                        product.Product.StorageQuantity = opening.BalanceAfter;
                    }

                    return created;
                });

                InvalidateCachedProducts(productsToInvalidate);

                if (string.IsNullOrWhiteSpace(product.File))
                    return includedProduct;

                try
                {
                    return await UpdatePictureAsync(product);
                }
                catch (Exception ex)
                {
                    var rootError = ex.GetBaseException();
                    Log.Logger.Warning(
                        ex,
                        "Product image upload failed after product creation. ProductId={ProductId} ErrorType={ErrorType} RootErrorType={RootErrorType} RootErrorMessage={RootErrorMessage}",
                        includedProduct.Id,
                        ex.GetType().Name,
                        rootError.GetType().Name,
                        rootError.Message);

                    product.PictureError = ex is ArgumentException
                        ? ex.Message
                        : "O produto foi salvo, mas a foto não foi enviada. Tente enviá-la de novo.";
                    return includedProduct;
                }
            }
            catch (InsertDatabaseException)
            {
                throw;
            }
            catch (PeriodClosedException)
            {
                throw;
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InsertDatabaseException("Unexpected error while creating product.", ex);
            }
        }

        public async Task<Product> UpdateAsync(Product product)
        {
            try
            {
                var productsToInvalidate = new HashSet<Guid> { product.Id };
                var requestedQuantity = product.StorageQuantity;
                var updatedProduct = await _productRepository.ExecuteInTransactionAsync(async () =>
                {
                    Product existentProduct = _productRepository is IProductRepository<Product> products
                        ? await products.GetFreshByIdAsync(product.Id)
                        : await _productRepository.GetByIdAsync(product.Id);

                    if (existentProduct == null)
                        throw new NotFoundDatabaseException($"{nameof(Product)} was not found in database.");

                    var stockDelta = requestedQuantity - existentProduct.StorageQuantity;
                    product.StorageQuantity = existentProduct.StorageQuantity;

                    var family = await EnsureVariantGroupIsValidAsync(product);
                    var joinsFamily = family != null && existentProduct.VariantGroupId != product.VariantGroupId;
                    if (joinsFamily)
                    {
                        product.Name = family!.Name;
                        product.StorefrontCategoryId = family.CategoryId ?? product.StorefrontCategoryId;
                    }
                    if (product.StorefrontCategoryId is { } categoryId && categoryId != existentProduct.StorefrontCategoryId && categoryId != family?.CategoryId)
                        await EnsureStorefrontCategoryAssignableAsync(_appDbContext, categoryId);

                    // SPEC-limen-pricing-rules P5: reaching the "de" price ends the promotion.
                    if (product.CompareAtPrice is { } compareAt && product.DefaultValue >= compareAt)
                        product.EndPromotion();

                    _productRepository.DetachEntity(existentProduct);
                    product.UpdatedAt = DateTime.UtcNow;
                    if (existentProduct.DefaultValue != product.DefaultValue)
                        await MovePriceHistoryAsync(product, product.UpdatedAt.Value);
                    product.PictureAdress = SharedFunctions.EnsureEncryptedAddress(product.PictureAdress);
                    _productRepository.Update(product);
                    if (family != null &&
                        (!string.Equals(family.Name, product.Name, StringComparison.Ordinal) || family.CategoryId != product.StorefrontCategoryId))
                        productsToInvalidate.UnionWith(await SyncFamilyAsync(product));
                    await _productRepository.CommitAsync();

                    if (stockDelta != 0)
                    {
                        var movement = await ApplyStockMovementAsync(
                            product.Id,
                            product.EnterpriseId ?? Guid.Empty,
                            stockDelta,
                            EnumStockMovementType.Adjustment,
                            referenceId: null);
                        await _appDbContext.Entry(product).ReloadAsync();
                        product.StorageQuantity = movement.BalanceAfter;
                    }

                    return product;
                });

                InvalidateCachedProducts(productsToInvalidate);
                return updatedProduct;
            }
            catch (NotFoundDatabaseException)
            {
                throw;
            }
            catch (PeriodClosedException)
            {
                throw;
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InsertDatabaseException("Unexpected error while updating product.", ex);
            }
        }

        /// <summary>
        /// Both variant-group rules, as <see cref="ArgumentException"/> so a caller mistake answers
        /// 400 instead of 500. A group is a presentation grouping inside one enterprise: nothing
        /// else enforces that, and a group borrowed from another tenant would publish that tenant's
        /// rows on the same storefront card. The id is the client's to choose, so one that names another
        /// tenant's group or product is refused, whether or not that group has rows yet. The duplicate-label check is also a filtered unique
        /// index — this one exists so the common case reads as a validation failure rather than a
        /// SQL violation, and the index stays as the backstop for the concurrent write.
        /// </summary>
        /// <returns>The name and category the group's other rows carry, or null when it has none yet.</returns>
        private async Task<Family?> EnsureVariantGroupIsValidAsync(Product product)
        {
            if (product.VariantGroupId is not { } group)
                return null;

            if (await _appDbContext.Product.IgnoreQueryFilters().AnyAsync(other =>
                    (other.Id == group || other.VariantGroupId == group) && other.EnterpriseId != product.EnterpriseId)
                || await _appDbContext.ProductVariantGroup.IgnoreQueryFilters().AnyAsync(family =>
                    family.Id == group && family.EnterpriseId != product.EnterpriseId))
                throw new ArgumentException("This variant group is not valid.");

            var siblings = await _appDbContext.Product
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(other => other.VariantGroupId == product.VariantGroupId && other.Id != product.Id)
                .Select(other => new { other.VariantLabel, other.IsActive, other.Name, other.StorefrontCategoryId })
                .ToListAsync();

            if (siblings.Any(sibling => sibling.IsActive == true
                    && string.Equals(sibling.VariantLabel, product.VariantLabel, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Another variant in this group already uses that label.");

            var representative = siblings.FirstOrDefault(sibling => sibling.IsActive == true) ?? siblings.FirstOrDefault();
            return representative == null ? null : new Family(representative.Name, representative.StorefrontCategoryId);
        }

        private sealed record Family(string Name, Guid? CategoryId);

        /// <summary>
        /// The name and the Limen category are the family's (SPEC-product-variants §2, SPEC-limen-categories C4):
        /// changing them on one variant changes them on all, inactive ones included, in the same save.
        /// </summary>
        private async Task<IReadOnlyList<Guid>> SyncFamilyAsync(Product product)
        {
            var siblings = await _appDbContext.Product
                .Where(other => other.VariantGroupId == product.VariantGroupId
                    && other.EnterpriseId == product.EnterpriseId
                    && other.Id != product.Id)
                .ToListAsync();

            var now = DateTime.UtcNow;
            foreach (var sibling in siblings)
            {
                sibling.Name = product.Name;
                sibling.StorefrontCategoryId = product.StorefrontCategoryId;
                sibling.UpdatedAt = now;
            }

            return siblings.Select(sibling => sibling.Id).ToList();
        }

        private void InvalidateCachedProducts(IEnumerable<Guid> productIds)
        {
            if (_productRepository is not IProductRepository<Product> products)
                return;

            foreach (var productId in productIds)
                products.RemoveCachedProduct(productId);
        }

        /// <summary>
        /// SPEC-limen-pricing-rules §2.2: every price a product has had, with when. Saved with the change
        /// itself, so a price never moves without its history.
        /// </summary>
        private void OpenPriceHistory(Product product, DateTime from) =>
            _appDbContext.ProductPriceHistory.Add(new ProductPriceHistory
            {
                Id = Guid.NewGuid(),
                ProductId = product.Id,
                EnterpriseId = product.EnterpriseId ?? Guid.Empty,
                Price = product.DefaultValue,
                From = from,
                CreatedAt = from,
                IsActive = true
            });

        private async Task MovePriceHistoryAsync(Product product, DateTime at)
        {
            var open = await _appDbContext.ProductPriceHistory
                .Where(row => row.ProductId == product.Id && row.To == null)
                .ToListAsync();
            foreach (var row in open)
                row.To = at;
            OpenPriceHistory(product, at);
        }

        /// <summary>SPEC-limen-categories C3: only an active category without children holds products.</summary>
        public static async Task EnsureStorefrontCategoryAssignableAsync(AppDbContext context, Guid categoryId)
        {
            var node = await context.StorefrontCategory.AsNoTracking().FirstOrDefaultAsync(n => n.Id == categoryId);
            if (node == null || node.IsActive != true)
                throw new ArgumentException("Categoria não encontrada ou desativada.");
            if (await context.StorefrontCategory.AnyAsync(n => n.ParentId == categoryId))
                throw new ArgumentException($"Escolha uma categoria dentro de \"{node.Name}\": produtos ficam só nas categorias finais.");
        }

        public async Task<IReadOnlyDictionary<Guid, string>> GetStorefrontCategoryPathsAsync()
        {
            var nodes = await _appDbContext.StorefrontCategory.AsNoTracking().ToDictionaryAsync(n => n.Id);
            string PathOf(StorefrontCategory node) =>
                node.ParentId is { } parent && nodes.TryGetValue(parent, out var up) ? $"{PathOf(up)} › {node.Name}" : node.Name;
            return nodes.Values.ToDictionary(n => n.Id, PathOf);
        }

        public async Task UpdateForOrder(Order order, bool allowNegativeStock = false)
        {
            try
            {
                Log.Logger.Information($"Updating Products for Order [{order.Id}] at: {DateTime.UtcNow}");

                var orderedProducts = (order.OrderedProduct ?? Enumerable.Empty<OrderedProduct>())
                    .Where(orderedProduct => orderedProduct != null)
                    .ToList();

                if (!orderedProducts.Any())
                    return;

                var enterpriseId = order.EnterpriseId ?? Guid.Empty;
                if (enterpriseId == Guid.Empty)
                    throw new InsertDatabaseException("Order enterprise is required.");

                var productIds = orderedProducts.Select(line => line.ProductId).Distinct().ToList();
                var serviceIds = await _appDbContext.Product
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(product => product.EnterpriseId == enterpriseId && productIds.Contains(product.Id) && product.IsService)
                    .Select(product => product.Id)
                    .ToHashSetAsync();

                foreach (var orderedProduct in orderedProducts)
                {
                    await ApplyStockMovementAsync(
                        orderedProduct.ProductId,
                        enterpriseId,
                        -orderedProduct.Quantity,
                        EnumStockMovementType.Sale,
                        order.Id,
                        allowNegativeStock || serviceIds.Contains(orderedProduct.ProductId));
                }
            }
            catch (NotFoundDatabaseException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InsertDatabaseException("Unexpected error while updating product stock for order.", ex);
            }
        }

        /// <summary>
        /// The only place <see cref="Product.StorageQuantity"/> is allowed to move.
        /// </summary>
        /// <param name="quantityDelta">Signed: negative consumes stock, positive returns it.</param>
        public async Task<StockMovement> ApplyStockMovementAsync(
            Guid productId,
            Guid enterpriseId,
            decimal quantityDelta,
            EnumStockMovementType type,
            Guid? referenceId,
            bool allowNegative = false)
        {
            if (productId == Guid.Empty)
                throw new InsertDatabaseException("Product is required for a stock movement.");

            if (enterpriseId == Guid.Empty)
                throw new InsertDatabaseException("Enterprise is required for a stock movement.");

            PeriodLock.Assert(await GetClosedThroughUtcAsync(enterpriseId), DateTime.UtcNow, "This stock movement");

            if (_appDbContext.Database.CurrentTransaction != null)
                return await ApplyStockMovementCoreAsync(productId, enterpriseId, quantityDelta, type, referenceId, allowNegative);

            return await _productRepository.ExecuteInTransactionAsync(
                () => ApplyStockMovementCoreAsync(productId, enterpriseId, quantityDelta, type, referenceId, allowNegative));
        }

        /// <summary>
        /// The tenant's period lock, read without tracking. Null when nothing is closed.
        /// </summary>
        /// <remarks>
        /// ponytail: one single-column read per movement, so an order with ten lines pays for ten.
        /// It is a primary-key lookup on a tiny table; cache it per request if a profile ever
        /// disagrees.
        /// </remarks>
        private async Task<DateTime?> GetClosedThroughUtcAsync(Guid enterpriseId)
        {
            return await _appDbContext.Enterprise
                .AsNoTracking()
                .Where(x => x.Id == enterpriseId)
                .Select(x => x.ClosedThroughUtc)
                .FirstOrDefaultAsync();
        }

        private async Task<StockMovement> ApplyStockMovementCoreAsync(
            Guid productId,
            Guid enterpriseId,
            decimal quantityDelta,
            EnumStockMovementType type,
            Guid? referenceId,
            bool allowNegative)
        {
            var now = DateTime.UtcNow;

            var affectedRows = allowNegative
                ? await _appDbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE Product SET StorageQuantity = StorageQuantity + {quantityDelta}, UpdatedAt = {now} WHERE Id = {productId} AND EnterpriseId = {enterpriseId} AND IsActive = 1")
                : await _appDbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE Product SET StorageQuantity = StorageQuantity + {quantityDelta}, UpdatedAt = {now} WHERE Id = {productId} AND EnterpriseId = {enterpriseId} AND IsActive = 1 AND StorageQuantity + {quantityDelta} >= 0");

            if (affectedRows <= 0)
                throw new InsertDatabaseException(quantityDelta < 0 && !allowNegative
                    ? $"Insufficient stock for product [{productId}]."
                    : $"Product [{productId}] was not found.");

            var balanceAfter = await _appDbContext.Product
                .AsNoTracking()
                .Where(product => product.Id == productId)
                .Select(product => product.StorageQuantity)
                .FirstAsync();

            var movement = new StockMovement
            {
                Id = Guid.NewGuid(),
                ProductId = productId,
                EnterpriseId = enterpriseId,
                Quantity = quantityDelta,
                BalanceAfter = balanceAfter,
                Type = (int)type,
                ReferenceId = referenceId,
                CreatedAt = now,
                IsActive = true
            };

            _appDbContext.StockMovement.Add(movement);
            await _appDbContext.SaveChangesAsync();

            (_productRepository as IProductRepository<Product>)?.RemoveCachedProduct(productId);

            return movement;
        }

        public Product Delete(Guid id)
        {
            try
            {
                Product product = _productRepository.GetById(id);
                Product deletedProduct = new Product();

                if (product == null)
                    throw new NotFoundDatabaseException($"{nameof(Product)} was not found in database.");

                product.IsActive = false;
                product.UpdatedAt = DateTime.UtcNow;
                deletedProduct = _productRepository.Update(product);
                _productRepository.Commit();
                return deletedProduct;
            }
            catch (NotFoundDatabaseException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InsertDatabaseException("Unexpected error while updating product picture.", ex);
            }
        }

        public async Task<Product> UpdatePictureAsync(ProductPicture productPicture)
        {
            var productId = productPicture?.Product?.Id ?? Guid.Empty;
            var payloadLength = productPicture?.File?.Length ?? 0;
            var currentStage = "start";
            var bucketName = string.Empty;
            var keyName = string.Empty;
            var encryptedKeyName = string.Empty;

            try
            {
                currentStage = "validate-payload";
                if (productPicture?.Product == null)
                    throw new InsertDatabaseException("Product image payload is invalid.");

                if (string.IsNullOrWhiteSpace(productPicture.File))
                    throw new InsertDatabaseException("Product image file is required.");

                currentStage = "normalize";
                var picture = ProductPictureNormalizer.FromBase64(productPicture.File);

                currentStage = "resolve-product";
                Product? existentProduct = await _productRepository.GetByIdAsync(productPicture.Product.Id);

                if (existentProduct == null)
                    throw new NotFoundDatabaseException($"{nameof(Product)} was not found in database.");

                currentStage = "resolve-bucket";
                bucketName = SharedFunctions.GetProductBucketName(_configuration);
                if (string.IsNullOrWhiteSpace(bucketName))
                    throw new InvalidOperationException("AWS bucket name is not configured.");

                currentStage = "prepare-storage-key";
                keyName = SharedFunctions.GenerateStorageObjectKey("products", productPicture.Product.Id);
                encryptedKeyName = SharedFunctions.EnsureEncryptedAddress(keyName);

                currentStage = "get-s3-client";
                var s3Client = await GetS3ClientAsync();

                currentStage = "upload-to-s3";
                using (var stored = new MemoryStream(picture.Bytes))
                    await s3Client.CreateItemAsync(bucketName, keyName, stored);

                ProductImage? cover = null;
                string? oldPictureAddress = null;
                Product? updatedProduct = null;
                try
                {
                    currentStage = "persist-db-address";
                    updatedProduct = await _productRepository.ExecuteInTransactionAsync(async () =>
                    {
                        await _productRepository.LockForUpdateAsync(productPicture.Product.Id);
                        var target = _productRepository is IProductRepository<Product> freshProductRepository
                            ? await freshProductRepository.GetFreshByIdAsync(productPicture.Product.Id)
                            : await _appDbContext.Product.AsNoTracking()
                                .FirstOrDefaultAsync(product => product.Id == productPicture.Product.Id);
                        if (target == null)
                            throw new NotFoundDatabaseException($"{nameof(Product)} was not found in database.");
                        if (target.IsActive != true)
                            throw new NotFoundDatabaseException($"{nameof(Product)} is inactive.");

                        // Take the deletion snapshot only after locking and reloading, so a
                        // concurrent gallery move/replacement cannot make us delete its cover.
                        oldPictureAddress = target.PictureAdress;
                        target.PictureAdress = encryptedKeyName;
                        target.PictureWidth = picture.Width;
                        target.PictureHeight = picture.Height;
                        target.UpdatedAt = DateTime.UtcNow;
                        _productRepository.Update(target);
                        cover = await ReplaceCoverImageAsync(target, encryptedKeyName, picture);
                        await _productRepository.CommitAsync();
                        return target;
                    });
                }
                catch
                {
                    currentStage = "rollback-s3-after-db-failure";
                    await ForgetCoverChangeAsync(cover);
                    await s3Client.DeleteItemIfExistsAsync(bucketName, keyName);
                    throw;
                }

                currentStage = "cleanup-old-picture";
                await TryDeleteOldPictureAsync(s3Client, bucketName, oldPictureAddress);

                Log.Logger.Information(
                    "Product image upload succeeded. ProductId={ProductId} Bucket={Bucket} Key={Key} PayloadLength={PayloadLength}",
                    updatedProduct!.Id,
                    bucketName,
                    keyName,
                    payloadLength);
                return updatedProduct!;
            }
            catch (NotFoundDatabaseException)
            {
                throw;
            }
            catch (InsertDatabaseException)
            {
                throw;
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var rootError = ex.GetBaseException();
                var awsRegion = SharedFunctions.GetAWSRegion(_configuration).SystemName;

                if (rootError is AmazonServiceException amazonServiceException)
                {
                    Log.Logger.Warning(
                        ex,
                        "Product image upload failed. ProductId={ProductId} Stage={Stage} Bucket={Bucket} Key={Key} EncryptedKeyEmpty={EncryptedKeyEmpty} PayloadLength={PayloadLength} Region={Region} AwsErrorCode={AwsErrorCode} AwsStatusCode={AwsStatusCode} AwsRequestId={AwsRequestId} RootErrorType={RootErrorType} RootErrorMessage={RootErrorMessage}",
                        productId,
                        currentStage,
                        bucketName,
                        keyName,
                        string.IsNullOrWhiteSpace(encryptedKeyName),
                        payloadLength,
                        awsRegion,
                        amazonServiceException.ErrorCode,
                        (int)amazonServiceException.StatusCode,
                        amazonServiceException.RequestId,
                        rootError.GetType().Name,
                        rootError.Message);
                }
                else
                {
                    Log.Logger.Warning(
                        ex,
                        "Product image upload failed. ProductId={ProductId} Stage={Stage} Bucket={Bucket} Key={Key} EncryptedKeyEmpty={EncryptedKeyEmpty} PayloadLength={PayloadLength} Region={Region} RootErrorType={RootErrorType} RootErrorMessage={RootErrorMessage}",
                        productId,
                        currentStage,
                        bucketName,
                        keyName,
                        string.IsNullOrWhiteSpace(encryptedKeyName),
                        payloadLength,
                        awsRegion,
                        rootError.GetType().Name,
                        rootError.Message);
                }

                throw new InsertDatabaseException("Unexpected error while updating product picture.", ex);
            }
        }

        public async Task<bool> SetFamilyPictureAsync(Guid enterpriseId, Guid variantGroupId, string base64File)
        {
            var exists = await _appDbContext.Product.AsNoTracking()
                .AnyAsync(p => p.EnterpriseId == enterpriseId && p.VariantGroupId == variantGroupId && p.IsActive == true);
            if (!exists)
                return false;

            // A group id is typed by the client, so another tenant may already own a family row with it.
            if (await _appDbContext.ProductVariantGroup.IgnoreQueryFilters().AnyAsync(g => g.Id == variantGroupId && g.EnterpriseId != enterpriseId))
                return false;

            var picture = ProductPictureNormalizer.FromBase64(base64File);

            var bucketName = SharedFunctions.GetProductBucketName(_configuration);
            if (string.IsNullOrWhiteSpace(bucketName))
                throw new InvalidOperationException("AWS bucket name is not configured.");

            var keyName = SharedFunctions.GenerateStorageObjectKey("product-families", variantGroupId);
            var s3Client = await GetS3ClientAsync();
            using (var content = new MemoryStream(picture.Bytes))
                await s3Client.CreateItemAsync(bucketName, keyName, content);

            var family = await _appDbContext.ProductVariantGroup.FirstOrDefaultAsync(g => g.Id == variantGroupId && g.EnterpriseId == enterpriseId);
            var oldPictureAddress = family?.PictureAdress;
            if (family == null)
            {
                family = new ProductVariantGroup { Id = variantGroupId, EnterpriseId = enterpriseId, CreatedAt = DateTime.UtcNow, IsActive = true };
                _appDbContext.ProductVariantGroup.Add(family);
            }

            family.PictureAdress = SharedFunctions.EnsureEncryptedAddress(keyName);
            family.UpdatedAt = DateTime.UtcNow;

            try
            {
                await _appDbContext.SaveChangesAsync();
            }
            catch
            {
                await s3Client.DeleteItemIfExistsAsync(bucketName, keyName);
                throw;
            }

            if (!string.IsNullOrWhiteSpace(oldPictureAddress))
                await TryDeleteOldPictureAsync(s3Client, bucketName, oldPictureAddress);

            return true;
        }

        public async Task<string> StoreImageAsync(string folder, Guid ownerId, byte[] image)
        {
            var bucketName = SharedFunctions.GetProductBucketName(_configuration);
            if (string.IsNullOrWhiteSpace(bucketName))
                throw new InvalidOperationException("AWS bucket name is not configured.");

            var keyName = SharedFunctions.GenerateStorageObjectKey(folder, ownerId);
            var s3Client = await GetS3ClientAsync();
            using (var content = new MemoryStream(image))
                await s3Client.CreateItemAsync(bucketName, keyName, content);

            return SharedFunctions.EnsureEncryptedAddress(keyName);
        }

        public async Task DeleteImageAsync(string? address)
        {
            if (string.IsNullOrWhiteSpace(address))
                return;

            var bucketName = SharedFunctions.GetProductBucketName(_configuration);
            if (!string.IsNullOrWhiteSpace(bucketName))
                await TryDeleteOldPictureAsync(await GetS3ClientAsync(), bucketName, address);
        }

        public Task<string?> GetFamilyPictureAddressAsync(Guid enterpriseId, Guid variantGroupId) =>
            _appDbContext.ProductVariantGroup.AsNoTracking()
                .Where(g => g.Id == variantGroupId && g.EnterpriseId == enterpriseId && g.PictureAdress != null)
                .Select(g => g.PictureAdress)
                .FirstOrDefaultAsync();

        public async Task<HashSet<Guid>> FamiliesWithPictureAsync(Guid enterpriseId, IReadOnlyCollection<Guid> variantGroupIds)
        {
            if (variantGroupIds.Count == 0)
                return [];

            return (await _appDbContext.ProductVariantGroup.AsNoTracking()
                    .Where(g => g.EnterpriseId == enterpriseId && variantGroupIds.Contains(g.Id) && g.PictureAdress != null)
                    .Select(g => g.Id)
                    .ToListAsync())
                .ToHashSet();
        }

        private static async Task TryDeleteOldPictureAsync(IAmazonS3 s3Client, string bucketName, string? oldPictureAddress)
        {
            try
            {
                await s3Client.DeleteItemIfExistsAsync(bucketName, oldPictureAddress);
                if (!string.IsNullOrWhiteSpace(oldPictureAddress))
                {
                    await s3Client.DeleteItemIfExistsAsync(bucketName, ThumbnailKeyFor(oldPictureAddress, ThumbnailLongEdge));
                    await s3Client.DeleteItemIfExistsAsync(bucketName, ThumbnailKeyFor(oldPictureAddress, MediumLongEdge));
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(
                    "Unable to delete old product image from S3 after successful picture update. ErrorType={ErrorType}",
                    ex.GetType().Name);
            }
        }

        /// <summary>
        /// Get products stock body
        /// </summary>
        public async Task<string> GetProductsBodyAsync(Enterprise? enterprise)
        {
            if (enterprise == null)
                throw new ArgumentNullException(nameof(enterprise), "The enterprise is null or empty");

            IEnumerable<Product> products = await _productRepository.GetAllAsync(x => x.EnterpriseId == enterprise.Id);

            if (products == null || products?.Any() == false)
            {
                Log.Logger.Warning($"Doesn't have any products");
                return string.Empty;
            }

            return await _productReportGeneratorService.GenerateStockReportAsync(enterprise);
        }

        public async Task<string> GetPictureBase64Async(string? pictureAddress)
        {
            try
            {
                string bucketName = SharedFunctions.GetProductBucketName(_configuration);
                if (string.IsNullOrWhiteSpace(bucketName))
                    throw new InvalidOperationException("AWS bucket name is not configured.");

                var s3Client = await GetS3ClientAsync();
                return await s3Client.GetItemBase64Async(bucketName, pictureAddress);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.StatusCode == HttpStatusCode.BadRequest)
            {
                Log.Logger.Warning("Product image not found in S3.");
                return string.Empty;
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(
                    "Unable to load product image from S3. ErrorType={ErrorType}",
                    ex.GetType().Name);
                return string.Empty;
            }
        }

        /// <summary>The long edge of a stored thumbnail, in pixels.</summary>
        public const int ThumbnailLongEdge = 200;
        public const int MediumLongEdge = 480;

        /// <summary>
        /// Shrinks an encoded image so its long edge is at most <paramref name="longEdge"/>.
        /// </summary>
        public static byte[] ResizeToThumbnail(byte[] original, int longEdge)
        {
            try
            {
                using var source = SKBitmap.Decode(original);
                if (source == null)
                    return [];

                var scale = (double)longEdge / Math.Max(source.Width, source.Height);
                if (scale >= 1.0)
                    return original;

                var width = Math.Max(1, (int)Math.Round(source.Width * scale));
                var height = Math.Max(1, (int)Math.Round(source.Height * scale));

                using var resized = source.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized == null)
                    return [];

                using var image = SKImage.FromBitmap(resized);
                using var data = image.Encode(SKEncodedImageFormat.Jpeg, 80);

                return data.ToArray();
            }
            catch (Exception)
            {
                return [];
            }
        }

        public async Task<(string Base64, string? Hash)> GetThumbnailBase64Async(string? pictureAddress)
        {
            if (string.IsNullOrWhiteSpace(pictureAddress))
                return (string.Empty, null);

            try
            {
                var bucketName = SharedFunctions.GetProductBucketName(_configuration);
                if (string.IsNullOrWhiteSpace(bucketName))
                    throw new InvalidOperationException("AWS bucket name is not configured.");

                var objectKey = SharedFunctions.EnsureDecryptedAddress(pictureAddress);
                if (string.IsNullOrWhiteSpace(objectKey))
                    throw new InvalidOperationException("Product picture address is invalid.");

                var s3Client = await GetS3ClientAsync();
                return await BuildThumbnailAsync(s3Client, bucketName, objectKey);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("Unable to build product thumbnail. ErrorType={ErrorType}", ex.GetType().Name);
                return (string.Empty, null);
            }
        }

        /// <summary>
        /// The read-through cache: serves a cached thumbnail if one exists, otherwise fetches the
        /// original, resizes it and writes the result back.
        /// </summary>
        public static Task<(string Base64, string? Hash)> BuildThumbnailAsync(IAmazonS3 s3Client, string bucketName, string pictureAddress) =>
            BuildThumbnailAsync(s3Client, bucketName, pictureAddress, ThumbnailLongEdge);

        public static async Task<(string Base64, string? Hash)> BuildThumbnailAsync(IAmazonS3 s3Client, string bucketName, string pictureAddress, int longEdge)
        {
            var thumbnailKey = ThumbnailKeyFor(pictureAddress, longEdge);

            var cached = string.Empty;
            try
            {
                cached = await s3Client.GetItemBase64Async(bucketName, thumbnailKey);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.StatusCode == HttpStatusCode.BadRequest)
            {
            }

            if (!string.IsNullOrWhiteSpace(cached))
                return (cached, HashOf(cached));

            string originalBase64;
            try
            {
                originalBase64 = await s3Client.GetItemBase64Async(bucketName, pictureAddress);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.StatusCode == HttpStatusCode.BadRequest)
            {
                Log.Logger.Warning("Product image not found in S3.");
                return (string.Empty, null);
            }

            if (string.IsNullOrWhiteSpace(originalBase64))
                return (string.Empty, null);

            var thumbnail = ResizeToThumbnail(Convert.FromBase64String(originalBase64), longEdge);
            if (thumbnail.Length == 0)
                return (string.Empty, null);

            try
            {
                using var upload = new MemoryStream(thumbnail);
                await s3Client.CreateItemAsync(bucketName, thumbnailKey, upload);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("Could not cache product thumbnail. ErrorType={ErrorType}", ex.GetType().Name);
            }

            var encoded = Convert.ToBase64String(thumbnail);
            return (encoded, HashOf(encoded));
        }

        /// <summary>Where the thumbnail for an original lives. Same bucket, <c>thumb/</c> prefix.</summary>
        private static string ThumbnailKeyFor(string pictureAddress) => ThumbnailKeyFor(pictureAddress, ThumbnailLongEdge);
        private static string ThumbnailKeyFor(string pictureAddress, int longEdge) =>
            $"thumb{longEdge}/{SharedFunctions.EnsureDecryptedAddress(pictureAddress)}";

        /// <summary>
        /// Identifies the bytes a till already holds, so an unchanged image is never sent twice.
        /// </summary>
        private static string HashOf(string base64)
        {
            var digest = System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(base64));

            return "sha256:" + Convert.ToHexStringLower(digest);
        }

        private async Task<IAmazonS3> GetS3ClientAsync()
        {
            if (_s3Client != null)
                return _s3Client;

            var awsCredentials = await kmsProvider.GetAWSCredentialsAsync();
            var awsRegion = SharedFunctions.GetAWSRegion(_configuration);
            _s3Client = new AmazonS3Client(awsCredentials, awsRegion);
            return _s3Client;
        }
    }
}
