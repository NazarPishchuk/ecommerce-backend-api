using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Products;
using ECommerce.Domain.Entities;

namespace ECommerce.Application.Interfaces;

public interface IProductRepository
{
    /// <summary>
    /// A page of the public catalog: visible products only (active, not
    /// blocked, owned by a seller who is not banned), filtered, sorted and
    /// paged in the database.
    /// </summary>
    Task<PagedResult<GetProductListDto>> GetCatalogPageAsync(
        ProductCatalogFilter filter,
        PageRequest page,
        CancellationToken cancellationToken);

    /// <summary>A page of all products, also hidden ones, newest first.</summary>
    Task<PagedResult<GetAdminProductListDto>> GetAdminPageAsync(
        AdminProductFilter filter,
        PageRequest page,
        CancellationToken cancellationToken);

    /// <summary>Any product, also a hidden one.</summary>
    Task<GetAdminProductDto?> GetAdminByIdAsync(
        int id,
        CancellationToken cancellationToken);

    Task<Product?> GetByIdAsync(
        int id, 
        CancellationToken cancellationToken);

    Task<Product?> GetByIdForUpdateAsync(
        int id,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<Product>> GetAllMineAsync(
        int sellerProfileId,
        CancellationToken cancellationToken);

    Task<Product?> GetMineByIdAsync(
        int id,
        int sellerProfileId,
        CancellationToken cancellationToken);

    Task<Product?> GetMineByIdForUpdateAsync(
        int id,
        int sellerProfileId,
        CancellationToken cancellationToken);

    Task DeactivateBySellerProfileIdAsync(
        int sellerProfileId,
        CancellationToken cancellationToken);

    Task DetachFromSellerProfileAsync(
        int sellerProfileId,
        CancellationToken cancellationToken);

    Task<bool> TryDecreaseStockAsync(
        int productId,
        int quantity,
        CancellationToken cancellationToken);

    Task IncreaseStockAsync(
        int productId,
        int quantity,
        CancellationToken cancellationToken);

    /// <summary>
    /// Adds <paramref name="adjustment"/> (not 0, may be negative) to the
    /// available stock of the seller's product. The caller must run it in a
    /// transaction and roll back if it returns false: the product is not the
    /// seller's, the stock would become negative, or the available stock plus
    /// the units that pending seller orders can still return would exceed
    /// <see cref="int.MaxValue"/>.
    /// </summary>
    Task<bool> TryAdjustStockAsync(
        int id,
        int sellerProfileId,
        int adjustment,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets the image of the seller's product if it still is
    /// <paramref name="previousImageUrl"/>; returns false otherwise.
    /// </summary>
    Task<bool> TryReplaceImageUrlAsync(
        int id,
        int sellerProfileId,
        string? previousImageUrl,
        string? newImageUrl,
        CancellationToken cancellationToken);

    void Add(Product product);
}

