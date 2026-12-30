using System.Collections.Concurrent;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Products;
using ECommerce.Domain.Entities;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// Stock faults shared by every scope of one <see cref="ApiTestHost"/>:
/// returning stock to a listed product throws, and every successful
/// return is recorded in call order.
/// </summary>
public sealed class StockFaults
{
    private readonly ConcurrentDictionary<int, byte> _failingProducts = new();
    private ConcurrentQueue<int> _increasedProducts = new();

    public IReadOnlyList<int> IncreasedProducts => _increasedProducts.ToList();

    public void FailStockReturnOf(params int[] productIds)
    {
        foreach (var productId in productIds)
            _failingProducts[productId] = 0;
    }

    public void Reset()
    {
        _failingProducts.Clear();
        _increasedProducts = new ConcurrentQueue<int>();
    }

    internal void BeforeIncrease(int productId)
    {
        if (_failingProducts.ContainsKey(productId))
        {
            throw new InvalidOperationException(
                $"Simulated failure while returning stock of product {productId}.");
        }
    }

    internal void Increased(int productId) => _increasedProducts.Enqueue(productId);
}

/// <summary>
/// Decorates the real repository and applies <see cref="StockFaults"/>
/// to <see cref="IProductRepository.IncreaseStockAsync"/>.
/// </summary>
public sealed class FaultyProductRepository(
    IProductRepository inner,
    StockFaults faults) : IProductRepository
{
    public async Task IncreaseStockAsync(
        int productId,
        int quantity,
        CancellationToken cancellationToken)
    {
        faults.BeforeIncrease(productId);

        await inner.IncreaseStockAsync(productId, quantity, cancellationToken);

        faults.Increased(productId);
    }

    public Task<PagedResult<GetProductListDto>> GetCatalogPageAsync(
        ProductCatalogFilter filter,
        PageRequest page,
        CancellationToken cancellationToken) =>
        inner.GetCatalogPageAsync(filter, page, cancellationToken);

    public Task<PagedResult<GetAdminProductListDto>> GetAdminPageAsync(
        AdminProductFilter filter,
        PageRequest page,
        CancellationToken cancellationToken) =>
        inner.GetAdminPageAsync(filter, page, cancellationToken);

    public Task<GetAdminProductDto?> GetAdminByIdAsync(int id, CancellationToken cancellationToken) =>
        inner.GetAdminByIdAsync(id, cancellationToken);

    public Task<Product?> GetByIdAsync(int id, CancellationToken cancellationToken) =>
        inner.GetByIdAsync(id, cancellationToken);

    public Task<Product?> GetByIdForUpdateAsync(int id, CancellationToken cancellationToken) =>
        inner.GetByIdForUpdateAsync(id, cancellationToken);

    public Task<IReadOnlyList<Product>> GetAllMineAsync(
        int sellerProfileId,
        CancellationToken cancellationToken) =>
        inner.GetAllMineAsync(sellerProfileId, cancellationToken);

    public Task<Product?> GetMineByIdAsync(
        int id,
        int sellerProfileId,
        CancellationToken cancellationToken) =>
        inner.GetMineByIdAsync(id, sellerProfileId, cancellationToken);

    public Task<Product?> GetMineByIdForUpdateAsync(
        int id,
        int sellerProfileId,
        CancellationToken cancellationToken) =>
        inner.GetMineByIdForUpdateAsync(id, sellerProfileId, cancellationToken);

    public Task DeactivateBySellerProfileIdAsync(
        int sellerProfileId,
        CancellationToken cancellationToken) =>
        inner.DeactivateBySellerProfileIdAsync(sellerProfileId, cancellationToken);

    public Task DetachFromSellerProfileAsync(
        int sellerProfileId,
        CancellationToken cancellationToken) =>
        inner.DetachFromSellerProfileAsync(sellerProfileId, cancellationToken);

    public Task<bool> TryDecreaseStockAsync(
        int productId,
        int quantity,
        CancellationToken cancellationToken) =>
        inner.TryDecreaseStockAsync(productId, quantity, cancellationToken);

    public Task<bool> TryAdjustStockAsync(
        int id,
        int sellerProfileId,
        int adjustment,
        CancellationToken cancellationToken) =>
        inner.TryAdjustStockAsync(id, sellerProfileId, adjustment, cancellationToken);

    public Task<bool> TryReplaceImageUrlAsync(
        int id,
        int sellerProfileId,
        string? previousImageUrl,
        string? newImageUrl,
        CancellationToken cancellationToken) =>
        inner.TryReplaceImageUrlAsync(id, sellerProfileId, previousImageUrl, newImageUrl, cancellationToken);

    public void Add(Product product) => inner.Add(product);
}
