using AutoMapper;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Products;
using ECommerce.Application.Results;
using ECommerce.Domain.Entities;

namespace ECommerce.Application.Services;

public class ProductService(IUnitOfWork unitOfWork,
                            ICategoryRepository categoryRepository,
                            IProductRepository productRepository,
                            ISellerProfileRepository sellerProfileRepository,
                            IMapper mapper) : IProductService
{
    public async Task<Result> ActivateProductAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await GetSellerProfileAsync(
            userId, 
            cancellationToken);

        var product = await productRepository.GetMineByIdForUpdateAsync(
            id, 
            sellerProfile.Id, 
            cancellationToken);

        if (product is null)
        {
            return Result.Failure(new Error(
                "Product.NotFound",
                ErrorType.NotFound,
                "Product with this id was not found."));
        }

        if (product.IsBlocked)
        {
            return Result.Failure(new Error(
                "Product.Blocked",
                ErrorType.Forbidden,
                "Blocked product cannot be activated."));
        }

        product.IsActive = true;

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result> BlockProductAsync(
        int id, 
        CancellationToken cancellationToken)
    {
        var product = await productRepository.GetByIdForUpdateAsync(
            id, 
            cancellationToken);

        if(product is null)
        {
            return Result.Failure(new Error(
                "Product.NotFound",
                ErrorType.NotFound,
                "Product with this id was not found."));
        }

        product.IsBlocked = true;

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result<GetSellerProductDto>> CreateProductAsync(
        string userId,
        CreateProductDto dto, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await GetSellerProfileAsync(userId, cancellationToken);

        var category = await categoryRepository.GetByIdAsync(
            dto.CategoryId,
            cancellationToken);

        if (category is null)
        {
            return Result<GetSellerProductDto>.Failure(
                new Error(
                    "Category.NotFound",
                    ErrorType.NotFound,
                    "Category was not found."));
        }

        var product = mapper.Map<Product>(dto);

        product.SellerProfileId = sellerProfile.Id;
        product.IsActive = true;
        product.IsBlocked = false;

        product.Category = category;

        productRepository.Add(product);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        var productDto = mapper.Map<GetSellerProductDto>(product);

        return Result<GetSellerProductDto>.Success(productDto);
    }

    public async Task<Result> DeactivateProductAsync(
        int id, 
        string userId, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await GetSellerProfileAsync(
            userId,
            cancellationToken);

        var product = await productRepository.GetMineByIdForUpdateAsync(
            id,
            sellerProfile.Id,
            cancellationToken);

        if (product is null)
        {
            return Result.Failure(new Error(
                "Product.NotFound",
                ErrorType.NotFound,
                "Product with this id was not found."));
        }

        product.IsActive = false;

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
    

    public async Task<Result<PagedResult<GetProductListDto>>> GetCatalogAsync(
        GetProductsQuery query,
        CancellationToken cancellationToken)
    {
        var page = PageRequest.Create(query.Page, query.PageSize);

        if (page.IsFailure)
        {
            return Result<PagedResult<GetProductListDto>>.Failure(page.Error!);
        }

        var filter = CreateCatalogFilter(query);

        if (filter.IsFailure)
        {
            return Result<PagedResult<GetProductListDto>>.Failure(filter.Error!);
        }

        var products = await productRepository.GetCatalogPageAsync(
            filter.Value!,
            page.Value!,
            cancellationToken);

        return Result<PagedResult<GetProductListDto>>.Success(products);
    }

    private static readonly Dictionary<string, ProductSort> CatalogSorts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["newest"] = ProductSort.Newest,
            ["priceAsc"] = ProductSort.PriceAsc,
            ["priceDesc"] = ProductSort.PriceDesc,
            ["name"] = ProductSort.Name
        };

    private static Result<ProductCatalogFilter> CreateCatalogFilter(
        GetProductsQuery query)
    {
        static Result<ProductCatalogFilter> Invalid(string code, string message) =>
            Result<ProductCatalogFilter>.Failure(
                new Error(code, ErrorType.Validation, message));

        var search = string.IsNullOrWhiteSpace(query.Search)
            ? null
            : query.Search.Trim();

        if (search?.Length > ProductCatalogFilter.MaxSearchLength)
        {
            return Invalid(
                "Products.InvalidSearch",
                $"Search must be at most {ProductCatalogFilter.MaxSearchLength} characters.");
        }

        if (query.CategoryId < 1)
        {
            return Invalid(
                "Products.InvalidCategoryId",
                "Category id must be 1 or greater.");
        }

        if (query.SellerProfileId < 1)
        {
            return Invalid(
                "Products.InvalidSellerProfileId",
                "Seller profile id must be 1 or greater.");
        }

        if (query.MinPrice is < 0 or > ProductCatalogFilter.MaxStoredPrice ||
            query.MaxPrice is < 0 or > ProductCatalogFilter.MaxStoredPrice)
        {
            return Invalid(
                "Products.InvalidPrice",
                $"Prices must be between 0 and {ProductCatalogFilter.MaxStoredPrice}.");
        }

        if (query.MinPrice > query.MaxPrice)
        {
            return Invalid(
                "Products.InvalidPriceRange",
                "Minimum price must not be greater than maximum price.");
        }

        var sort = ProductSort.Newest;

        if (query.Sort is not null &&
            !CatalogSorts.TryGetValue(query.Sort, out sort))
        {
            return Invalid(
                "Products.InvalidSort",
                $"Sort must be one of: {string.Join(", ", CatalogSorts.Keys)}.");
        }

        // Prices are stored with two decimals: rounding the bounds inwards
        // keeps the result exact (price >= 10.001 is price >= 10.01).
        return Result<ProductCatalogFilter>.Success(new ProductCatalogFilter(
            search,
            query.CategoryId,
            query.SellerProfileId,
            query.MinPrice is { } min ? Math.Ceiling(min * 100) / 100 : null,
            query.MaxPrice is { } max ? Math.Floor(max * 100) / 100 : null,
            query.InStock,
            sort));
    }

    public async Task<Result<GetProductDto>> GetByIdAsync(
        int id, 
        CancellationToken cancellationToken)
    {
        var product = await productRepository.GetByIdAsync(id, cancellationToken);

        if(product is null)
        {
            return Result<GetProductDto>.Failure(
                new Error(
                    "Product.NotFound",
                    ErrorType.NotFound,
                    "Product with this id was not found."));
        }

        var productDto = mapper.Map<GetProductDto>(product);

        return Result<GetProductDto>.Success(productDto);
    }

    public async Task<Result<PagedResult<GetAdminProductListDto>>> GetAllForAdminAsync(
        GetAdminProductsQuery query,
        CancellationToken cancellationToken)
    {
        var page = PageRequest.Create(query.Page, query.PageSize);

        if (page.IsFailure)
        {
            return Result<PagedResult<GetAdminProductListDto>>.Failure(page.Error!);
        }

        // The filters shared with the public catalog follow its rules.
        var catalogFilter = CreateCatalogFilter(new GetProductsQuery
        {
            Search = query.Search,
            CategoryId = query.CategoryId,
            SellerProfileId = query.SellerProfileId
        });

        if (catalogFilter.IsFailure)
        {
            return Result<PagedResult<GetAdminProductListDto>>.Failure(catalogFilter.Error!);
        }

        AdminProductStatus? status = null;

        if (query.Status is not null)
        {
            if (!EnumNames.TryParse<AdminProductStatus>(query.Status, out var parsed))
            {
                return Result<PagedResult<GetAdminProductListDto>>.Failure(new Error(
                    "Products.InvalidStatus",
                    ErrorType.Validation,
                    $"Status must be one of: {EnumNames.List<AdminProductStatus>()}."));
            }

            status = parsed;
        }

        var products = await productRepository.GetAdminPageAsync(
            new AdminProductFilter(
                catalogFilter.Value!.Search,
                catalogFilter.Value.CategoryId,
                catalogFilter.Value.SellerProfileId,
                status),
            page.Value!,
            cancellationToken);

        return Result<PagedResult<GetAdminProductListDto>>.Success(products);
    }

    public async Task<Result<GetAdminProductDto>> GetByIdForAdminAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var product = await productRepository.GetAdminByIdAsync(id, cancellationToken);

        if (product is null)
        {
            return Result<GetAdminProductDto>.Failure(
                new Error(
                    "Product.NotFound",
                    ErrorType.NotFound,
                    "Product with this id was not found."));
        }

        return Result<GetAdminProductDto>.Success(product);
    }

    public async Task<Result<IReadOnlyList<GetSellerProductDto>>> GetAllMineAsync(
        string userId, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await GetSellerProfileAsync(userId, cancellationToken);

        var products = await productRepository.GetAllMineAsync(
            sellerProfile.Id, 
            cancellationToken);

        var producsDto = mapper.Map<IReadOnlyList<GetSellerProductDto>>(products);

        return Result<IReadOnlyList<GetSellerProductDto>>.Success(producsDto);
    }

    public async Task<Result<GetSellerProductDto>> GetMineByIdAsync(
        int id,
        string userId, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await GetSellerProfileAsync(userId, cancellationToken);

        var products = await productRepository.GetMineByIdAsync(
            id,
            sellerProfile.Id,
            cancellationToken);

        if (products is null)
        {
            return Result<GetSellerProductDto>.Failure(
                new Error(
                    "Product.NotFound",
                    ErrorType.NotFound,
                    "Product with this id was not found."));
        }

        var productsDto = mapper.Map<GetSellerProductDto>(products);

        return Result<GetSellerProductDto>.Success(productsDto);
    }

    public async Task<Result> UnblockProductAsync(
        int id, 
        CancellationToken cancellationToken)
    {
        var product = await productRepository.GetByIdForUpdateAsync(
            id,
            cancellationToken);

        if (product is null)
        {
            return Result.Failure(new Error(
                "Product.NotFound",
                ErrorType.NotFound,
                "Product with this id was not found."));
        }

        product.IsBlocked = false;

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result> UpdateProductAsync(
        int id, 
        string userId,
        UpdateProductDto dto, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await GetSellerProfileAsync(userId, cancellationToken);

        var product = await productRepository.GetMineByIdForUpdateAsync(
            id, 
            sellerProfile.Id, 
            cancellationToken);

        if(product is null)
        {
            return Result.Failure(new Error(
                "Product.NotFound",
                ErrorType.NotFound,
                "Product with this id was not found."));
        }

        var category = await categoryRepository.GetByIdAsync(
            dto.CategoryId,
            cancellationToken);

        if (category is null)
        {
            return Result.Failure(new Error(
                "Category.NotFound",
                ErrorType.NotFound,
                "Category with this id was not found."));
        }

        mapper.Map(dto, product);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result> AdjustStockAsync(
        int id,
        string userId,
        AdjustProductStockDto dto,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await GetSellerProfileAsync(userId, cancellationToken);

        // Leaving without commit rolls a refused adjustment back.
        await using var transaction =
            await unitOfWork.BeginTransactionAsync(cancellationToken);

        var adjusted = await productRepository.TryAdjustStockAsync(
            id,
            sellerProfile.Id,
            dto.Adjustment,
            cancellationToken);

        if (adjusted)
        {
            await transaction.CommitAsync(cancellationToken);

            return Result.Success();
        }

        var product = await productRepository.GetMineByIdAsync(
            id,
            sellerProfile.Id,
            cancellationToken);

        if (product is null)
        {
            return Result.Failure(new Error(
                "Product.NotFound",
                ErrorType.NotFound,
                "Product with this id was not found."));
        }

        return Result.Failure(new Error(
            "Product.InvalidStockAdjustment",
            ErrorType.Conflict,
            "The adjustment would make the stock negative or exceed the maximum, " +
            "including units reserved by pending orders."));
    }

    private async Task<SellerProfile> GetSellerProfileAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByUserIdAsNoTrackingAsync(
            userId,
            cancellationToken);

        if (sellerProfile is null)
        {
            throw new InvalidOperationException(
                "User with Seller role does not have a seller profile.");
        }

        return sellerProfile; 
    }
}
