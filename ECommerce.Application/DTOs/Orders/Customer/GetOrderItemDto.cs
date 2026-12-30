namespace ECommerce.Application.DTOs.Orders.Customer;

public class GetOrderItemDto
{
    public int Id { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = null!;

    /// <summary>The product's current image, not a snapshot like the name and price.</summary>
    public string? ImageUrl { get; set; }

    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
}