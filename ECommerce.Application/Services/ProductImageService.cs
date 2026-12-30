using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Products;
using ECommerce.Application.Results;
using Microsoft.Extensions.Logging;

namespace ECommerce.Application.Services;

public class ProductImageService(
    IProductRepository productRepository,
    ISellerProfileRepository sellerProfileRepository,
    IImageProcessor imageProcessor,
    IProductImageStorage imageStorage,
    ILogger<ProductImageService> logger) : IProductImageService
{
    private static readonly Error NotFound = new(
        "Product.NotFound",
        ErrorType.NotFound,
        "Product with this id was not found.");

    private static readonly Error Changed = new(
        "Product.ImageChanged",
        ErrorType.Conflict,
        "The product was changed by another request. Please try again.");

    public async Task<Result<ProductImageDto>> ReplaceAsync(
        int productId,
        string userId,
        Stream file,
        long fileLength,
        CancellationToken cancellationToken)
    {
        // Checked before decoding: a request for someone else's product must
        // not cost the CPU time and memory of processing an image.
        var target = await FindAsync(productId, userId, cancellationToken);

        if (target is null)
            return Result<ProductImageDto>.Failure(NotFound);

        if (fileLength > ProductImageRules.MaxFileBytes)
            return Result<ProductImageDto>.Failure(ProductImageRules.TooLarge);

        var webp = await imageProcessor.ConvertToWebpAsync(file, cancellationToken);

        if (webp.IsFailure)
            return Result<ProductImageDto>.Failure(webp.Error!);

        var newUrl = await imageStorage.SaveAsync(webp.Value!, cancellationToken);

        bool replaced;
        try
        {
            // Not cancellable: from here on the file and the row belong together.
            replaced = await productRepository.TryReplaceImageUrlAsync(
                productId,
                target.SellerProfileId,
                target.ImageUrl,
                newUrl,
                CancellationToken.None);
        }
        catch
        {
            // The update may have been committed. An unused file is harmless,
            // a product that points to a deleted file is not.
            logger.LogWarning(
                "It is unknown whether product {ProductId} uses the new image {ImageUrl}; the file is kept.",
                productId,
                newUrl);
            throw;
        }

        if (!replaced)
        {
            await imageStorage.DeleteAsync(newUrl);
            return Result<ProductImageDto>.Failure(Changed);
        }

        await imageStorage.DeleteAsync(target.ImageUrl);

        return Result<ProductImageDto>.Success(new ProductImageDto { ImageUrl = newUrl });
    }

    public async Task<Result> RemoveAsync(
        int productId,
        string userId,
        CancellationToken cancellationToken)
    {
        var target = await FindAsync(productId, userId, cancellationToken);

        if (target is null)
            return Result.Failure(NotFound);

        if (target.ImageUrl is null)
            return Result.Success();

        var removed = await productRepository.TryReplaceImageUrlAsync(
            productId,
            target.SellerProfileId,
            target.ImageUrl,
            newImageUrl: null,
            CancellationToken.None);

        if (!removed)
            return Result.Failure(Changed);

        await imageStorage.DeleteAsync(target.ImageUrl);

        return Result.Success();
    }

    /// <summary>The seller's product, or null if it is missing or not the seller's.</summary>
    private async Task<Target?> FindAsync(
        int productId,
        string userId,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByUserIdAsNoTrackingAsync(
            userId,
            cancellationToken)
            ?? throw new InvalidOperationException(
                "User with Seller role does not have a seller profile.");

        var product = await productRepository.GetMineByIdAsync(
            productId,
            sellerProfile.Id,
            cancellationToken);

        return product is null
            ? null
            : new Target(sellerProfile.Id, product.ImageUrl);
    }

    private sealed record Target(int SellerProfileId, string? ImageUrl);
}
