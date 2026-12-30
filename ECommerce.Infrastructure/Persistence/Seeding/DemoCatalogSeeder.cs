using ECommerce.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ECommerce.Infrastructure.Persistence.Seeding;

/// <summary>
/// Adds the missing products of <see cref="DemoCatalog"/> to the stores of the
/// demo sellers. Only inserts, never changes an existing product or category.
/// Runs after <see cref="DemoDataSeeder"/>.
/// </summary>
public sealed class DemoCatalogSeeder(
    ECommerceDbContext dbContext,
    ILogger<DemoCatalogSeeder> logger)
{
    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        var missing = await GetMissingProductsAsync(cancellationToken);

        if (missing.Count == 0)
            return;

        var storeIds = await GetAvailableStoreIdsAsync(cancellationToken);

        foreach (var skipped in missing
            .Where(item => !storeIds.ContainsKey(item.Category.Seller.UserId))
            .GroupBy(item => item.Category.Seller))
        {
            logger.LogWarning(
                "{Count} demo products of {Email} were not created: the store is missing or its seller is banned.",
                skipped.Count(),
                skipped.Key.Email);
        }

        missing.RemoveAll(item => !storeIds.ContainsKey(item.Category.Seller.UserId));

        if (missing.Count == 0)
            return;

        var categories = await GetOrAddCategoriesAsync(
            missing.Select(item => item.Category.Name).Distinct(),
            cancellationToken);

        foreach (var (category, product) in missing)
        {
            dbContext.Products.Add(new Product
            {
                Name = product.Name,
                Description = product.Description,
                Price = product.Price,
                Quantity = product.Quantity,
                ImageUrl = product.ImageUrl,
                SeedKey = product.SeedKey,
                Category = categories[Normalize(category.Name)],
                SellerProfileId = storeIds[category.Seller.UserId],
                IsActive = true,
                IsBlocked = false
            });
        }

        // One transaction: categories and products are stored together or not at all.
        await dbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation("{Count} demo products were created.", missing.Count);
    }

    /// <summary>
    /// The seed key identifies a demo product because users cannot set or
    /// change it, unlike the image. The seller is not compared: deleting a store detaches its
    /// products, and they must not be created again for a new store.
    /// </summary>
    private async Task<List<(DemoCategory Category, DemoProduct Product)>> GetMissingProductsAsync(
        CancellationToken cancellationToken)
    {
        // The first product of every category, then the second and so on, so
        // that the newest products come from different sellers.
        var all = DemoCatalog.Categories
            .SelectMany(category => category.Products.Select(
                (product, position) => (Category: category, Product: product, Position: position)))
            .OrderBy(item => item.Position)
            .Select(item => (item.Category, item.Product))
            .ToList();

        var seedKeys = all.Select(item => item.Product.SeedKey).ToList();

        var existing = await dbContext.Products
            .Where(product => product.SeedKey != null && seedKeys.Contains(product.SeedKey))
            .Select(product => product.SeedKey!)
            .ToListAsync(cancellationToken);

        all.RemoveAll(item => existing.Contains(item.Product.SeedKey));

        return all;
    }

    /// <summary>Store ids of the demo sellers that are not banned, by user id.</summary>
    private Task<Dictionary<string, int>> GetAvailableStoreIdsAsync(CancellationToken cancellationToken)
    {
        var userIds = DemoCatalog.Categories
            .Select(category => category.Seller.UserId)
            .Distinct()
            .ToList();

        return (
            from store in dbContext.SellerProfiles
            join user in dbContext.Users on store.UserId equals user.Id
            where userIds.Contains(user.Id) && !user.IsSellerBanned
            select new { store.UserId, store.Id })
            .ToDictionaryAsync(store => store.UserId, store => store.Id, cancellationToken);
    }

    /// <summary>Tracked categories by normalized name.</summary>
    private async Task<Dictionary<string, Category>> GetOrAddCategoriesAsync(
        IEnumerable<string> names,
        CancellationToken cancellationToken)
    {
        var namesByKey = names.ToDictionary(Normalize);
        var keys = namesByKey.Keys.ToList();

        var categories = await dbContext.Categories
            .Where(category => keys.Contains(category.NormalizedName))
            .ToDictionaryAsync(category => category.NormalizedName, cancellationToken);

        foreach (var (key, name) in namesByKey)
        {
            if (categories.ContainsKey(key))
                continue;

            var category = new Category { Name = name, NormalizedName = key };
            dbContext.Categories.Add(category);
            categories.Add(key, category);
        }

        return categories;
    }

    // The same rule as in CategoryMappingProfile.
    private static string Normalize(string name) => name.Trim().ToUpperInvariant();
}
