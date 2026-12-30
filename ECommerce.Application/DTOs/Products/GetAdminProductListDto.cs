using ECommerce.Domain.Enums;

namespace ECommerce.Application.DTOs.Products;

public class GetAdminProductListDto
{
    public int Id { get; set; }

    public string Name { get; set; } = null!;
    public string? ImageUrl { get; set; }

    public decimal Price { get; set; }
    public int Quantity { get; set; }
    public StockStatus StockStatus { get; set; }

    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = null!;

    /// <summary>Null after the seller's store was deleted.</summary>
    public int? SellerProfileId { get; set; }
    public string? StoreName { get; set; }

    public bool IsActive { get; set; }
    public bool IsBlocked { get; set; }
    public bool IsSellerBanned { get; set; }
}
