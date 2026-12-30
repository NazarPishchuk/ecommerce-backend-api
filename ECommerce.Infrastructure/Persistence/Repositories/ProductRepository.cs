using AutoMapper;
using AutoMapper.QueryableExtensions;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Products;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public class ProductRepository(
    ECommerceDbContext dbContext,
    IConfigurationProvider mapperConfiguration) : IProductRepository
{
    public Task<PagedResult<GetProductListDto>> GetCatalogPageAsync(
        ProductCatalogFilter filter,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Products
            .AsNoTracking()
            .TagWith(ProductQueryTags.Catalog)
            .Where(x =>
                x.IsActive &&
                !x.IsBlocked &&
                x.SellerProfileId.HasValue &&
                dbContext.Users.Any(
                    user =>
                        user.Id == x.SellerProfile!.UserId &&
                        !user.IsSellerBanned));

        if (filter.Search is { } search)
            query = query.Where(x => x.Name.Contains(search));

        if (filter.CategoryId is { } categoryId)
            query = query.Where(x => x.CategoryId == categoryId);

        if (filter.SellerProfileId is { } sellerProfileId)
            query = query.Where(x => x.SellerProfileId == sellerProfileId);

        if (filter.MinPrice is { } minPrice)
            query = query.Where(x => x.Price >= minPrice);

        if (filter.MaxPrice is { } maxPrice)
            query = query.Where(x => x.Price <= maxPrice);

        if (filter.InStock is { } inStock)
            query = inStock
                ? query.Where(x => x.Quantity > 0)
                : query.Where(x => x.Quantity == 0);

        var ordered = filter.Sort switch
        {
            ProductSort.Newest => query.OrderByDescending(x => x.Id),
            ProductSort.PriceAsc => query.OrderBy(x => x.Price).ThenBy(x => x.Id),
            ProductSort.PriceDesc => query.OrderByDescending(x => x.Price).ThenBy(x => x.Id),
            ProductSort.Name => query.OrderBy(x => x.Name).ThenBy(x => x.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(filter), filter.Sort, "Unknown product sort.")
        };

        return ordered
            .ProjectTo<GetProductListDto>(mapperConfiguration)
            .ToPagedResultAsync(page, cancellationToken);
    }

    public Task<PagedResult<GetAdminProductListDto>> GetAdminPageAsync(
        AdminProductFilter filter,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Products.AsNoTracking();

        if (filter.Search is { } search)
            query = query.Where(x => x.Name.Contains(search));

        if (filter.CategoryId is { } categoryId)
            query = query.Where(x => x.CategoryId == categoryId);

        if (filter.SellerProfileId is { } sellerProfileId)
            query = query.Where(x => x.SellerProfileId == sellerProfileId);

        if (filter.Status is { } status)
            query = query.Where(ProductStatusExpressions.Has(status));

        return ProjectForAdmin<GetAdminProductListDto>(query.OrderByDescending(x => x.Id))
            .ToPagedResultAsync(page, cancellationToken);
    }

    public Task<GetAdminProductDto?> GetAdminByIdAsync(
        int id,
        CancellationToken cancellationToken)
    {
        return ProjectForAdmin<GetAdminProductDto>(
                dbContext.Products.AsNoTracking().Where(x => x.Id == id))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Passes the banned users to the mapping, as a subquery.</summary>
    private IQueryable<TDto> ProjectForAdmin<TDto>(IQueryable<Product> products)
    {
        var bannedUserIds = dbContext.Users
            .Where(user => user.IsSellerBanned)
            .Select(user => user.Id);

        return products.ProjectTo<TDto>(mapperConfiguration, new { bannedUserIds });
    }

    public async Task<Product?> GetByIdAsync(
        int id, 
        CancellationToken cancellationToken)
    {
        return await dbContext.Products
            .AsNoTracking()
            .Include(x => x.SellerProfile)
            .Include(x => x.Category)
            .FirstOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.IsActive &&
                    !x.IsBlocked &&
                    x.SellerProfileId.HasValue &&
                    dbContext.Users.Any(
                        user =>
                            user.Id == x.SellerProfile!.UserId &&
                            !user.IsSellerBanned),
                cancellationToken);
    }

    public async Task<Product?> GetByIdForUpdateAsync(
        int id,
        CancellationToken cancellationToken)
    {
        return await dbContext.Products
            .FirstOrDefaultAsync(x => x.Id == id,
                                 cancellationToken);
    }

    public async Task<IReadOnlyList<Product>> GetAllMineAsync(
        int sellerProfileId, 
        CancellationToken cancellationToken)
    {
        return await dbContext.Products
            .AsNoTracking()
            .Include(x => x.Category)
            .Where(x => x.SellerProfileId == sellerProfileId)
            .ToListAsync(cancellationToken);
    }

    public async Task<Product?> GetMineByIdAsync(
        int id, 
        int sellerProfileId, 
        CancellationToken cancellationToken)
    {
        return await dbContext.Products
            .AsNoTracking()
            .Include(x => x.Category)
            .FirstOrDefaultAsync(x => x.SellerProfileId == sellerProfileId
                                 && x.Id == id, cancellationToken);
    }

    public async Task<Product?> GetMineByIdForUpdateAsync(
        int id, 
        int sellerProfileId, 
        CancellationToken cancellationToken)
    {
        return await dbContext.Products
            .FirstOrDefaultAsync(x => x.SellerProfileId == sellerProfileId
                                 && x.Id == id, cancellationToken);
    }

    public async Task DeactivateBySellerProfileIdAsync(
        int sellerProfileId,
        CancellationToken cancellationToken)
    {
        await dbContext.Products
            .Where(product => product.SellerProfileId == sellerProfileId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    product => product.IsActive,
                    false),
                cancellationToken);
    }

    public async Task DetachFromSellerProfileAsync(
        int sellerProfileId,
        CancellationToken cancellationToken)
    {
        await dbContext.Products
            .Where(product => product.SellerProfileId == sellerProfileId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    product => product.SellerProfileId,
                    (int?)null),
                cancellationToken);
    }

    public async Task<bool> TryDecreaseStockAsync(
            int productId,
            int quantity,
            CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.Products
            .Where(product =>
                product.Id == productId &&
                product.IsActive &&
                !product.IsBlocked &&
                product.SellerProfileId.HasValue &&
                dbContext.Users.Any(
                    user =>
                        user.Id == product.SellerProfile!.UserId &&
                        !user.IsSellerBanned) &&
                product.Quantity >= quantity)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    product => product.Quantity,
                    product => product.Quantity - quantity),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task IncreaseStockAsync(
        int productId,
        int quantity,
        CancellationToken cancellationToken)
    {
        await dbContext.Products
            .Where(x => x.Id == productId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    x => x.Quantity,
                    x => x.Quantity + quantity),
                cancellationToken);
    }

    /// <remarks>
    /// Invariant: available stock + units of pending seller orders (they can
    /// still be cancelled or rejected, paid or not) &lt;= int.MaxValue, so
    /// <see cref="IncreaseStockAsync"/> can always return them. Only a positive
    /// adjustment raises that total. The statement order matters:
    /// <list type="number">
    /// <item>Settled units are read before the product is locked. Cancel and
    /// reject lock the seller order first and the product second, so reading
    /// seller orders under the product lock could deadlock if the database
    /// does not use READ_COMMITTED_SNAPSHOT. Settled seller orders never
    /// become pending again, so an old value only makes the check
    /// stricter.</item>
    /// <item>The update locks the product. Checkout decreases stock before it
    /// inserts order items, so from here on every checkout of this product is
    /// either committed and counted below, or waits for this transaction.</item>
    /// <item>Order items are read without their seller orders; cancel, reject
    /// and confirm never lock them.</item>
    /// </list>
    /// </remarks>
    public async Task<bool> TryAdjustStockAsync(
        int id,
        int sellerProfileId,
        int adjustment,
        CancellationToken cancellationToken)
    {
        var orderedItems = dbContext.OrderItems
            .Where(item => item.ProductId == id);

        var settledUnits = adjustment > 0
            ? await orderedItems
                .TagWith(OrderQueryTags.SettledUnits)
                .Where(item => item.SellerOrder.Status != SellerOrderStatus.Pending)
                .SumAsync(item => (long)item.Quantity, cancellationToken)
            : 0;

        // The bounds are computed here, so no SQL expression can overflow:
        // the update only adds to a quantity that leaves room for it.
        var minQuantity = (int)Math.Max(0L, -(long)adjustment);
        var maxQuantity = (int)Math.Min(int.MaxValue, int.MaxValue - (long)adjustment);

        var affectedRows = await dbContext.Products
            .Where(product =>
                product.Id == id &&
                product.SellerProfileId == sellerProfileId &&
                product.Quantity >= minQuantity &&
                product.Quantity <= maxQuantity)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    product => product.Quantity,
                    product => product.Quantity + adjustment),
                cancellationToken);

        if (affectedRows != 1)
            return false;

        if (adjustment < 0)
            return true;

        // A projection reads the row just updated, never a tracked entity.
        var availableUnits = await dbContext.Products
            .Where(product => product.Id == id)
            .Select(product => (long)product.Quantity)
            .SingleAsync(cancellationToken);

        var orderedUnits = await orderedItems
            .SumAsync(item => (long)item.Quantity, cancellationToken);

        return availableUnits + (orderedUnits - settledUnits) <= int.MaxValue;
    }

    public async Task<bool> TryReplaceImageUrlAsync(
        int id,
        int sellerProfileId,
        string? previousImageUrl,
        string? newImageUrl,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.Products
            .Where(product =>
                product.Id == id &&
                product.SellerProfileId == sellerProfileId &&
                product.ImageUrl == previousImageUrl)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    product => product.ImageUrl,
                    newImageUrl),
                cancellationToken);

        return affectedRows == 1;
    }

    public void Add(Product product)
    {
        dbContext.Products.Add(product);
    }
}
