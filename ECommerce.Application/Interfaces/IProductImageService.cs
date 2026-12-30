using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IProductImageService
{
    /// <summary>Adds or replaces the image of the seller's product.</summary>
    Task<Result<ProductImageDto>> ReplaceAsync(
        int productId,
        string userId,
        Stream file,
        long fileLength,
        CancellationToken cancellationToken);

    /// <summary>Removes the image. Succeeds if the product has none.</summary>
    Task<Result> RemoveAsync(
        int productId,
        string userId,
        CancellationToken cancellationToken);
}
