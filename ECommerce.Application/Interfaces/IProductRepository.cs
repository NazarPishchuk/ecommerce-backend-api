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

    void Add(Product product);
}

