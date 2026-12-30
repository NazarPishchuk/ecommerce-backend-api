using ECommerce.Application.DTOs.Common;

namespace ECommerce.Application.DTOs.Products;

/// <summary>
/// Query string of the admin product list; <see cref="Status"/> is a name
/// (active, inactive, blocked), bound as text so that numbers are refused.
/// </summary>
public class GetAdminProductsQuery : PageQuery
{
    public string? Search { get; set; }
    public int? CategoryId { get; set; }
    public int? SellerProfileId { get; set; }
    public string? Status { get; set; }
}
