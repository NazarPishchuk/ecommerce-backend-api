using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IProductService
{
    /// <summary>
    /// A page of the public catalog. Fails with a validation error if a
    /// query parameter is invalid.
    /// </summary>
    Task<Result<PagedResult<GetProductListDto>>> GetCatalogAsync(
        GetProductsQuery query,
        CancellationToken cancellationToken);

    Task<Result<GetProductDto>> GetByIdAsync(
        int id, 
        CancellationToken cancellationToken);

    /// <summary>
    /// A page of all products, also hidden ones. Fails with a validation
    /// error if a query parameter is invalid.
    /// </summary>
    Task<Result<PagedResult<GetAdminProductListDto>>> GetAllForAdminAsync(
        GetAdminProductsQuery query,
        CancellationToken cancellationToken);

    Task<Result<GetAdminProductDto>> GetByIdForAdminAsync(
        int id,
        CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<GetSellerProductDto>>> GetAllMineAsync(
        string userId, 
        CancellationToken cancellationToken);

    Task<Result<GetSellerProductDto>> GetMineByIdAsync(
        int id,
        string userId, 
        CancellationToken cancellationToken);

    Task<Result<GetSellerProductDto>> CreateProductAsync(
        string userId,
        CreateProductDto dto,
        CancellationToken cancellationToken);

    Task<Result> UpdateProductAsync(
        int id,
        string userId,
        UpdateProductDto dto, 
        CancellationToken cancellationToken);

    /// <summary>
    /// Changes the available stock by a relative amount, so it combines
    /// correctly with sales and returns that happen at the same time.
    /// </summary>
    Task<Result> AdjustStockAsync(
        int id,
        string userId,
        AdjustProductStockDto dto,
        CancellationToken cancellationToken);

    Task<Result> ActivateProductAsync(
        int id, 
        string userId,
        CancellationToken cancellationToken);

    Task<Result> DeactivateProductAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    Task<Result> BlockProductAsync(
        int id, 
        CancellationToken cancellationToken);

    Task<Result> UnblockProductAsync(
        int id, 
        CancellationToken cancellationToken);
}
