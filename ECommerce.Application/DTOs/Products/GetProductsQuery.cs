namespace ECommerce.Application.DTOs.Products;

/// <summary>
/// Query string of the public product catalog. Validated by the product
/// service; <see cref="Sort"/> is a name (newest, priceAsc, priceDesc,
/// name), bound as text so that numbers are not accepted as sort values.
/// </summary>
public class GetProductsQuery
{
    public int? Page { get; set; }
    public int? PageSize { get; set; }
    public string? Search { get; set; }
    public int? CategoryId { get; set; }
    public int? SellerProfileId { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public bool? InStock { get; set; }
    public string? Sort { get; set; }
}
