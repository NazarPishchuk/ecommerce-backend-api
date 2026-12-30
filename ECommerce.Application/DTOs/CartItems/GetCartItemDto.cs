using ECommerce.Domain.Enums;

namespace ECommerce.Application.DTOs.CartItems;

public class GetCartItemDto
{
    public int Id { get; set; } //auto

    public int ProductId { get; set; } //auto

    public string ProductName { get; set; } = null!; //select from np

    public string? ImageUrl { get; set; }

    /// <summary>The product's seller; null when it no longer has one.</summary>
    public int? SellerProfileId { get; set; }

    /// <summary>The seller's store name; null when the product no longer has a seller.</summary>
    public string? StoreName { get; set; }

    public decimal Price { get; set; } //selecrt from np

    public int Quantity { get; set; } //auto

    public int AvailableQuantity { get; set; } // select from np

    public CartItemAvailabilityStatus AvailabilityStatus { get; set; } //wil be defined in service
}
