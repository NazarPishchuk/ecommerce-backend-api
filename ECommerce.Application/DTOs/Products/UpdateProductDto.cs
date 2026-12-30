using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ECommerce.Application.Products;

namespace ECommerce.Application.DTOs.Products;

/// <summary>
/// Editable product details. Stock is changed only by
/// <see cref="AdjustProductStockDto"/>. Unknown fields are rejected, so a
/// request that still sends a quantity fails instead of being ignored.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class UpdateProductDto
{
    [Required]
    [MaxLength(200)]
    public string Name { get; set; } = null!;

    [Required]
    [MaxLength(2000)]
    public string Description { get; set; } = null!;

    [ProductPrice]
    public decimal Price { get; set; }

    [Range(1, int.MaxValue)]
    public int CategoryId { get; set; }
}